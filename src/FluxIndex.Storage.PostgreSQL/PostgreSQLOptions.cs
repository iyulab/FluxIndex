using FluxIndex.Core.Constants;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// Configuration options for PostgreSQL storage provider
/// </summary>
public class PostgreSQLOptions
{
    /// <summary>
    /// PostgreSQL connection string
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Embedding vector dimensions (default: 1536 for OpenAI text-embedding-3-small)
    /// </summary>
    public int EmbeddingDimensions { get; set; } = EmbeddingDefaults.DefaultVectorDimension;

    /// <summary>
    /// Provision the pgvector extension and this store's tables at start-up — on the SDK builder's
    /// <c>Build()</c> and on host start. <c>false</c> when the schema is managed externally or the role
    /// lacks CREATE EXTENSION; the store then assumes the relations exist. The builder maps
    /// <c>FluxIndexOptions.VectorStore.EnableAutoMigration</c> here. Also read by the quantized store
    /// (<c>PostgreSQLQuantizedOptions</c> inherits it).
    /// </summary>
    public bool AutoMigrate { get; set; } = true;

    /// <summary>
    /// Command timeout in seconds
    /// </summary>
    public int CommandTimeout { get; set; } = 30;

    /// <summary>
    /// What an HNSW index scan does when its candidates run out before the search has <c>topK * 3</c> rows - which a metadata
    /// filter makes likely, because the filter is applied to the candidates the index returns. Default
    /// <see cref="HnswIterativeScan.RelaxedOrder"/>: pgvector (0.8.0 and later) keeps scanning, so a search returns as many
    /// rows as match instead of silently fewer, and the store puts them in distance order. <see cref="HnswIterativeScan.StrictOrder"/>
    /// drops the rows a later round finds nearer than one already returned, which lowers recall for a large <c>topK</c>. <see cref="HnswIterativeScan.Off"/> is pgvector's own
    /// default (the scan stops at <see cref="HnswEfSearch"/> candidates). An older pgvector cannot do it; the store logs one
    /// warning for that database and searches as before.
    /// </summary>
    public HnswIterativeScan HnswIterativeScan { get; set; } = HnswIterativeScan.RelaxedOrder;

    /// <summary>
    /// <c>hnsw.ef_search</c> for each search: how many candidates an HNSW scan keeps (pgvector's default is 40, so an
    /// unfiltered <c>topK</c> above 13 already asks for more than the scan holds unless <see cref="HnswIterativeScan"/> is on).
    /// <c>null</c> leaves the database's own setting.
    /// </summary>
    public int? HnswEfSearch { get; set; }

    /// <summary>
    /// <c>hnsw.max_scan_tuples</c> for each search: the most rows an iterative scan reads before it stops (pgvector's default
    /// is 20,000), so a filter matching a very small share of a large table can still come back short. <c>null</c> leaves the
    /// database's own setting. Ignored when <see cref="HnswIterativeScan"/> is <see cref="HnswIterativeScan.Off"/> and pgvector
    /// predates 0.8.0.
    /// </summary>
    public int? HnswMaxScanTuples { get; set; }
}