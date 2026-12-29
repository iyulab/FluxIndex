using FluxImprover.ChunkFiltering;
using FluxImprover.Models;
using FluxImprover.Options;
using FluxIndex.Integrations.FluxImprover.Adapters;
using FluxIndexChunk = Flux.Abstractions.IEnrichedChunk;

namespace FluxIndex.Integrations.FluxImprover.Services;

/// <summary>
/// Wraps FluxImprover's IChunkFilteringService to work with FluxIndex IEnrichedChunk.
/// The model rates each chunk against the query; chunks below the bar are dropped.
/// </summary>
public sealed class ChunkFilteringServiceWrapper
{
    private readonly IChunkFilteringService _filteringService;

    /// <summary>
    /// Creates a new wrapper around FluxImprover's ChunkFilteringService.
    /// </summary>
    /// <param name="filteringService">The FluxImprover filtering service to wrap.</param>
    /// <exception cref="ArgumentNullException">Thrown when filteringService is null.</exception>
    public ChunkFilteringServiceWrapper(IChunkFilteringService filteringService)
    {
        _filteringService = filteringService ?? throw new ArgumentNullException(nameof(filteringService));
    }

    /// <summary>
    /// Filters FluxIndex chunks by the model's rating of each chunk against the query. Without a query, or where the model
    /// gives no rating, text rules rate the chunk; <see cref="ChunkAssessmentResult.ScoreSource"/> says which it was.
    /// </summary>
    /// <param name="chunks">FluxIndex chunks to filter.</param>
    /// <param name="query">Query or context for relevance assessment. Can be null for quality-only filtering.</param>
    /// <param name="options">Filtering options. Uses defaults if null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Filtered chunks with scores and detailed assessment.</returns>
    public async Task<IReadOnlyList<FilteredFluxIndexChunk>> FilterAsync(
        IEnumerable<FluxIndexChunk> chunks,
        string? query,
        ChunkFilteringOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        // Convert FluxIndex chunks to FluxImprover format
        var fluxImproverChunks = chunks.Select(c => CreateChunkFromFluxIndex(c)).ToList();

        // Filter using FluxImprover service
        var filteredResults = await _filteringService.FilterAsync(
            fluxImproverChunks, query, options, cancellationToken);

        // Map back with FluxIndex chunk references
        return MapFilteredResults(filteredResults, chunks.ToList());
    }

    /// <summary>
    /// Rates a single FluxIndex chunk.
    /// </summary>
    /// <param name="chunk">FluxIndex chunk to assess.</param>
    /// <param name="query">Query context for relevance evaluation.</param>
    /// <param name="options">Assessment options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The score, what it comes from, and its factors.</returns>
    public async Task<ChunkAssessmentResult> AssessAsync(
        FluxIndexChunk chunk,
        string? query,
        ChunkFilteringOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        var fluxImproverChunk = CreateChunkFromFluxIndex(chunk);
        var assessment = await _filteringService.AssessAsync(
            fluxImproverChunk, query, options, cancellationToken);

        return ToResult(chunk.ChunkId, chunk.Source.SourceId, assessment);
    }

    /// <summary>
    /// Filters chunks and returns only those that pass the minimum score threshold.
    /// </summary>
    /// <param name="chunks">FluxIndex chunks to filter.</param>
    /// <param name="query">Query context for relevance assessment.</param>
    /// <param name="minScore">Minimum score threshold (0.0 to 1.0). Default is 0.7.</param>
    /// <param name="maxResults">Maximum number of chunks to return. Null for no limit.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Filtered chunks sorted by score descending.</returns>
    public async Task<IReadOnlyList<FluxIndexChunk>> FilterByScoreAsync(
        IEnumerable<FluxIndexChunk> chunks,
        string? query,
        double minScore = 0.7,
        int? maxResults = null,
        CancellationToken cancellationToken = default)
    {
        var options = new ChunkFilteringOptions
        {
            MinRelevanceScore = minScore,
            MaxChunks = maxResults
        };

        var filteredResults = await FilterAsync(chunks, query, options, cancellationToken);

        return filteredResults
            .Where(r => r.Passed)
            .OrderByDescending(r => r.CombinedScore)
            .Select(r => r.OriginalChunk)
            .ToList();
    }

    /// <summary>
    /// Creates a FluxImprover Chunk from a FluxIndex chunk.
    /// </summary>
    private static Chunk CreateChunkFromFluxIndex(FluxIndexChunk chunk)
    {
        var adapter = new EnrichedChunkAdapter(chunk);
        return new Chunk
        {
            Id = adapter.Id,
            Content = adapter.Text,
            Metadata = adapter.Metadata?.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
        };
    }

    /// <summary>
    /// Maps FluxImprover filtered results back to FluxIndex chunks.
    /// </summary>
    private static List<FilteredFluxIndexChunk> MapFilteredResults(
        IReadOnlyList<FilteredChunk> filteredResults,
        IReadOnlyList<FluxIndexChunk> originalChunks)
    {
        var chunkMap = originalChunks.ToDictionary(c => c.ChunkId, c => c);

        return filteredResults.Select(fr =>
        {
            var originalChunk = chunkMap.GetValueOrDefault(fr.Chunk.Id);
            return new FilteredFluxIndexChunk
            {
                OriginalChunk = originalChunk!,
                ChunkId = fr.Chunk.Id,
                RelevanceScore = fr.RelevanceScore,
                QualityScore = fr.QualityScore,
                CombinedScore = fr.CombinedScore,
                Passed = fr.Passed,
                Reason = fr.Reason,
                Assessment = fr.Assessment is null
                    ? null
                    : ToResult(fr.Chunk.Id, originalChunk?.Source.SourceId ?? string.Empty, fr.Assessment)
            };
        }).ToList();
    }

    private static ChunkAssessmentResult ToResult(string chunkId, string sourceId, ChunkAssessment assessment) => new()
    {
        ChunkId = chunkId,
        SourceId = sourceId,
        Score = assessment.Score,
        ScoreSource = assessment.ScoreSource,
        ModelFailure = assessment.ModelFailure,
        Factors = assessment.Factors.Select(f => new AssessmentFactorResult
        {
            Name = f.Name,
            Contribution = f.Contribution,
            Explanation = f.Explanation
        }).ToList()
    };
}

/// <summary>
/// Filtered FluxIndex chunk with scores and assessment details.
/// </summary>
public sealed class FilteredFluxIndexChunk
{
    /// <summary>
    /// The original FluxIndex chunk.
    /// </summary>
    public required FluxIndexChunk OriginalChunk { get; init; }

    /// <summary>
    /// Chunk ID.
    /// </summary>
    public required string ChunkId { get; init; }

    /// <summary>
    /// Relevance score (0.0 to 1.0).
    /// </summary>
    public double RelevanceScore { get; init; }

    /// <summary>
    /// Quality score (0.0 to 1.0).
    /// </summary>
    public double QualityScore { get; init; }

    /// <summary>
    /// Combined score considering relevance and quality weights.
    /// </summary>
    public double CombinedScore { get; init; }

    /// <summary>
    /// Whether the chunk passed the filtering criteria.
    /// </summary>
    public bool Passed { get; init; }

    /// <summary>
    /// Human-readable reason for the filtering decision.
    /// </summary>
    public string Reason { get; init; } = string.Empty;

    /// <summary>
    /// Detailed assessment information.
    /// </summary>
    public ChunkAssessmentResult? Assessment { get; init; }
}

/// <summary>
/// How a FluxIndex chunk was rated, and by what.
/// </summary>
public sealed class ChunkAssessmentResult
{
    /// <summary>
    /// Chunk ID.
    /// </summary>
    public required string ChunkId { get; init; }

    /// <summary>
    /// Source document ID.
    /// </summary>
    public required string SourceId { get; init; }

    /// <summary>
    /// The relevance score (0.0 to 1.0): the rating of <see cref="ScoreSource"/>, weighed with your criteria if you gave any.
    /// </summary>
    public double Score { get; init; }

    /// <summary>
    /// Whether the model rated the chunk, or text rules did because there was no query or the model gave no rating.
    /// </summary>
    public AssessmentSource ScoreSource { get; init; }

    /// <summary>
    /// Why the model's rating is missing although a query was given; null when it is not.
    /// </summary>
    public string? ModelFailure { get; init; }

    /// <summary>
    /// Key factors contributing to the assessment.
    /// </summary>
    public IReadOnlyList<AssessmentFactorResult> Factors { get; init; } = [];
}

/// <summary>
/// Factor contributing to chunk assessment.
/// </summary>
public sealed class AssessmentFactorResult
{
    /// <summary>
    /// Name of the factor.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The factor's score (0.0 to 1.0).
    /// </summary>
    public double Contribution { get; init; }

    /// <summary>
    /// Explanation of the factor's evaluation.
    /// </summary>
    public string Explanation { get; init; } = string.Empty;
}
