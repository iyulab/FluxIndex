using System.Globalization;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace FluxIndex.Storage.SQLite;

// Embedding spaces of the sqlite-vec store. A space is one fingerprinted vec0 table (chunk_embeddings_<fingerprint>); the
// chunk text, metadata and keyword index live once in vector_chunks and are shared by every space. Two rows of
// fluxindex_vector_identity carry the switch:
//   vec0:active        the identity of the active space, written by the first TryActivateSpaceAsync. Its presence means the
//                      database is switch-managed: from then on a store bound to another identity is refused.
//   vec0:space:<fp>    the identity of a space a switch built (or left behind), so it can be listed and dropped.
// A database that never switched has neither row and behaves as before: the active identity is the one last written (the
// `vec0` row), and binding another model writes into that model's own table.
//
// The invariant that makes "is the chunk in that space?" a question of presence: whenever a write changes a chunk's text, its
// vector is deleted from every vec0 table, and a space is only given a vector for text that is still the chunk's text.
public partial class SQLiteVecVectorStore
{
    private const string ActivePointerKey = "vec0:active";
    private const string SpaceKeyPrefix = "vec0:space:";

    /// <inheritdoc />
    /// <remarks>
    /// The sqlite-vec store keeps one vec0 table per embedding space. Once a switch has activated a space, a store bound to
    /// another embedding identity is refused (<see cref="EmbeddingModelMismatchException"/>); a database that has never
    /// switched keeps the earlier behaviour, where binding another model writes into that model's own table. A store running
    /// on its fallback (<see cref="SQLiteVecOptions.FallbackToInMemoryOnError"/> on a platform without the extension) keeps no
    /// spaces: the space members throw <see cref="NotSupportedException"/> there.
    /// </remarks>
    public bool SupportsEmbeddingSpaces => _options.UseSQLiteVec;

    /// <summary>The identity of the active space as recorded in the database: the switch pointer, else the last write.</summary>
    private static async Task<(EmbeddingIdentity? Active, bool SwitchManaged)> ReadActiveAsync(SQLiteVecDbContext context, CancellationToken cancellationToken)
    {
        await EnsureIdentityTableAsync(context, cancellationToken);
        var rows = await context.Database
            .SqlQuery<IdentityRow>($"SELECT store_key AS StoreKey, identity_record AS IdentityRecord FROM fluxindex_vector_identity WHERE store_key = {ActivePointerKey} OR store_key = {IdentityStoreKey}")
            .ToListAsync(cancellationToken);
        var pointer = rows.FirstOrDefault(r => r.StoreKey == ActivePointerKey)?.IdentityRecord;
        if (pointer is not null)
            return (EmbeddingIdentityRecord.Parse(pointer), true);
        return (EmbeddingIdentityRecord.Parse(rows.FirstOrDefault(r => r.StoreKey == IdentityStoreKey)?.IdentityRecord), false);
    }

    private sealed class IdentityRow
    {
        public string StoreKey { get; set; } = "";
        public string IdentityRecord { get; set; } = "";
    }

    /// <summary>
    /// Refuses a store bound to an identity other than the active one, once the database is switch-managed. Read inside the
    /// caller's write transaction, so a write either commits before a switch's completeness check or sees the moved pointer.
    /// </summary>
    private async Task ThrowIfSwitchedAwayAsync(SQLiteVecDbContext context, CancellationToken cancellationToken)
    {
        if (_boundIdentity is not { } bound)
            return;
        var (active, switchManaged) = await ReadActiveAsync(context, cancellationToken);
        if (switchManaged && active is not null && active != bound)
            throw new EmbeddingModelMismatchException(active, bound);
    }

    /// <summary>The vec0 table of <paramref name="space"/>, which must not be the active space nor share its table.</summary>
    private static string InactiveTableFor(EmbeddingIdentity? active, EmbeddingIdentity space)
    {
        if (active is null)
            throw new InvalidOperationException(
                "The store has recorded no embedding identity, so there is no active embedding space to switch from.");
        if (active == space)
            throw new InvalidOperationException($"Embedding space {space} is the active space.");
        if (active.Fingerprint == space.Fingerprint)
            throw new InvalidOperationException(
                $"Embedding space {space} has the fingerprint of the active space {active}, so both would be the vec0 table " +
                $"chunk_embeddings_{space.Fingerprint}. Spaces that differ only in dimension cannot be kept side by side; " +
                "re-index into a new database, or give the next model a Revision.");
        return TableOf(space);
    }

    private static string TableOf(EmbeddingIdentity identity) => $"chunk_embeddings_{identity.Fingerprint}";

    private static async Task<bool> VecTableExistsAsync(SQLiteVecDbContext context, string table, CancellationToken cancellationToken) =>
        await context.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = {table}")
            .SingleAsync(cancellationToken) > 0;

    /// <summary>The ids of the active space's vectors that <paramref name="target"/> does not hold. Both names come from <see cref="TableOf"/>.</summary>
    private static string MissingFromSql(string active, string target) =>
        $"SELECT chunk_id AS \"Value\" FROM {active} WHERE chunk_id NOT IN (SELECT chunk_id FROM {target})";

    /// <inheritdoc />
    /// <remarks>
    /// A chunk is missing when the active space holds a vector for it and the space of <paramref name="space"/> does not. A
    /// write that changes a chunk's text deletes its vector from every space, so a rewritten chunk is missing again.
    /// </remarks>
    public async Task<IReadOnlyList<string>> GetChunkIdsMissingFromSpaceAsync(EmbeddingIdentity space, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await EnsureInitializedAsync(cancellationToken);
        ThrowIfNoSpaces();

        await using var context = await OpenContextAsync(cancellationToken);
        var (active, _) = await ReadActiveAsync(context, cancellationToken);
        var target = InactiveTableFor(active, space);
        var activeTable = TableOf(active!);
        if (!await VecTableExistsAsync(context, activeTable, cancellationToken))
            return [];

        // Table names come from TableOf (a fingerprint is 8 hex characters); the limit is a parameter.
        var sql = await VecTableExistsAsync(context, target, cancellationToken)
            ? MissingFromSql(activeTable, target) + " ORDER BY chunk_id LIMIT {0}"
            : $"SELECT chunk_id AS \"Value\" FROM {activeTable} ORDER BY chunk_id LIMIT {{0}}";
        return await context.Database.SqlQueryRaw<string>(sql, limit).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The vectors go to the space's own vec0 table, created on first use with the space's dimension and the store's
    /// <see cref="SQLiteVecOptions.VecTableOptions"/>. A chunk whose text changed (or that was deleted) since it was read is
    /// skipped: the vector describes text the chunk no longer has, and the next build pass reads it again.
    /// </remarks>
    public async Task StoreInSpaceAsync(EmbeddingIdentity space, IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken = default)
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

        await EnsureInitializedAsync(cancellationToken);
        ThrowIfNoSpaces();

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var context = await OpenContextAsync(cancellationToken);
            var (active, _) = await ReadActiveAsync(context, cancellationToken);
            var target = InactiveTableFor(active, space);

            await RegisterSpaceTableAsync(context, space, target, cancellationToken);
            await EnsureVectorSpaceTableAsync(context, cancellationToken);
            if (chunks.Count == 0)
                return;

            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var ids = chunks.Select(c => c.EnsureId()).Distinct(StringComparer.Ordinal).ToList();
            var current = await context.VectorChunks
                .Where(c => ids.Contains(c.Id))
                .Select(c => new { c.Id, c.Content })
                .ToDictionaryAsync(c => c.Id, c => c.Content, StringComparer.Ordinal, cancellationToken);

            // target comes from TableOf (8 hex characters); the values are parameters.
            var insertSql = $"INSERT INTO {target} (chunk_id, embedding) VALUES ({{0}}, {{1}})";
            var written = new List<(string Id, string? Revision)>();
            foreach (var chunk in chunks)
            {
                if (!current.TryGetValue(chunk.Id, out var text) || !string.Equals(text, chunk.Content, StringComparison.Ordinal))
                    continue;
                var vector = "[" + string.Join(",", chunk.Embedding!.Select(f => f.ToString("R", CultureInfo.InvariantCulture))) + "]";
                await context.DeleteVectorRowAsync(target, chunk.Id, cancellationToken);
                await context.Database.ExecuteSqlRawAsync(insertSql, [chunk.Id, vector], cancellationToken);
                written.Add((chunk.Id, chunk.VectorSpaceRevision));
            }

            await WriteVectorSpacesAsync(context, space.Fingerprint, written, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The check and the flip run in one SQLite write transaction, and every write reads the active space inside its own
    /// write transaction, so a write either commits before the check (and is seen by it) or sees the moved pointer. Writes and searches of a store
    /// bound to the previous model are refused from then on.
    /// </remarks>
    public async Task<bool> TryActivateSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        await EnsureInitializedAsync(cancellationToken);
        ThrowIfNoSpaces();

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var context = await OpenContextAsync(cancellationToken);
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

            // Read under the write lock: another switch may have moved the pointer meanwhile.
            var (active, _) = await ReadActiveAsync(context, cancellationToken);
            if (active == space)
                return true;
            var target = InactiveTableFor(active, space);
            var activeTable = TableOf(active!);
            var activeExists = await VecTableExistsAsync(context, activeTable, cancellationToken);
            if (!await VecTableExistsAsync(context, target, cancellationToken))
            {
                // No vector was ever stored in the space: complete only when the active space holds none either.
                var anyActiveSql = $"SELECT COUNT(*) AS \"Value\" FROM (SELECT 1 FROM {activeTable} LIMIT 1)";
                if (activeExists && await context.Database.SqlQueryRaw<int>(anyActiveSql).SingleAsync(cancellationToken) > 0)
                    return false;
                await RegisterSpaceTableAsync(context, space, target, cancellationToken);
            }
            else if (activeExists)
            {
                var missingSql = MissingFromSql(activeTable, target) + " LIMIT 1";
                var missing = await context.Database
                    .SqlQueryRaw<string>(missingSql)
                    .ToListAsync(cancellationToken);
                if (missing.Count > 0)
                    return false;

                // Vectors the active space no longer holds (a chunk deleted, or re-stored without a vector, during the build).
                var gone = $" WHERE chunk_id NOT IN (SELECT chunk_id FROM {activeTable})";
                if (_options.SecureDelete)
                {
                    var zeroSql = SQLiteVecDbContext.ZeroVectorSql(target) + gone;
                    await context.Database.ExecuteSqlRawAsync(zeroSql, cancellationToken);
                }

                var pruneSql = $"DELETE FROM {target}" + gone;
                await context.Database.ExecuteSqlRawAsync(pruneSql, cancellationToken);
            }

            var previous = EmbeddingIdentityRecord.Format(active!);
            var next = EmbeddingIdentityRecord.Format(space);
            await context.Database.ExecuteSqlAsync(
                $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({SpaceKeyPrefix + active!.Fingerprint}, {previous}) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
                cancellationToken);
            await context.Database.ExecuteSqlAsync(
                $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({SpaceKeyPrefix + space.Fingerprint}, {next}) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
                cancellationToken);
            await context.Database.ExecuteSqlAsync(
                $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({ActivePointerKey}, {next}) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
                cancellationToken);
            await context.Database.ExecuteSqlAsync(
                $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({IdentityStoreKey}, {next}) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Drops the space's vec0 table and its revision rows. Only spaces a switch built or left behind are known by identity; a
    /// table written by binding another model to a database that never switched is listed by
    /// <see cref="IVectorStoreManager.ListCollectionsAsync"/> and removed with <see cref="IVectorStoreManager.DeleteCollectionAsync"/>.
    /// </remarks>
    public async Task<bool> DropEmbeddingSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        await EnsureInitializedAsync(cancellationToken);
        ThrowIfNoSpaces();

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var context = await OpenContextAsync(cancellationToken);
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var (active, _) = await ReadActiveAsync(context, cancellationToken);
            if (active == space)
                throw new InvalidOperationException(
                    $"Embedding space {space} is the active space and cannot be dropped; switch to another model first.");

            var key = SpaceKeyPrefix + space.Fingerprint;
            var record = await context.Database
                .SqlQuery<string>($"SELECT identity_record AS \"Value\" FROM fluxindex_vector_identity WHERE store_key = {key}")
                .FirstOrDefaultAsync(cancellationToken);
            if (EmbeddingIdentityRecord.Parse(record) != space)
                return false;
            if (active is not null && active.Fingerprint == space.Fingerprint)
                throw new InvalidOperationException(
                    $"Embedding space {space} shares the vec0 table of the active space {active} and cannot be dropped.");

            var dropSql = $"DROP TABLE IF EXISTS {TableOf(space)}";
            await context.Database.ExecuteSqlRawAsync(dropSql, cancellationToken);
            await context.Database.ExecuteSqlAsync($"DELETE FROM fluxindex_vector_space WHERE fingerprint = {space.Fingerprint}", cancellationToken);
            await context.Database.ExecuteSqlAsync($"DELETE FROM fluxindex_vector_identity WHERE store_key = {key}", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>The active vec0 table, once the database is switch-managed; null otherwise.</summary>
    private static async Task<string?> SwitchManagedActiveTableAsync(SQLiteVecDbContext context, CancellationToken cancellationToken)
    {
        var (active, switchManaged) = await ReadActiveAsync(context, cancellationToken);
        return switchManaged && active is not null ? TableOf(active) : null;
    }

    /// <summary>Whether <paramref name="value"/> is an embedding fingerprint (8 lowercase hex characters), safe in a table name.</summary>
    private static bool IsFingerprint(string value) =>
        value.Length == 8 && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>Records <paramref name="space"/> and creates its vec0 table (recorded first, so no space table exists unrecorded).</summary>
    private async Task RegisterSpaceTableAsync(SQLiteVecDbContext context, EmbeddingIdentity space, string table, CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({SpaceKeyPrefix + space.Fingerprint}, {EmbeddingIdentityRecord.Format(space)}) ON CONFLICT (store_key) DO NOTHING",
            cancellationToken);
        await _extensionLoader.CreateVecTableAsync(
            (Microsoft.Data.Sqlite.SqliteConnection)context.Database.GetDbConnection(),
            table, space.Dimension, _options.VecTableOptions, cancellationToken);
    }

    private void ThrowIfNoSpaces()
    {
        if (!_sqliteVecAvailable)
            throw new NotSupportedException(
                "This sqlite-vec store is running without the extension (UseSQLiteVec is off, or the fallback is in use), " +
                "so it keeps no embedding spaces.");
    }
}
