using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace FluxIndex.Core.Application.Interfaces;

/// <summary>
/// Interface for reranking search results using cross-encoder models or other techniques
/// </summary>
public interface IReranker
{
    /// <summary>
    /// Reranks a set of retrieval candidates based on their relevance to the query
    /// </summary>
    /// <param name="query">The search query</param>
    /// <param name="candidates">Initial retrieval candidates to rerank</param>
    /// <param name="options">Reranking options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Reranked results ordered by relevance</returns>
    Task<IEnumerable<RerankResult>> RerankAsync(
        string query,
        IEnumerable<RetrievalCandidate> candidates,
        RerankOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets information about the reranker model
    /// </summary>
    RerankModelInfo GetModelInfo();
}

/// <summary>
/// Represents a candidate document for reranking
/// </summary>
public class RetrievalCandidate
{
    public string Id { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public string ChunkId { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public float InitialScore { get; set; }
    public int InitialRank { get; set; }
    public Dictionary<string, object>? Metadata { get; set; }
}

/// <summary>
/// Result after reranking
/// </summary>
public class RerankResult : RetrievalCandidate
{
    public float RerankScore { get; set; }
    public int NewRank { get; set; }
    public float ScoreChange => RerankScore - InitialScore;
    public int RankChange => InitialRank - NewRank;
    public string? Explanation { get; set; }
}

/// <summary>
/// Options for reranking
/// </summary>
public class RerankOptions
{
    /// <summary>
    /// Number of top results to return after reranking
    /// </summary>
    public int TopN { get; set; } = 10;

    /// <summary>
    /// Minimum score a result must reach to be returned. <c>null</c> (the default) applies no
    /// threshold.
    /// </summary>
    /// <remarks>
    /// The value is compared on the reranker's own score scale, and that scale is not the same
    /// everywhere: a reranker that answers in (0, 1) and one that returns raw logits (where
    /// relevant documents routinely score below zero) need different numbers. That is why the
    /// default is "none" rather than <c>0</c> - zero is a real threshold on a logit scale.
    /// </remarks>
    public float? ScoreThreshold { get; set; }

    /// <summary>
    /// Whether to include explanations for reranking decisions
    /// </summary>
    public bool IncludeExplanation { get; set; }

    /// <summary>
    /// Cuts each candidate to this many characters before the model sees it. Null (the default) sends the whole text and
    /// leaves the limit to the model, which counts tokens. Set it to spend less per search, or for a server that refuses
    /// input longer than its model takes instead of truncating it.
    /// </summary>
    public int? MaxContentLength { get; set; }

    /// <summary>
    /// Puts the headings a candidate sits under (<c>heading_path</c> in its metadata) before its text for the model, except those the
    /// text already holds; <see cref="MaxContentLength"/> counts them. On by default. The content of the results stays the
    /// candidate's own. An <see cref="IReranker"/> that does not extend <c>RerankerBase</c> applies it itself.
    /// </summary>
    public bool IncludeHeadings { get; set; } = true;
}

/// <summary>
/// Available reranking models
/// </summary>
public enum RerankModel
{
    /// <summary>
    /// Local similarity-based reranking
    /// </summary>
    Local,
    
    
    /// <summary>
    /// Cohere Rerank API
    /// </summary>
    Cohere,
    
    /// <summary>
    /// Custom implementation
    /// </summary>
    Custom
}

/// <summary>
/// Information about the reranker model
/// </summary>
public class RerankModelInfo
{
    public string Name { get; set; } = string.Empty;
    public RerankModel Type { get; set; }
    public string Version { get; set; } = string.Empty;
    public bool SupportsMultilingual { get; set; }
    public int MaxInputLength { get; set; }
    public float EstimatedLatencyMs { get; set; }
    public bool RequiresApiKey { get; set; }
    public Dictionary<string, object>? Capabilities { get; set; }
}