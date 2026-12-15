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

namespace FluxIndex.Storage.SQLite;

/// <summary>
/// SQLite storage implementation for FluxIndex (development and testing)
/// Vector search performed in memory using VectorMathUtilities
/// </summary>
public class SQLiteVectorStore : VectorStoreBase, IDisposable
{
    private readonly IDbContextFactory<SQLiteDbContext> _contextFactory;
    private readonly SQLiteOptions _options;
    private bool _initialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, bool> _provisionedTables = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the store. Every operation opens its own <see cref="SQLiteDbContext"/> from
    /// <paramref name="contextFactory"/>, so one store instance is safe for concurrent callers.
    /// </summary>
    public SQLiteVectorStore(
        IDbContextFactory<SQLiteDbContext> contextFactory,
        ILogger<SQLiteVectorStore> logger,
        IOptions<SQLiteOptions> options) : base(logger)
    {
        _contextFactory = contextFactory;
        _options = options.Value;
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized) return;

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized) return;

            // Per owned table (EnsureCreated is a no-op once any table exists — in fallback mode the
            // sqlite-vec context may have created the database first), plus any nullable column an older
            // database lacks, then the backfill that gives pre-column rows a real TotalChunks. This
            // replaced a hand-written CREATE TABLE that had already drifted from the EF model.
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            SQLiteSchemaProvisioner.Provision(context);
            await TotalChunksBackfill.RunAsync(context, SQLiteDbContext.DefaultVectorTable, cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS fluxindex_vector_identity (store_key TEXT PRIMARY KEY, identity_record TEXT NOT NULL)",
                cancellationToken);
            _provisionedTables[SQLiteDbContext.DefaultVectorTable] = true;

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    #region Embedding spaces and the recorded identity

    // One table per embedding space. `vectors` is the space of the first identity the store recorded; a space an embedding
    // switch builds is `vectors_<fingerprint>_<dimension>`. fluxindex_vector_identity holds one row per space table
    // (store_key = table name, value = the identity of its vectors) and, once a switch has happened, the pointer row whose
    // value is the active table. Without the pointer the active table is `vectors` - every database written before spaces
    // existed reads that way, with no migration. The `vectors` row keeps meaning "the identity of the vectors table", so a
    // process of an earlier release (which reads only that row) bound to the new model is refused rather than reading the
    // old model's vectors.
    private const string ActivePointerKey = "vectors:active";
    private const string SpaceTablePrefix = SQLiteDbContext.DefaultVectorTable + "_";

    /// <summary>What the identity table says: the active table and its identity, and every space table the store knows.</summary>
    private sealed record SpaceState(string ActiveTable, string? ActiveRecord, IReadOnlyDictionary<string, string> Tables)
    {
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
    }

    private static bool IsSpaceKey(string key) =>
        key == SQLiteDbContext.DefaultVectorTable || key.StartsWith(SpaceTablePrefix, StringComparison.Ordinal);

    private async Task<SpaceState> ReadSpacesAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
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

        var active = pointer is not null && IsSpaceKey(pointer) ? pointer : SQLiteDbContext.DefaultVectorTable;
        return new SpaceState(active, tables.GetValueOrDefault(active), tables);
    }

    /// <summary>
    /// A context mapped to the active space's table, for reads (writes use <see cref="BeginActiveWriteAsync"/>). With
    /// <paramref name="checkBinding"/> (searches), an instance
    /// bound to an identity other than the active one is refused: the active space may have been switched by another
    /// instance or process after this one last compared its binding with the record.
    /// </summary>
    private async Task<SQLiteDbContext> OpenActiveAsync(CancellationToken cancellationToken, bool checkBinding = false)
    {
        var state = await ReadSpacesAsync(cancellationToken);
        ThrowIfBindingDiffers(state, checkBinding);
        return await OpenTableAsync(state.ActiveTable, cancellationToken);
    }

    /// <summary>Runs between reading the active space and taking the write lock; lets a test move the pointer in that gap.</summary>
    internal Func<CancellationToken, Task>? BeforeWriteLock { get; set; }

    /// <summary>
    /// A context mapped to the active space's table, inside a SQLite write transaction (<c>BEGIN IMMEDIATE</c>) in which the
    /// active pointer was read again. SQLite serializes writers, so a write either commits before a switch moves the pointer
    /// (and the switch's completeness check sees it) or reads the moved pointer here: a write bound to the previous model is
    /// then refused, and a delete applies to the new active space. The caller commits the transaction and disposes both.
    /// </summary>
    private async Task<(SQLiteDbContext Context, IDbContextTransaction Transaction)> BeginActiveWriteAsync(CancellationToken cancellationToken, bool checkBinding = false)
    {
        while (true)
        {
            var seen = await ReadSpacesAsync(cancellationToken);
            ThrowIfBindingDiffers(seen, checkBinding);
            if (BeforeWriteLock is { } hook)
                await hook(cancellationToken);

            var context = await OpenTableAsync(seen.ActiveTable, cancellationToken);
            try
            {
                var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                var state = await ReadSpacesAsync(context.Database.GetDbConnection(), transaction.GetDbTransaction(), cancellationToken);
                if (state.ActiveTable == seen.ActiveTable)
                {
                    ThrowIfBindingDiffers(state, checkBinding);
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

    private void ThrowIfBindingDiffers(SpaceState state, bool checkBinding)
    {
        if (checkBinding && BoundIdentity is { } bound && state.ActiveIdentity is { } active && active != bound)
            throw new EmbeddingModelMismatchException(active, bound);
    }

    private async Task<SQLiteDbContext> OpenTableAsync(string table, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        context.VectorTableName = table;
        if (!_provisionedTables.ContainsKey(table))
        {
            SQLiteSchemaProvisioner.Provision(context);
            _provisionedTables[table] = true;
        }

        return context;
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params object[] parameters)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Database.ExecuteSqlRawAsync(sql, parameters, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The identity of the active embedding space.</remarks>
    protected override async Task<string?> ReadRecordedIdentityAsync(CancellationToken cancellationToken) =>
        (await ReadSpacesAsync(cancellationToken)).ActiveRecord;

    /// <inheritdoc />
    protected override async Task WriteRecordedIdentityAsync(string record, CancellationToken cancellationToken)
    {
        var state = await ReadSpacesAsync(cancellationToken);
        await ExecuteAsync(
            "INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({0}, {1}) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
            cancellationToken, state.ActiveTable, record);
    }

    /// <inheritdoc />
    /// <remarks>Forgets every space: <see cref="ClearCoreAsync"/> has removed them all.</remarks>
    protected override async Task ForgetRecordedIdentityAsync(CancellationToken cancellationToken)
    {
        await ExecuteAsync(
            "DELETE FROM fluxindex_vector_identity WHERE store_key = {0} OR store_key = {1} OR substr(store_key, 1, {2}) = {3}",
            cancellationToken, ActivePointerKey, SQLiteDbContext.DefaultVectorTable, SpaceTablePrefix.Length, SpaceTablePrefix);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The plain SQLite store keeps one table per embedding space: <c>vectors</c> for the first recorded identity, then
    /// <c>vectors_&lt;fingerprint&gt;_&lt;dimension&gt;</c> for each space a switch builds.
    /// </remarks>
    public override bool SupportsEmbeddingSpaces => true;

    /// <inheritdoc />
    public override async Task<IReadOnlyList<string>> GetChunkIdsMissingFromSpaceAsync(EmbeddingIdentity space, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var state = await ReadSpacesAsync(cancellationToken);
        var target = InactiveTableFor(state, space);

        await using var context = await OpenTableAsync(state.ActiveTable, cancellationToken);
        if (!await TableExistsAsync(context, target, cancellationToken))
            return await context.Vectors.OrderBy(v => v.Id).Select(v => v.Id).Take(limit).ToListAsync(cancellationToken);

        // Table names come from this class (MissingFrom); the limit is a parameter.
        var sql = "SELECT a.\"Id\" AS \"Value\" FROM " + MissingFrom(state.ActiveTable, target) + " ORDER BY a.\"Id\" LIMIT {0}";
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

        var state = await ReadSpacesAsync(cancellationToken);
        var target = InactiveTableFor(state, space);
        await RegisterSpaceAsync(state, target, space, cancellationToken);

        await using var context = await OpenTableAsync(target, cancellationToken);
        if (chunks.Count == 0)
            return;

        var ids = chunks.Select(c => c.EnsureId()).ToList();
        var existing = await context.Vectors.AsTracking()
            .Where(v => ids.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id, StringComparer.Ordinal, cancellationToken);
        foreach (var chunk in chunks)
            Upsert(context, existing.GetValueOrDefault(chunk.Id), chunk);
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The check and the flip run in one SQLite write transaction (<c>BEGIN IMMEDIATE</c>), so no write can land in the
    /// active table between the check that the new space holds all of it and the pointer moving.
    /// </remarks>
    public override async Task<bool> TryActivateSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        var outside = await ReadSpacesAsync(cancellationToken);
        if (outside.ActiveIdentity == space)
            return true;
        var targetTable = InactiveTableFor(outside, space);
        await RegisterSpaceAsync(outside, targetTable, space, cancellationToken);
        await (await OpenTableAsync(targetTable, cancellationToken)).DisposeAsync();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var connection = context.Database.GetDbConnection();
        var dbTransaction = transaction.GetDbTransaction();

        // Read again under the write lock: another switch may have moved the pointer meanwhile.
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
        await NonQueryAsync(connection, dbTransaction,
            $"DELETE FROM \"{target}\" WHERE \"Id\" NOT IN (SELECT \"Id\" FROM \"{active}\")", cancellationToken);
        await NonQueryAsync(connection, dbTransaction,
            $"UPDATE \"{target}\" AS t SET \"DocumentId\" = a.\"DocumentId\", \"ChunkIndex\" = a.\"ChunkIndex\", " +
            "\"TotalChunks\" = a.\"TotalChunks\", \"TokenCount\" = a.\"TokenCount\", \"Metadata\" = a.\"Metadata\" " +
            $"FROM \"{active}\" AS a WHERE a.\"Id\" = t.\"Id\"", cancellationToken);
        await NonQueryAsync(connection, dbTransaction,
            "INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ($key, $value) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
            cancellationToken, ("$key", ActivePointerKey), ("$value", target));

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Dropping the space of the <c>vectors</c> table empties that table (the store provisions it at start-up) and forgets its identity.</remarks>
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

        if (table == SQLiteDbContext.DefaultVectorTable)
        {
            await ExecuteAsync($"DELETE FROM \"{table}\"", cancellationToken);
        }
        else
        {
            await ExecuteAsync($"DROP TABLE IF EXISTS \"{table}\"", cancellationToken);
            _provisionedTables.TryRemove(table, out _);
        }

        await ExecuteAsync("DELETE FROM fluxindex_vector_identity WHERE store_key = {0}", cancellationToken, table);
        return true;
    }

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

    /// <summary>Records <paramref name="table"/> as the space of <paramref name="space"/> before the table is created, so no space table exists unrecorded.</summary>
    private async Task RegisterSpaceAsync(SpaceState state, string table, EmbeddingIdentity space, CancellationToken cancellationToken)
    {
        if (state.Tables.ContainsKey(table))
            return;
        await ExecuteAsync(
            "INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({0}, {1}) ON CONFLICT (store_key) DO NOTHING",
            cancellationToken, table, EmbeddingIdentityRecord.Format(space));
    }

    /// <summary>
    /// FROM clause (aliases <c>a</c> = active, <c>t</c> = target) selecting the active rows the target lacks, holds without a
    /// vector, or holds with other text. Table names come from this class, never from input.
    /// </summary>
    private static string MissingFrom(string active, string target) =>
        $"\"{active}\" AS a LEFT JOIN \"{target}\" AS t ON t.\"Id\" = a.\"Id\" " +
        "WHERE t.\"Id\" IS NULL OR t.\"Embedding\" IS NULL OR t.\"Content\" IS NOT a.\"Content\"";

    private static async Task<bool> TableExistsAsync(SQLiteDbContext context, string table, CancellationToken cancellationToken) =>
        await context.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = {table}")
            .SingleAsync(cancellationToken) > 0;

    private static async Task<object?> ScalarAsync(DbConnection connection, DbTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task NonQueryAsync(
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

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    #endregion

    #region VectorStoreBase Core Implementations

    protected override async Task<string> StoreCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken, checkBinding: true);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed

        // Honour the caller's chunk id (see SQLiteVecVectorStore.StoreCoreAsync); re-storing an id
        // updates the row instead of adding a second one.
        var id = chunk.EnsureId();
        var existing = await context.Vectors
            .AsTracking()
            .FirstOrDefaultAsync(v => v.Id == id, cancellationToken);
        Upsert(context, existing, chunk);

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return id;
    }

    protected override async Task<DocumentChunk?> GetCoreAsync(string id, CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);

        var entity = await context.Vectors
            .FirstOrDefaultAsync(v => v.Id == id, cancellationToken);

        return entity == null ? null : MapToChunk(entity);
    }

    protected override async Task<IEnumerable<ScoredChunk>> SearchCoreAsync(
        float[] queryEmbedding,
        int topK,
        Dictionary<string, object>? filters,
        CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken, checkBinding: true);

        var matcher = MetadataFilterMatcher.Compile(filters);

        // Load the vectors for in-memory search: all of them, or only a document scope's (FilterKeys.DocumentId - what
        // folder and file scopes send), resolved through the DocumentId index so a scoped search reads what the scope holds.
        var vectors = context.Vectors.Where(v => v.Embedding != null);
        if (matcher.DocumentIds is { } documentScope)
        {
            var scope = documentScope.ToList();
            vectors = vectors.Where(v => scope.Contains(v.DocumentId));
        }

        var entities = await vectors.ToListAsync(cancellationToken);

        if (entities.Count == 0) return [];

        // Pre-compute query magnitude for optimization
        var queryMagnitude = ComputeMagnitude(queryEmbedding);
        if (queryMagnitude == 0) return [];

        // Compute similarities using centralized utilities.
        // Metadata filters MUST be applied before the topK*2 trim below — otherwise
        // higher-scoring non-matching chunks crowd matching ones out of the window.
        var results = new List<ScoredChunk>();

        foreach (var entity in entities)
        {
            if (entity.Embedding == null) continue;

            var chunk = MapToChunk(entity);
            if (!matcher.Matches(chunk.DocumentId, chunk.Metadata))
                continue;

            var score = ComputeFastCosineSimilarity(queryEmbedding, entity.Embedding, queryMagnitude);
            results.Add(new ScoredChunk(chunk, score));
        }

        // Return all results - minScore filtering and sorting handled by base class
        return results.OrderByDescending(r => r.Score).Take(topK * 2);
    }

    protected override async Task<bool> DeleteCoreAsync(string id, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed

        // AsTracking: NoTracking context, and Remove() on a detached instance throws when the
        // same row is already tracked (a Store in the same scope leaves it so).
        var entity = await context.Vectors
            .AsTracking()
            .FirstOrDefaultAsync(v => v.Id == id, cancellationToken);

        if (entity == null) return false;

        context.Vectors.Remove(entity);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    protected override async Task<bool> UpdateCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken, checkBinding: true);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed

        // AsTracking regardless of how this context happens to be registered — the sibling
        // stores are NoTracking for read performance, and under that registration an untracked
        // entity's mutations are dropped without a word.
        var entity = await context.Vectors.AsTracking()
            .FirstOrDefaultAsync(v => v.Id == chunk.Id, cancellationToken);

        if (entity == null) return false;

        entity.Content = chunk.Content;
        entity.Embedding = chunk.Embedding?.ToArray();
        entity.VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision;
        entity.TokenCount = chunk.TokenCount;
        entity.TotalChunks = chunk.TotalChunks;
        entity.Metadata = chunk.Metadata ?? new();

        var hadChanges = context.ChangeTracker.HasChanges();
        var written = await context.SaveChangesAsync(cancellationToken);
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

        var entities = await context.Vectors
            .AsTracking()
            .Where(v => v.DocumentId == documentId)
            .ToListAsync(cancellationToken);

        if (entities.Count == 0) return false;

        context.Vectors.RemoveRange(entities);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <inheritdoc />
    protected override async Task<int?> CountVectorsOutsideSpaceCoreAsync(string vectorSpaceRevision, CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        return await OutsideSpace(context, vectorSpaceRevision).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<string>?> GetChunkIdsOutsideSpaceCoreAsync(string vectorSpaceRevision, int limit, CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        return await OutsideSpace(context, vectorSpaceRevision)
            .OrderBy(v => v.Id)
            .Select(v => v.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<int?> AdoptUnrecordedVectorsCoreAsync(string vectorSpaceRevision, CancellationToken cancellationToken)
    {
        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed
        var adopted = await context.Vectors
            .Where(v => v.Embedding != null && v.VectorSpaceRevision == null)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.VectorSpaceRevision, vectorSpaceRevision), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return adopted;
    }

    /// <summary>Rows that hold a vector not computed in <paramref name="vectorSpaceRevision"/> (or whose revision was never recorded).</summary>
    private static IQueryable<VectorEntity> OutsideSpace(SQLiteDbContext context, string vectorSpaceRevision) =>
        context.Vectors.Where(v => v.Embedding != null && (v.VectorSpaceRevision == null || v.VectorSpaceRevision != vectorSpaceRevision));

    protected override async Task<int> CountCoreAsync(CancellationToken cancellationToken)
    {
        await using var context = await OpenActiveAsync(cancellationToken);
        return await context.Vectors.CountAsync(cancellationToken);
    }

    /// <inheritdoc />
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
        foreach (var table in state.Tables.Keys.Where(t => t != SQLiteDbContext.DefaultVectorTable))
        {
            await ExecuteAsync($"DROP TABLE IF EXISTS \"{table}\"", cancellationToken);
            _provisionedTables.TryRemove(table, out _);
        }

        await ExecuteAsync($"DELETE FROM \"{SQLiteDbContext.DefaultVectorTable}\"", cancellationToken);
    }

    /// <inheritdoc />
    public override async Task<int> DeleteByFilterAsync(
        Dictionary<string, object> filters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        if (filters.Count == 0)
            throw new ArgumentException(
                "Filter must contain at least one key/value; use ClearAsync to remove all vectors.",
                nameof(filters));

        var (context, transaction) = await BeginActiveWriteAsync(cancellationToken);
        await using var ownedContext = context;
        await using var ownedTransaction = transaction; // disposed first; rolls back unless committed

        var entities = await context.Vectors.AsTracking().ToListAsync(cancellationToken);
        var deleteMatcher = MetadataFilterMatcher.Compile(filters);
        var matched = entities
            .Where(v => deleteMatcher.Matches(v.DocumentId, MapToChunk(v).Metadata))
            .ToList();

        if (matched.Count == 0)
            return 0;

        context.Vectors.RemoveRange(matched);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return matched.Count;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The primary key cannot be changed in place through EF Core, so each row is re-inserted under its new id and
    /// the old row deleted — in one <c>SaveChanges</c>, which is one transaction. The embedding column is copied as
    /// stored.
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

        DocumentReassignment.EnsureCovered(rows.Select(r => r.Id), chunkIdMap);

        if (await context.Vectors.AnyAsync(v => v.DocumentId == newDocumentId, cancellationToken))
            throw DocumentReassignment.TargetDocumentNotEmpty(newDocumentId);

        var newIds = rows.Select(r => chunkIdMap[r.Id]).ToList();
        var taken = await context.Vectors
            .Where(v => newIds.Contains(v.Id))
            .Select(v => v.Id)
            .ToListAsync(cancellationToken);
        if (taken.Count > 0)
            throw DocumentReassignment.TargetChunkIdsTaken(taken);

        foreach (var row in rows)
        {
            var newId = chunkIdMap[row.Id];
            context.Vectors.Add(new VectorEntity
            {
                Id = newId,
                DocumentId = newDocumentId,
                ChunkIndex = row.ChunkIndex,
                TotalChunks = row.TotalChunks,
                Content = row.Content,
                Embedding = row.Embedding,
                VectorSpaceRevision = row.VectorSpaceRevision,
                TokenCount = row.TokenCount,
                Metadata = DocumentReassignment.RewriteMetadata(
                    row.Metadata, oldDocumentId, newDocumentId, newId, metadataUpdates)
            });
        }

        context.Vectors.RemoveRange(rows);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return rows.Count;
    }

    /// <summary>Adds <paramref name="chunk"/> under its id, or overwrites <paramref name="existing"/> (the tracked row of that id).</summary>
    private static void Upsert(SQLiteDbContext context, VectorEntity? existing, DocumentChunk chunk)
    {
        if (existing == null)
        {
            context.Vectors.Add(new VectorEntity
            {
                Id = chunk.Id,
                DocumentId = chunk.DocumentId,
                ChunkIndex = chunk.ChunkIndex,
                TotalChunks = chunk.TotalChunks,
                Content = chunk.Content,
                Embedding = chunk.Embedding?.ToArray(),
                VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision,
                TokenCount = chunk.TokenCount,
                Metadata = chunk.Metadata ?? new()
            });
            return;
        }

        existing.DocumentId = chunk.DocumentId;
        existing.ChunkIndex = chunk.ChunkIndex;
        existing.TotalChunks = chunk.TotalChunks;
        existing.Content = chunk.Content;
        existing.Embedding = chunk.Embedding?.ToArray();
        existing.VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision;
        existing.TokenCount = chunk.TokenCount;
        existing.Metadata = chunk.Metadata ?? new();
    }

    #endregion

    #region Overrides for Batch Optimization

    public override async Task<IEnumerable<DocumentChunk>> GetChunksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        await using var context = await OpenActiveAsync(cancellationToken);

        var idList = ids.ToList();
        var entities = await context.Vectors
            .Where(v => idList.Contains(v.Id))
            .ToListAsync(cancellationToken);

        return entities.Select(MapToChunk);
    }

    public override async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        await using var context = await OpenActiveAsync(cancellationToken);
        return await context.Vectors.AnyAsync(v => v.Id == id, cancellationToken);
    }

    #endregion

    /// <summary>
    /// Disposes the initialization lock semaphore.
    /// </summary>
    public void Dispose()
    {
        _initLock.Dispose();
        GC.SuppressFinalize(this);
    }

    #region Private Helper Methods

    private DocumentChunk MapToChunk(VectorEntity entity)
    {
        var chunk = new DocumentChunk
        {
            Id = entity.Id,
            DocumentId = entity.DocumentId,
            ChunkIndex = entity.ChunkIndex,
            // Null only on a schema managed outside FluxIndex that never ran the backfill.
            TotalChunks = entity.TotalChunks ?? 0,
            Content = entity.Content,
            Embedding = entity.Embedding,
            VectorSpaceRevision = entity.VectorSpaceRevision,
            TokenCount = entity.TokenCount,
            Metadata = entity.Metadata
        };

        // Include standard fields in metadata for consumer apps (RAG source citation)
        chunk.Metadata = MetadataHelper.EnsureInitialized(chunk.Metadata);
        chunk.Metadata["chunkIndex"] = chunk.ChunkIndex;
        chunk.Metadata["totalChunks"] = chunk.TotalChunks;
        chunk.Metadata["tokenCount"] = chunk.TokenCount;

        RestoreRichMetadata(chunk);
        return chunk;
    }

    #endregion
}

/// <summary>
/// Vector entity for SQLite storage
/// </summary>
public class VectorEntity
{
    public string Id { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public int ChunkIndex { get; set; }
    /// <summary>
    /// Number of chunks in the document (<c>DocumentChunk.TotalChunks</c>). Nullable so the column can be
    /// added to an existing database in place; <see cref="TotalChunksBackfill"/> fills older rows from a
    /// per-document count right after provisioning.
    /// </summary>
    public int? TotalChunks { get; set; }
    public string Content { get; set; } = string.Empty;
    public float[]? Embedding { get; set; }
    /// <summary>
    /// The vector-space revision <see cref="Embedding"/> was computed in (<c>DocumentChunk.VectorSpaceRevision</c>); null when
    /// none was reported or the row was written before the column existed (it is added in place).
    /// </summary>
    public string? VectorSpaceRevision { get; set; }
    public int TokenCount { get; set; }
    public Dictionary<string, object> Metadata { get; set; } = new();
}
