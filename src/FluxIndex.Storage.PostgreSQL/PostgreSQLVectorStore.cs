using FluxIndex.Storage.Shared;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Base;
using FluxIndex.Core.Application.Utilities;
using System.Collections.Concurrent;
using System.Data.Common;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// PostgreSQL with pgvector storage implementation for FluxIndex.
/// Uses pgvector's native cosine distance for efficient vector search.
/// </summary>
public partial class PostgreSQLVectorStore : VectorStoreBase, IVectorStore
{
    private readonly IDbContextFactory<FluxIndexDbContext> _contextFactory;
    private readonly PostgreSQLOptions _options;
    private int _identityTableWarned;
    private readonly ConcurrentDictionary<string, bool> _provisionedTables = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the store. Every operation opens its own <see cref="FluxIndexDbContext"/> from
    /// <paramref name="contextFactory"/>, so one store instance is safe for concurrent callers.
    /// </summary>
    public PostgreSQLVectorStore(
        IDbContextFactory<FluxIndexDbContext> contextFactory,
        ILogger<PostgreSQLVectorStore> logger,
        IOptions<PostgreSQLOptions> options) : base(logger)
    {
        _contextFactory = contextFactory;
        _options = options.Value;
    }

    #region Recorded embedding identity

    // One table per embedding space. `vectors` is the space of the first identity the store recorded; a space an embedding
    // switch builds is `vectors_<fingerprint>_<dimension>`, with its own vector(N) column and the same indexes.
    // fluxindex_vector_identity holds one row per space table (store_key = table name, value = the identity of its vectors)
    // and, once a switch has happened, the pointer row whose value is the active table. Without the pointer the active
    // table is `vectors` - every database written before spaces existed reads that way, with no migration. The `vectors`
    // row keeps meaning "the identity of the vectors table", so a process of an earlier release (which reads only that row)
    // bound to the new model is refused rather than reading the old model's vectors.
    private const string DefaultTable = FluxIndexDbContext.DefaultVectorTable;
    private const string ActivePointerKey = DefaultTable + ":active";
    private const string SpaceTablePrefix = DefaultTable + "_";

    internal const string IdentityTable = "fluxindex_vector_identity";

    /// <summary>Creates the identity table; run under <see cref="PostgresSchemaLock"/>.</summary>
    internal const string CreateIdentityTableSql =
        "CREATE TABLE IF NOT EXISTS fluxindex_vector_identity (store_key text PRIMARY KEY, identity_record text NOT NULL)";

    /// <summary>
    /// Transaction-level advisory lock that orders writes against a switch (an arbitrary constant: the ASCII of "FluxSpc\0").
    /// Every write holds it shared and the flip holds it exclusively, so a write commits either before the flip (and the
    /// flip's completeness check sees it) or after it, reading the moved pointer. An advisory lock rather than a row lock on
    /// the pointer: the pointer row does not exist until the first switch, and a lock on a row that is not there locks
    /// nothing. It is released when the transaction ends.
    /// </summary>
    internal const long SpaceLockKey = 0x466C7578_53706300;

    private int _identityTableKnown;

    /// <summary>Runs between reading the active space and taking the write lock; lets a test move the pointer in that gap.</summary>
    internal Func<CancellationToken, Task>? BeforeWriteLock { get; set; }

    /// <summary>Runs after a write has taken the lock and read the pointer, before it writes; lets a test start a switch there.</summary>
    internal Func<CancellationToken, Task>? AfterWriteLock { get; set; }

    /// <summary>What the identity table says: the active table and its identity, and every space table the store knows.</summary>
    private sealed record SpaceState(string ActiveTable, string? ActiveRecord, IReadOnlyDictionary<string, string> Tables)
    {
        public static readonly SpaceState Unrecorded = new(DefaultTable, null, new Dictionary<string, string>());

        public EmbeddingIdentity? ActiveIdentity => EmbeddingIdentityRecord.Parse(ActiveRecord);

        /// <summary>The table that holds (or will hold) the space of <paramref name="identity"/>.</summary>
        public string TableFor(EmbeddingIdentity identity)
        {
            foreach (var (table, record) in Tables)
            {
                if (EmbeddingIdentityRecord.Parse(record) == identity)
                    return table;
            }

            var name = $"{SpaceTablePrefix}{identity.Fingerprint}_{identity.Dimension}";
            if (Tables.TryGetValue(name, out var taken))
                throw new InvalidOperationException(
                    $"The table name '{name}' for embedding space {identity} is already used by the space {EmbeddingIdentityRecord.Parse(taken)}; " +
                    "provider and model names that differ only in case share a fingerprint.");
            return name;
        }

        /// <summary>The <c>vector(N)</c> size of <paramref name="table"/>: its identity's dimension, or null (the configured one) when unrecorded.</summary>
        public int? DimensionsOf(string table) =>
            Tables.TryGetValue(table, out var record) ? EmbeddingIdentityRecord.Parse(record)?.Dimension : null;
    }

    private static bool IsSpaceKey(string key) =>
        key == DefaultTable || key.StartsWith(SpaceTablePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Opens a context on the identity table, creating the table on first use when <see cref="PostgreSQLOptions.AutoMigrate"/>
    /// allows it. With <c>AutoMigrate</c> off the schema belongs to someone else and nothing is created: a missing table opens
    /// as <c>null</c>, and the identity is simply not recorded (a warning says so once) until its owner adds the table.
    /// </summary>
    private async Task<FluxIndexDbContext?> OpenIdentityTableAsync(CancellationToken cancellationToken)
    {
        var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _identityTableKnown) == 1)
                return context;

            // The table is created on first use, so the first writes on a new database arrive together. "IF NOT EXISTS" is
            // not safe against that: two sessions creating one relation at once can fail with a unique violation on the
            // catalogue (23505) rather than the no-op. Once the table exists nothing needs the lock, so only the creating
            // path takes it (the lock every FluxIndex DDL shares); it is checked again inside, where the statement is a no-op
            // for every caller but the first.
            var exists = await FindTableAsync(context, IdentityTable, cancellationToken) is not null;
            if (!exists && !_options.AutoMigrate)
            {
                if (Interlocked.Exchange(ref _identityTableWarned, 1) == 0 && Logger is not null)
                {
                    LogIdentityTableMissing(Logger, IdentityTable);
                }

                await context.DisposeAsync();
                return null;
            }

            if (!exists)
            {
                await PostgresSchemaLock.RunAsync(
                    context.Database.GetDbConnection(),
                    () => context.Database.ExecuteSqlRawAsync(
                        CreateIdentityTableSql,
                        cancellationToken),
                    cancellationToken);
            }

            Volatile.Write(ref _identityTableKnown, 1);
            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    /// <summary>The name <paramref name="table"/> can be addressed by, or <c>null</c> when this store has no such table.</summary>
    private Task<string?> FindTableAsync(FluxIndexDbContext context, string table, CancellationToken cancellationToken) =>
        context.Database
            .SqlQuery<string?>(RelationalSchemaProvisioner.ExistingRelationSql(table, ownSchemaOnly: _options.AutoMigrate))
            .SingleAsync(cancellationToken);

    /// <summary>
    /// A space is recorded before its table is created, so the table may not exist - and the same model gives another store's
    /// space the same name, which <c>DROP TABLE IF EXISTS</c> would find further down the <c>search_path</c>.
    /// </summary>
    private async Task DropSpaceTableAsync(FluxIndexDbContext context, string table, CancellationToken cancellationToken)
    {
        // Table names come from the identity table, which only this class writes; to_regclass answers with a quoted name.
        if (await FindTableAsync(context, table, cancellationToken) is { } name)
        {
            var drop = "DROP TABLE IF EXISTS " + name;
            await context.Database.ExecuteSqlRawAsync(drop, cancellationToken);
        }
    }

    /// <summary>
    /// Removes the rows of a space, and its table when this store made it: the <c>vectors</c> table stays, and so does every
    /// table of a schema that belongs to someone else (<see cref="PostgreSQLOptions.AutoMigrate"/> off).
    /// </summary>
    private async Task RemoveSpaceTableAsync(FluxIndexDbContext context, string table, CancellationToken cancellationToken)
    {
        if (table != DefaultTable && _options.AutoMigrate)
        {
            await DropSpaceTableAsync(context, table, cancellationToken);
            return;
        }

        if (table != DefaultTable && await FindTableAsync(context, table, cancellationToken) is null)
            return;
        await PostgresTables.EmptyAsync(context, cancellationToken, table);
    }

    private async Task<SpaceState> ReadSpacesAsync(CancellationToken cancellationToken)
    {
        await using var context = await OpenIdentityTableAsync(cancellationToken);
        if (context is null)
            return SpaceState.Unrecorded;
        await context.Database.OpenConnectionAsync(cancellationToken);
        return await ReadSpacesAsync(context.Database.GetDbConnection(), transaction: null, cancellationToken);
    }

    private static async Task<SpaceState> ReadSpacesAsync(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        string? pointer = null;

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT store_key, identity_record FROM fluxindex_vector_identity";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = reader.GetString(0);
                var value = reader.GetString(1);
                if (key == ActivePointerKey)
                    pointer = value;
                else if (IsSpaceKey(key))
                    tables[key] = value;
            }
        }

        var active = pointer is not null && IsSpaceKey(pointer) ? pointer : DefaultTable;
        return new SpaceState(active, tables.GetValueOrDefault(active), tables);
    }

    private void ThrowIfBindingDiffers(SpaceState state, bool checkBinding)
    {
        if (checkBinding && BoundIdentity is { } bound && state.ActiveIdentity is { } active && active != bound)
            throw new EmbeddingModelMismatchException(active, bound);
    }

    /// <summary>
    /// A context mapped to the active space's table, for reads (writes use <see cref="BeginActiveWriteAsync"/>). With
    /// <paramref name="checkBinding"/> (searches), an instance bound to an identity other than the active one is refused:
    /// the active space may have been switched by another instance or process after this one last compared its binding.
    /// </summary>
    private async Task<FluxIndexDbContext> OpenActiveAsync(CancellationToken cancellationToken, bool checkBinding = false)
    {
        var state = await ReadSpacesAsync(cancellationToken);
        ThrowIfBindingDiffers(state, checkBinding);
        return await OpenTableAsync(state, state.ActiveTable, cancellationToken);
    }

    /// <summary>A context mapped to <paramref name="table"/>, which is created (with its indexes) the first time a space table is used.</summary>
    private async Task<FluxIndexDbContext> OpenTableAsync(SpaceState state, string table, CancellationToken cancellationToken)
    {
        var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        context.VectorTableName = table;
        context.VectorDimensions = state.DimensionsOf(table);
        try
        {
            if (table != DefaultTable && !_provisionedTables.ContainsKey(table))
            {
                if (!_options.AutoMigrate)
                {
                    if (await FindTableAsync(context, table, cancellationToken) is null)
                        throw SpaceTableMissing(table);
                }
                else
                {
                    RelationalSchemaProvisioner.ProvisionTables(context);
                }

                _provisionedTables[table] = true;
            }

            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A context mapped to the active space's table, inside a transaction that holds <see cref="SpaceLockKey"/> shared and
    /// read the active pointer after taking it. A switch holds that lock exclusively while it checks the new space and moves
    /// the pointer, so a write either commits before the switch (and the switch's completeness check sees it) or reads the
    /// moved pointer here: a write bound to the previous model is then refused, and a delete applies to the new active space.
    /// The caller commits the transaction and disposes both.
    /// </summary>
    private async Task<(FluxIndexDbContext Context, IDbContextTransaction? Transaction)> BeginActiveWriteAsync(
        CancellationToken cancellationToken, bool checkBinding = false)
    {
        while (true)
        {
            var seen = await ReadSpacesAsync(cancellationToken);
            ThrowIfBindingDiffers(seen, checkBinding);
            if (Volatile.Read(ref _identityTableKnown) == 0)
            {
                // No identity table (AutoMigrate off, not provisioned): no space can be recorded, so nothing can switch.
                return (await OpenTableAsync(seen, DefaultTable, cancellationToken), null);
            }

            if (BeforeWriteLock is { } hook)
                await hook(cancellationToken);

            var context = await OpenTableAsync(seen, seen.ActiveTable, cancellationToken);
            try
            {
                var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                var connection = context.Database.GetDbConnection();
                var dbTransaction = transaction.GetDbTransaction();
                await ExecuteAsync(connection, dbTransaction, FormattableString.Invariant($"SELECT pg_advisory_xact_lock_shared({SpaceLockKey})"), cancellationToken);
                var state = await ReadSpacesAsync(connection, dbTransaction, cancellationToken);
                if (state.ActiveTable == seen.ActiveTable)
                {
                    ThrowIfBindingDiffers(state, checkBinding);
                    if (AfterWriteLock is { } after)
                        await after(cancellationToken);
                    return (context, transaction);
                }

                // The pointer moved between the first read and the lock: map the context to the new active table.
                await transaction.DisposeAsync();
                await context.DisposeAsync();
            }
            catch
            {
                await context.DisposeAsync();
                throw;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>The identity of the active embedding space.</remarks>
    protected override async Task<string?> ReadRecordedIdentityAsync(CancellationToken cancellationToken) =>
        (await ReadSpacesAsync(cancellationToken)).ActiveRecord;

    /// <inheritdoc />
    protected override async Task WriteRecordedIdentityAsync(string record, CancellationToken cancellationToken)
    {
        await using var context = await OpenIdentityTableAsync(cancellationToken);
        if (context is null)
        {
            return;
        }

        await context.Database.OpenConnectionAsync(cancellationToken);
        var state = await ReadSpacesAsync(context.Database.GetDbConnection(), null, cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({state.ActiveTable}, {record}) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Forgets every space: <see cref="ClearCoreAsync"/> has removed them all.</remarks>
    protected override async Task ForgetRecordedIdentityAsync(CancellationToken cancellationToken)
    {
        await using var context = await OpenIdentityTableAsync(cancellationToken);
        if (context is null)
        {
            return;
        }

        await context.Database.ExecuteSqlAsync(
            $"DELETE FROM fluxindex_vector_identity WHERE store_key = {ActivePointerKey} OR store_key = {DefaultTable} OR left(store_key, {SpaceTablePrefix.Length}) = {SpaceTablePrefix}",
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The PostgreSQL store keeps one table per embedding space: <c>vectors</c> for the first recorded identity, then
    /// <c>vectors_&lt;fingerprint&gt;_&lt;dimension&gt;</c> (with its own <c>vector(N)</c> column and the same indexes) for
    /// each space a switch builds. Building a space creates its table, so it needs <see cref="PostgreSQLOptions.AutoMigrate"/>
    /// or a table the schema owner created.
    /// </remarks>
    public override bool SupportsEmbeddingSpaces => true;

    /// <inheritdoc />
    public override async Task<IReadOnlyList<string>> GetChunkIdsMissingFromSpaceAsync(EmbeddingIdentity space, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var state = await ReadSpacesAsync(cancellationToken);
        var target = InactiveTableFor(state, space);

        await using var context = await OpenTableAsync(state, state.ActiveTable, cancellationToken);
        var targetExists = await FindTableAsync(context, target, cancellationToken) is not null;
        // Table names come from this class; the limit is a parameter.
        var sql = "SELECT COALESCE(a.\"Metadata\"->>'" + ChunkStorageId.OriginalIdKey + "', a.\"Id\"::text) AS \"Value\" FROM " +
                  (targetExists ? MissingFrom(state.ActiveTable, target) : $"\"{state.ActiveTable}\" AS a") +
                  " ORDER BY a.\"Id\" LIMIT {0}";
        return await context.Database.SqlQueryRaw<string>(sql, limit).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public override async Task StoreInSpaceAsync(EmbeddingIdentity space, IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(chunks);
        foreach (var chunk in chunks)
        {
            ArgumentNullException.ThrowIfNull(chunk, nameof(chunks));
            if (chunk.Embedding is not { } embedding || embedding.Length != space.Dimension)
                throw new ArgumentException(
                    $"Chunk '{chunk.Id}' has no vector of the space's dimension {space.Dimension} (got {chunk.Embedding?.Length ?? 0}).", nameof(chunks));
        }

        var state = await RegisterSpaceAsync(space, cancellationToken);
        await using var context = await OpenTableAsync(state, state.TableFor(space), cancellationToken);
        if (chunks.Count == 0)
            return;

        var keys = chunks.Select(c => ChunkStorageId.ToStorageGuid(c.EnsureId())).ToList();
        var existing = await context.Vectors.AsTracking()
            .Where(v => keys.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, cancellationToken);
        foreach (var chunk in chunks)
            Upsert(context, existing.GetValueOrDefault(ChunkStorageId.ToStorageGuid(chunk.Id)), chunk);
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The check and the flip run in one transaction holding <see cref="SpaceLockKey"/> exclusively, so no write can land
    /// in the active table between the check that the new space holds all of it and the pointer moving.
    /// </remarks>
    public override async Task<bool> TryActivateSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        var outside = await RegisterSpaceAsync(space, cancellationToken);
        if (outside.ActiveIdentity == space)
            return true;
        await (await OpenTableAsync(outside, outside.TableFor(space), cancellationToken)).DisposeAsync();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        var dbTransaction = transaction.GetDbTransaction();
        await LockSpacesAsync(connection, dbTransaction, cancellationToken);

        // Read again under the lock: another switch may have moved the pointer meanwhile.
        var state = await ReadSpacesAsync(connection, dbTransaction, cancellationToken);
        if (state.ActiveIdentity == space)
            return true;
        var active = state.ActiveTable;
        var target = InactiveTableFor(state, space);

        var missing = Convert.ToInt64(
            await ScalarAsync(connection, dbTransaction, $"SELECT COUNT(*) FROM {MissingFrom(active, target)}", cancellationToken),
            System.Globalization.CultureInfo.InvariantCulture);
        if (missing > 0)
            return false;

        // Deletes that reached the active table during the build, and fields a write changed without changing the text.
        await ExecuteAsync(connection, dbTransaction,
            $"DELETE FROM \"{target}\" AS t WHERE NOT EXISTS (SELECT 1 FROM \"{active}\" AS a WHERE a.\"Id\" = t.\"Id\")", cancellationToken);
        await ExecuteAsync(connection, dbTransaction,
            $"UPDATE \"{target}\" AS t SET \"DocumentId\" = a.\"DocumentId\", \"ChunkIndex\" = a.\"ChunkIndex\", " +
            "\"TotalChunks\" = a.\"TotalChunks\", \"TokenCount\" = a.\"TokenCount\", \"Metadata\" = a.\"Metadata\" " +
            $"FROM \"{active}\" AS a WHERE a.\"Id\" = t.\"Id\"", cancellationToken);
        await ExecuteAsync(connection, dbTransaction,
            "INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES (@key, @value) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
            cancellationToken, ("key", ActivePointerKey), ("value", target));

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Dropping the space of the <c>vectors</c> table empties that table (start-up provisions it) and forgets its identity.</remarks>
    public override async Task<bool> DropEmbeddingSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        var state = await ReadSpacesAsync(cancellationToken);
        if (state.ActiveIdentity == space)
            throw new InvalidOperationException(
                $"Embedding space {space} is the active space and cannot be dropped; switch to another model first.");

        var table = state.Tables.FirstOrDefault(t => EmbeddingIdentityRecord.Parse(t.Value) == space).Key;
        if (table is null)
            return false;

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await RemoveSpaceTableAsync(context, table, cancellationToken);
        _provisionedTables.TryRemove(table, out _);
        await context.Database.ExecuteSqlAsync($"DELETE FROM fluxindex_vector_identity WHERE store_key = {table}", cancellationToken);
        return true;
    }

    private static InvalidOperationException SpaceTableMissing(string table) => new(
        $"Embedding space table '{table}' does not exist and AutoMigrate is off, so it cannot be created. " +
        "Turn AutoMigrate on for the switch, or create the table like 'vectors' with the new dimension. " +
        "If the index can be built again from its source and the dimension stays the same, Indexer.ResetEmbeddingAsync needs no new table.");

    /// <inheritdoc />
    /// <remarks>Needs no more than SELECT, INSERT, UPDATE and DELETE on the tables.</remarks>
    public override async Task<int> ResetActiveSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        await using var context = await OpenIdentityTableAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                $"Table '{IdentityTable}' does not exist and AutoMigrate is off, so the store cannot record which model its vectors belong to. " +
                "Create it with the rest of the schema (store_key text primary key, identity_record text not null).");
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        var dbTransaction = transaction.GetDbTransaction();
        await LockSpacesAsync(connection, dbTransaction, cancellationToken);

        var state = await ReadSpacesAsync(connection, dbTransaction, cancellationToken);
        var active = state.ActiveTable;
        // pgvector keeps N of vector(N) as the type modifier; -1 is a column without a fixed size.
        var dimension = Convert.ToInt32(
            await ScalarAsync(connection, dbTransaction,
                $"SELECT atttypmod FROM pg_attribute WHERE attrelid = to_regclass('\"{active}\"') AND attname = 'Embedding'", cancellationToken)
                ?? throw new InvalidOperationException($"Table '{active}' does not exist; nothing was reset."),
            System.Globalization.CultureInfo.InvariantCulture);
        if (dimension > 0 && dimension != space.Dimension)
            throw new InvalidOperationException(
                $"Table '{active}' holds vector({dimension}) and the next model {space} has {space.Dimension} dimensions; nothing was reset. " +
                "Another dimension needs a table of its own: switch with AutoMigrate on (Indexer.SwitchEmbeddingAsync).");

        // A switch to this model that was begun and not finished has a table of its own; one model has one space.
        foreach (var table in state.Tables.Where(t => t.Key != active && EmbeddingIdentityRecord.Parse(t.Value) == space).Select(t => t.Key))
        {
            if (await ScalarAsync(connection, dbTransaction, $"SELECT to_regclass('\"{table}\"')::text", cancellationToken) is string)
                await ExecuteAsync(connection, dbTransaction, $"DELETE FROM \"{table}\"", cancellationToken);
            await ExecuteAsync(connection, dbTransaction, "DELETE FROM fluxindex_vector_identity WHERE store_key = @key", cancellationToken, ("key", table));
        }

        var removed = await ExecuteAsync(connection, dbTransaction, $"DELETE FROM \"{active}\"", cancellationToken);
        await ExecuteAsync(connection, dbTransaction,
            "INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES (@key, @value) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
            cancellationToken, ("key", active), ("value", EmbeddingIdentityRecord.Format(space)));
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    /// <summary>Waits for every write in progress and holds back the next ones until the transaction ends.</summary>
    private static Task<int> LockSpacesAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken) =>
        ExecuteAsync(connection, transaction, FormattableString.Invariant($"SELECT pg_advisory_xact_lock({SpaceLockKey})"), cancellationToken);

    /// <summary>The table of <paramref name="space"/>, which must not be the active space; the active space must have an identity.</summary>
    private static string InactiveTableFor(SpaceState state, EmbeddingIdentity space)
    {
        if (state.ActiveIdentity is not { } active)
            throw new InvalidOperationException(
                "The store has recorded no embedding identity, so there is no active embedding space to switch from.");
        if (active == space)
            throw new InvalidOperationException($"Embedding space {space} is the active space.");
        return state.TableFor(space);
    }

    /// <summary>
    /// Records the table of <paramref name="space"/> before the table is created, so no space table exists unrecorded, and
    /// returns the state that includes it.
    /// </summary>
    private async Task<SpaceState> RegisterSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken)
    {
        var state = await ReadSpacesAsync(cancellationToken);
        if (state.ActiveIdentity == space)
            return state;
        var table = InactiveTableFor(state, space);
        if (state.Tables.ContainsKey(table))
            return state;

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        // Refused before it is recorded: a record of a table nobody can create would outlive the failed switch.
        if (!_options.AutoMigrate && await FindTableAsync(context, table, cancellationToken) is null)
            throw SpaceTableMissing(table);

        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({table}, {EmbeddingIdentityRecord.Format(space)}) ON CONFLICT (store_key) DO NOTHING",
            cancellationToken);
        return await ReadSpacesAsync(cancellationToken);
    }

    /// <summary>
    /// FROM clause (aliases <c>a</c> = active, <c>t</c> = target) selecting the active rows the target lacks or holds with
    /// other text. Table names come from this class, never from input.
    /// </summary>
    private static string MissingFrom(string active, string target) =>
        $"\"{active}\" AS a LEFT JOIN \"{target}\" AS t ON t.\"Id\" = a.\"Id\" " +
        "WHERE t.\"Id\" IS NULL OR t.\"Content\" IS DISTINCT FROM a.\"Content\"";

    private static async Task<object?> ScalarAsync(DbConnection connection, DbTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<int> ExecuteAsync(
        DbConnection connection, DbTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "AutoMigrate is off and table {Table} does not exist: the embedding identity is not recorded, so a store bound to another model is not refused. Create the table with the rest of the schema (store_key text primary key, identity_record text not null) to turn the check on.")]
    private static partial void LogIdentityTableMissing(ILogger logger, string table);

    #endregion

    #region VectorStoreBase Core Implementations

    protected override async Task<string> StoreCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken, checkBinding: true);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed
        // Honour the caller's chunk id. Generating one here and returning it instead (what this
        // did before) silently discarded the id every other IVectorStore implementation keeps, so
        // a consumer could not look up its own chunk without holding on to the returned value.
        var id = chunk.EnsureId();

        // Re-storing an id is an update, not a second row (docs/REFERENCE.md, "Chunk identity").
        // Adding a fresh entity for a key that already exists fails twice over: a tracked instance
        // from an earlier store in the same scope makes Add throw, and a fresh context hits the
        // primary key. AsTracking so the edit below is what SaveChanges writes.
        var storageId = ChunkStorageId.ToStorageGuid(id);
        var existing = await context.Vectors
            .AsTracking()
            .FirstOrDefaultAsync(v => v.Id == storageId, cancellationToken);
        Upsert(context, existing, chunk);

        await context.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return id;
    }

    /// <summary>Adds <paramref name="chunk"/> under its storage key, or overwrites <paramref name="existing"/> (the tracked row of that key).</summary>
    private static void Upsert(FluxIndexDbContext context, VectorEntity? existing, DocumentChunk chunk)
    {
        var id = chunk.EnsureId();
        var metadata = chunk.Metadata ?? new();
        metadata[ChunkStorageId.OriginalIdKey] = id;
        var embedding = chunk.Embedding is not null ? new Vector(chunk.Embedding.ToArray()) : new Vector(Array.Empty<float>());

        if (existing == null)
        {
            context.Vectors.Add(new VectorEntity
            {
                Id = ChunkStorageId.ToStorageGuid(id),
                DocumentId = chunk.DocumentId,
                ChunkIndex = chunk.ChunkIndex,
                TotalChunks = chunk.TotalChunks,
                Content = chunk.Content,
                Embedding = embedding,
                VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision,
                TokenCount = chunk.TokenCount,
                Metadata = metadata
            });
            return;
        }

        existing.DocumentId = chunk.DocumentId;
        existing.ChunkIndex = chunk.ChunkIndex;
        existing.TotalChunks = chunk.TotalChunks;
        existing.Content = chunk.Content;
        existing.Embedding = embedding;
        existing.VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision;
        existing.TokenCount = chunk.TokenCount;
        existing.Metadata = metadata;
    }

    protected override async Task<DocumentChunk?> GetCoreAsync(string id, CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        var entity = await context.Vectors
            .FirstOrDefaultAsync(v => v.Id == ChunkStorageId.ToStorageGuid(id), cancellationToken);

        return entity == null ? null : MapToChunk(entity);
    }

    protected override async Task<IEnumerable<ScoredChunk>> SearchCoreAsync(
        float[] queryEmbedding,
        int topK,
        Dictionary<string, object>? filters,
        CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken, checkBinding: true);
        var queryVector = new Vector(queryEmbedding);

        // Push metadata filters down to SQL (jsonb @> containment, GIN-indexable) BEFORE the
        // candidate trim — otherwise higher-scoring non-matching rows crowd matching rows out of
        // the topK*3 window (multi-tenant recall loss).
        var query = context.Vectors.AsQueryable();
        if (filters is { Count: > 0 })
        {
            query = query.Where(BuildMetadataPredicate(filters));
        }

        // Use pgvector's native cosine distance for efficient search. Under an HNSW plan the filter is applied to the
        // candidates the index returns, so the scan has to keep going until the limit is met (PostgreSQLOptions.HnswIterativeScan)
        // or the search comes back short while more rows match.
        var candidates = await PgvectorSearchTuning.RunAsync(context, _options, Logger, () => query
            .OrderBy(v => v.Embedding.CosineDistance(queryVector))
            .Take(topK * 3) // Get 3x results to filter by similarity
            .Select(v => new
            {
                Distance = v.Embedding.CosineDistance(queryVector),
                Entity = v
            })
            .ToListAsync(cancellationToken), cancellationToken);

        // Convert cosine distance (0-2) to cosine similarity (1 to -1)
        return candidates.Select(c => new ScoredChunk(
            MapToChunk(c.Entity),
            VectorMathUtilities.DistanceToSimilarity((float)c.Distance, DistanceType.Cosine)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Executes a single SQL DELETE using jsonb containment (<c>Metadata @&gt; filters</c>),
    /// matching the same semantics as the search-path filter pushdown.
    /// </remarks>
    public override async Task<int> DeleteByFilterAsync(
        Dictionary<string, object> filters,
        CancellationToken cancellationToken = default)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed
        ArgumentNullException.ThrowIfNull(filters);
        if (filters.Count == 0)
            throw new ArgumentException(
                "Filter must contain at least one key/value; use ClearAsync to remove all vectors.",
                nameof(filters));

        var deleted = await context.Vectors
            .Where(BuildMetadataPredicate(filters))
            .ExecuteDeleteAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return deleted;
    }

    /// <summary>
    /// Builds the jsonb pushdown predicate for a filter dictionary, following the IVectorStore
    /// filter contract: keys AND-combine; a scalar value is a single containment check; a
    /// collection value OR-combines one containment check per element (MatchAny); unsupported
    /// value types throw (validated via <see cref="VectorStoreBase.ExpandFilterValue"/>).
    /// Raw (un-normalized) values are serialized so containment matches native jsonb types
    /// (numbers stay numbers); each branch is the same GIN-indexable <c>@&gt;</c> as before.
    /// </summary>
    /// <summary>
    /// Builds the jsonb containment predicate for <paramref name="filters"/>. Delegates to the
    /// shared <see cref="MetadataPredicateBuilder"/> so this store and the quantized one cannot
    /// drift on where a filter runs.
    /// </summary>
    internal static System.Linq.Expressions.Expression<Func<VectorEntity, bool>> BuildMetadataPredicate(
        Dictionary<string, object> filters)
        => MetadataPredicateBuilder.Build<VectorEntity>(filters, v => v.Metadata, v => v.DocumentId);

    protected override async Task<bool> DeleteCoreAsync(string id, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed
        // One DELETE, not a read and a delete: of two overlapping calls the second finds nothing and returns false, where
        // SaveChanges threw DbUpdateConcurrencyException for the row the first one had removed.
        var deleted = await context.Vectors
            .Where(v => v.Id == ChunkStorageId.ToStorageGuid(id))
            .ExecuteDeleteAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return deleted > 0;
    }

    protected override async Task<bool> UpdateCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken, checkBinding: true);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed
        // AsTracking regardless of how this context happens to be registered — the sibling
        // quantized context is NoTracking for read performance, and under that registration an
        // untracked entity's mutations are dropped without a word.
        var entity = await context.Vectors.AsTracking()
            .FirstOrDefaultAsync(v => v.Id == ChunkStorageId.ToStorageGuid(chunk.Id), cancellationToken);

        if (entity == null) return false;

        entity.Content = chunk.Content;
        entity.Embedding = chunk.Embedding is not null ? new Vector(chunk.Embedding.ToArray()) : new Vector(Array.Empty<float>());
        entity.VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision;
        entity.TokenCount = chunk.TokenCount;
        entity.Metadata = chunk.Metadata ?? new();

        // Metadata is a mapped JSON column; EF does not always detect an in-place mutation of
        // the dictionary instance, so mark it modified explicitly.
        context.Entry(entity).Property(e => e.Metadata).IsModified = true;

        var hadChanges = context.ChangeTracker.HasChanges();
        var written = await context.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return !hadChanges || written > 0;
    }

    protected override async Task<IEnumerable<DocumentChunk>> GetByDocumentIdCoreAsync(
        string documentId,
        CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        var entities = await context.Vectors
            .Where(v => v.DocumentId == documentId)
            .OrderBy(v => v.ChunkIndex)
            .ToListAsync(cancellationToken);

        return entities.Select(MapToChunk);
    }

    protected override async Task<bool> DeleteByDocumentIdCoreAsync(
        string documentId,
        CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed
        var deleted = await context.Vectors
            .Where(v => v.DocumentId == documentId)
            .ExecuteDeleteAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return deleted > 0;
    }

    /// <inheritdoc cref="IVectorStore.ReplaceDocumentsAsync"/>
    /// <remarks>
    /// One transaction: a reader sees every old chunk or every new one, and an interrupted call changes nothing. Overlapping
    /// calls for the same document wait for each other, so the document ends up as one of them wrote it, never as both.
    /// </remarks>
    public async Task<IReadOnlyList<string>> ReplaceDocumentsAsync(
        IReadOnlyCollection<string> documentIds,
        IReadOnlyList<DocumentChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        ArgumentNullException.ThrowIfNull(chunks);
        await PrepareToStoreAsync(chunks, cancellationToken);

        var replaced = documentIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        var ids = chunks.Select(chunk => chunk.EnsureId()).ToList();

        var (context, spaceTransaction) = await BeginActiveWriteAsync(cancellationToken, checkBinding: chunks.Count > 0);
        await using var ownedContext = context;
        await using var transaction = spaceTransaction ?? await context.Database.BeginTransactionAsync(cancellationToken);

        await LockDocumentsAsync(context, replaced, cancellationToken);

        await context.Vectors.Where(v => replaced.Contains(v.DocumentId)).ExecuteDeleteAsync(cancellationToken);

        // A chunk id may already belong to a document that is not being replaced: storing it there is an update, as in StoreAsync.
        // Of two chunks with one id the last wins, as when they are stored one after the other.
        var byKey = new Dictionary<Guid, DocumentChunk>();
        foreach (var chunk in chunks)
            byKey[ChunkStorageId.ToStorageGuid(chunk.Id)] = chunk;
        var keys = byKey.Keys.ToList();
        var existing = await context.Vectors.AsTracking()
            .Where(v => keys.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, cancellationToken);
        foreach (var (key, chunk) in byKey)
            Upsert(context, existing.GetValueOrDefault(key), chunk);

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ids;
    }

    /// <summary>
    /// Makes overlapping replacements of the same document wait for each other until <paramref name="context"/>'s transaction
    /// ends. Taken in key order, so two calls replacing the same documents in another order cannot deadlock.
    /// </summary>
    internal static Task<int> LockDocumentsAsync(DbContext context, List<string> documentIds, CancellationToken cancellationToken)
        => context.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(k) FROM (SELECT DISTINCT hashtextextended(d, {DocumentLockSeed}) AS k FROM unnest({documentIds}) AS d ORDER BY k) AS keys",
            cancellationToken);

    // Seed of the per-document advisory lock keys, so they do not collide with another application's hashtextextended keys.
    private const long DocumentLockSeed = 0x466C7578496478; // "FluxIdx"

    protected override async Task<int> CountCoreAsync(CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        return await context.Vectors.CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Every row of this store holds a vector, so every row whose revision differs or was never recorded counts.</remarks>
    protected override async Task<int?> CountVectorsOutsideSpaceCoreAsync(string vectorSpaceRevision, CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        return await OutsideSpace(context, vectorSpaceRevision).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Returns the chunk ids the caller stored (the original id kept in metadata), ordered by storage key.</remarks>
    protected override async Task<IReadOnlyList<string>?> GetChunkIdsOutsideSpaceCoreAsync(string vectorSpaceRevision, int limit, CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        var rows = await OutsideSpace(context, vectorSpaceRevision)
            .OrderBy(v => v.Id)
            .Select(v => new { v.Id, v.Metadata })
            .Take(limit)
            .ToListAsync(cancellationToken);
        return rows.Select(r => OriginalChunkId(r.Metadata) ?? r.Id.ToString()).ToList();
    }

    /// <inheritdoc />
    protected override async Task<int?> AdoptUnrecordedVectorsCoreAsync(string vectorSpaceRevision, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed
        var adopted = await context.Vectors
            .Where(v => v.VectorSpaceRevision == null)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.VectorSpaceRevision, vectorSpaceRevision), cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return adopted;
    }

    private static IQueryable<VectorEntity> OutsideSpace(FluxIndexDbContext context, string vectorSpaceRevision) =>
        context.Vectors.Where(v => v.VectorSpaceRevision == null || v.VectorSpaceRevision != vectorSpaceRevision);

    /// <inheritdoc />
    public override IAsyncEnumerable<string> GetDocumentIdsAsync(CancellationToken cancellationToken = default)
        => DocumentIdPages.ReadAsync(ct => OpenActiveAsync(ct), context => context.Vectors.Select(v => v.DocumentId), cancellationToken);

    public override async Task<int> GetDistinctDocumentCountAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        return await context.Vectors
            .Select(v => v.DocumentId)
            .Distinct()
            .CountAsync(cancellationToken);
    }

    protected override async Task ClearCoreAsync(CancellationToken cancellationToken)
    {
        // Every space goes: the store holds no vectors afterwards, and the next write records the identity bound then.
        var state = await ReadSpacesAsync(cancellationToken);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        foreach (var table in state.Tables.Keys.Where(t => t != DefaultTable))
        {
            await RemoveSpaceTableAsync(context, table, cancellationToken);
            _provisionedTables.TryRemove(table, out _);
        }

        await RemoveSpaceTableAsync(context, DefaultTable, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Rows are keyed on <see cref="ChunkStorageId.ToStorageGuid"/> of the chunk id, so a new chunk id is a new row
    /// key: each row is re-inserted under its new key and the old one deleted, in one <c>SaveChanges</c> — one
    /// transaction. The pgvector column is copied as stored.
    /// </remarks>
    public override async Task<int> ReassignDocumentAsync(
        string oldDocumentId,
        string newDocumentId,
        IReadOnlyDictionary<string, string> chunkIdMap,
        IReadOnlyDictionary<string, object?>? metadataUpdates = null,
        CancellationToken cancellationToken = default)
    {
        DocumentReassignment.ValidateArguments(oldDocumentId, newDocumentId, chunkIdMap);
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed

        var rows = await context.Vectors
            .AsTracking()
            .Where(v => v.DocumentId == oldDocumentId)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return 0;

        var chunkIds = rows.Select(r => OriginalChunkId(r.Metadata) ?? r.Id.ToString()).ToList();
        DocumentReassignment.EnsureCovered(chunkIds, chunkIdMap);

        if (await context.Vectors.AnyAsync(v => v.DocumentId == newDocumentId, cancellationToken))
            throw DocumentReassignment.TargetDocumentNotEmpty(newDocumentId);

        var newKeys = chunkIds.ToDictionary(id => ChunkStorageId.ToStorageGuid(chunkIdMap[id]), id => chunkIdMap[id]);
        var newGuids = newKeys.Keys.ToList();
        var taken = await context.Vectors
            .Where(v => newGuids.Contains(v.Id))
            .Select(v => v.Id)
            .ToListAsync(cancellationToken);
        if (taken.Count > 0)
            throw DocumentReassignment.TargetChunkIdsTaken(taken.Select(g => newKeys[g]).ToList());

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var newId = chunkIdMap[chunkIds[i]];
            var metadata = DocumentReassignment.RewriteMetadata(
                row.Metadata, oldDocumentId, newDocumentId, newId, metadataUpdates);
            metadata[ChunkStorageId.OriginalIdKey] = newId;
            context.Vectors.Add(new VectorEntity
            {
                Id = ChunkStorageId.ToStorageGuid(newId),
                DocumentId = newDocumentId,
                ChunkIndex = row.ChunkIndex,
                TotalChunks = row.TotalChunks,
                Content = row.Content,
                Embedding = row.Embedding,
                VectorSpaceRevision = row.VectorSpaceRevision,
                TokenCount = row.TokenCount,
                Metadata = metadata
            });
        }

        context.Vectors.RemoveRange(rows);
        await context.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return rows.Count;
    }

    #endregion

    #region Overrides for Batch Optimization

    public override async Task<IEnumerable<DocumentChunk>> GetChunksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        var guids = ids.Select(ChunkStorageId.ToStorageGuid).ToList();
        var entities = await context.Vectors
            .Where(v => guids.Contains(v.Id))
            .ToListAsync(cancellationToken);

        return entities.Select(MapToChunk);
    }

    public override async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(id)) return false;
        return await context.Vectors.AnyAsync(v => v.Id == ChunkStorageId.ToStorageGuid(id), cancellationToken);
    }

    #endregion

    #region Private Helper Methods

    /// <summary>
    /// Returns the chunk id the caller supplied, or <c>null</c> for rows written before this store
    /// began preserving it (those were keyed on the id itself, so the row key is still correct).
    /// </summary>
    private static string? OriginalChunkId(Dictionary<string, object>? metadata)
        => metadata is not null
           && metadata.TryGetValue(ChunkStorageId.OriginalIdKey, out var value)
           && value?.ToString() is { Length: > 0 } original
            ? original
            : null;

    private DocumentChunk MapToChunk(VectorEntity entity)
    {
        var chunk = new DocumentChunk
        {
            Id = OriginalChunkId(entity.Metadata) ?? entity.Id.ToString(),
            DocumentId = entity.DocumentId,
            ChunkIndex = entity.ChunkIndex,
            TotalChunks = entity.TotalChunks ?? 0,
            Content = entity.Content,
            Embedding = entity.Embedding.ToArray(),
            VectorSpaceRevision = entity.VectorSpaceRevision,
            TokenCount = entity.TokenCount,
            Metadata = entity.Metadata
        };

        // Include standard fields in metadata for consumer apps (RAG source citation)
        // jsonb comes back as JsonElement values; a consumer reads the same plain values every store returns.
        chunk.Metadata = MetadataValues.ToPlain(chunk.Metadata);
        chunk.Metadata["chunkIndex"] = chunk.ChunkIndex;
        chunk.Metadata["totalChunks"] = chunk.TotalChunks;
        chunk.Metadata["tokenCount"] = chunk.TokenCount;

        RestoreRichMetadata(chunk);
        return chunk;
    }

    #endregion
}

/// <summary>
/// Vector entity for PostgreSQL storage
/// </summary>
public class VectorEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string DocumentId { get; set; } = string.Empty;
    public int ChunkIndex { get; set; }
    /// <summary>
    /// Number of chunks in the document (<c>DocumentChunk.TotalChunks</c>). Nullable so the column can be
    /// added to an existing database in place; <see cref="TotalChunksBackfill"/> fills older rows from a
    /// per-document count right after provisioning.
    /// </summary>
    public int? TotalChunks { get; set; }
    public string Content { get; set; } = string.Empty;
    public Vector Embedding { get; set; } = new Vector(Array.Empty<float>());
    /// <summary>
    /// The vector-space revision <see cref="Embedding"/> was computed in (<c>DocumentChunk.VectorSpaceRevision</c>); null when
    /// none was reported or the row was written before the column existed (it is added in place).
    /// </summary>
    public string? VectorSpaceRevision { get; set; }
    public int TokenCount { get; set; }
    public Dictionary<string, object> Metadata { get; set; } = new();
}
