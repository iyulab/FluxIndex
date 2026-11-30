using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Base;
using FluxIndex.Core.Application.Utilities;
using FluxIndex.Core.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// PostgreSQL with pgvector storage implementation for FluxIndex.
/// Uses pgvector's native cosine distance for efficient vector search.
/// </summary>
public partial class PostgreSQLVectorStore : VectorStoreBase
{
    private readonly IDbContextFactory<FluxIndexDbContext> _contextFactory;
    private readonly PostgreSQLOptions _options;
    private int _identityTableWarned;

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

    // The vectors' embedding identity, one row per vector table. The store is registered per request scope, so only a
    // record in the database lets a later scope or process bound to another model be refused instead of writing a second
    // model's vectors into the same table.
    private const string IdentityStoreKey = "vectors";

    private const string IdentityTable = "fluxindex_vector_identity";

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
            // The table is created on first use, so the first writes on a new database arrive together. "IF NOT EXISTS" is
            // not safe against that: two sessions creating one relation at once can fail with a unique violation on the
            // catalogue (23505) rather than the no-op. Once the table exists nothing needs the lock, so only the creating
            // path takes it (the lock every FluxIndex DDL shares); it is checked again inside, where the statement is a no-op
            // for every caller but the first.
            var exists = await context.Database
                .SqlQuery<bool>($"SELECT to_regclass('fluxindex_vector_identity') IS NOT NULL AS \"Value\"")
                .SingleAsync(cancellationToken);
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
                        "CREATE TABLE IF NOT EXISTS fluxindex_vector_identity (store_key text PRIMARY KEY, identity_record text NOT NULL)",
                        cancellationToken),
                    cancellationToken);
            }

            return context;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc />
    protected override async Task<string?> ReadRecordedIdentityAsync(CancellationToken cancellationToken)
    {
        await using var context = await OpenIdentityTableAsync(cancellationToken);
        if (context is null)
        {
            return null;
        }

        return await context.Database
            .SqlQuery<string>($"SELECT identity_record AS \"Value\" FROM fluxindex_vector_identity WHERE store_key = {IdentityStoreKey}")
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task WriteRecordedIdentityAsync(string record, CancellationToken cancellationToken)
    {
        await using var context = await OpenIdentityTableAsync(cancellationToken);
        if (context is null)
        {
            return;
        }

        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO fluxindex_vector_identity (store_key, identity_record) VALUES ({IdentityStoreKey}, {record}) ON CONFLICT (store_key) DO UPDATE SET identity_record = excluded.identity_record",
            cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ForgetRecordedIdentityAsync(CancellationToken cancellationToken)
    {
        await using var context = await OpenIdentityTableAsync(cancellationToken);
        if (context is null)
        {
            return;
        }

        await context.Database.ExecuteSqlAsync(
            $"DELETE FROM fluxindex_vector_identity WHERE store_key = {IdentityStoreKey}", cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "AutoMigrate is off and table {Table} does not exist: the embedding identity is not recorded, so a store bound to another model is not refused. Create the table with the rest of the schema (store_key text primary key, identity_record text not null) to turn the check on.")]
    private static partial void LogIdentityTableMissing(ILogger logger, string table);

    #endregion

    #region VectorStoreBase Core Implementations

    protected override async Task<string> StoreCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        // Honour the caller's chunk id. Generating one here and returning it instead (what this
        // did before) silently discarded the id every other IVectorStore implementation keeps, so
        // a consumer could not look up its own chunk without holding on to the returned value.
        var id = chunk.EnsureId();
        var metadata = chunk.Metadata ?? new();
        metadata[ChunkStorageId.OriginalIdKey] = id;

        var storageId = ChunkStorageId.ToStorageGuid(id);
        var embedding = chunk.Embedding is not null ? new Vector(chunk.Embedding.ToArray()) : new Vector(Array.Empty<float>());

        // Re-storing an id is an update, not a second row (docs/REFERENCE.md, "Chunk identity").
        // Adding a fresh entity for a key that already exists fails twice over: a tracked instance
        // from an earlier store in the same scope makes Add throw, and a fresh context hits the
        // primary key. AsTracking so the edit below is what SaveChanges writes.
        var existing = await context.Vectors
            .AsTracking()
            .FirstOrDefaultAsync(v => v.Id == storageId, cancellationToken);

        if (existing == null)
        {
            context.Vectors.Add(new VectorEntity
            {
                Id = storageId,
                DocumentId = chunk.DocumentId,
                ChunkIndex = chunk.ChunkIndex,
                TotalChunks = chunk.TotalChunks,
                Content = chunk.Content,
                Embedding = embedding,
                VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision,
                TokenCount = chunk.TokenCount,
                Metadata = metadata
            });
        }
        else
        {
            existing.DocumentId = chunk.DocumentId;
            existing.ChunkIndex = chunk.ChunkIndex;
            existing.TotalChunks = chunk.TotalChunks;
            existing.Content = chunk.Content;
            existing.Embedding = embedding;
            existing.VectorSpaceRevision = chunk.Embedding is null ? null : chunk.VectorSpaceRevision;
            existing.TokenCount = chunk.TokenCount;
            existing.Metadata = metadata;
        }

        await context.SaveChangesAsync(cancellationToken);
        return id;
    }

    protected override async Task<DocumentChunk?> GetCoreAsync(string id, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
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
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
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
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        ArgumentNullException.ThrowIfNull(filters);
        if (filters.Count == 0)
            throw new ArgumentException(
                "Filter must contain at least one key/value; use ClearAsync to remove all vectors.",
                nameof(filters));

        return await context.Vectors
            .Where(BuildMetadataPredicate(filters))
            .ExecuteDeleteAsync(cancellationToken);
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
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        // AsTracking regardless of how this context happens to be registered — the sibling
        // quantized context is NoTracking, where Remove() on a detached instance throws if the
        // same row is already tracked.
        var entity = await context.Vectors
            .AsTracking()
            .FirstOrDefaultAsync(v => v.Id == ChunkStorageId.ToStorageGuid(id), cancellationToken);

        if (entity == null) return false;

        context.Vectors.Remove(entity);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    protected override async Task<bool> UpdateCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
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
        return !hadChanges || written > 0;
    }

    protected override async Task<IEnumerable<DocumentChunk>> GetByDocumentIdCoreAsync(
        string documentId,
        CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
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
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.Vectors
            .AsTracking()
            .Where(v => v.DocumentId == documentId)
            .ToListAsync(cancellationToken);

        if (entities.Count == 0) return false;

        context.Vectors.RemoveRange(entities);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    protected override async Task<int> CountCoreAsync(CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Vectors.CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Every row of this store holds a vector, so every row whose revision differs or was never recorded counts.</remarks>
    protected override async Task<int?> CountVectorsOutsideSpaceCoreAsync(string vectorSpaceRevision, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await OutsideSpace(context, vectorSpaceRevision).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Returns the chunk ids the caller stored (the original id kept in metadata), ordered by storage key.</remarks>
    protected override async Task<IReadOnlyList<string>?> GetChunkIdsOutsideSpaceCoreAsync(string vectorSpaceRevision, int limit, CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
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
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Vectors
            .Where(v => v.VectorSpaceRevision == null)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.VectorSpaceRevision, vectorSpaceRevision), cancellationToken);
    }

    private static IQueryable<VectorEntity> OutsideSpace(FluxIndexDbContext context, string vectorSpaceRevision) =>
        context.Vectors.Where(v => v.VectorSpaceRevision == null || v.VectorSpaceRevision != vectorSpaceRevision);

    public override async Task<int> GetDistinctDocumentCountAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Vectors
            .Select(v => v.DocumentId)
            .Distinct()
            .CountAsync(cancellationToken);
    }

    protected override async Task ClearCoreAsync(CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync("TRUNCATE TABLE vectors", cancellationToken);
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
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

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
        return rows.Count;
    }

    #endregion

    #region Overrides for Batch Optimization

    public override async Task<IEnumerable<DocumentChunk>> GetChunksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var guids = ids.Select(ChunkStorageId.ToStorageGuid).ToList();
        var entities = await context.Vectors
            .Where(v => guids.Contains(v.Id))
            .ToListAsync(cancellationToken);

        return entities.Select(MapToChunk);
    }

    public override async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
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
