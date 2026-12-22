using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Models;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.Core.Domain.Models;
using FluxIndex.Core.Domain.Entities;
using MonitoringThresholds = FluxIndex.Core.Application.Interfaces.QualityThresholds;
using FluxIndex.SDK.Models;
using FluxIndex.SDK.Services;
using DocumentChunkEntity = FluxIndex.Core.Domain.Entities.DocumentChunk;
using DocumentChunkModel = FluxIndex.Core.Domain.Models.CacheDocumentChunk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
// Removed legacy SearchResult alias - using Core types only

namespace FluxIndex.SDK;

/// <summary>
/// FluxIndex 컨텍스트 - Retriever와 Indexer를 통한 간편한 진입점
/// 시맨틱 캐싱을 통한 성능 최적화 지원
/// </summary>
public partial class FluxIndexContext : IFluxIndexContext, IDisposable, IAsyncDisposable
{
    private readonly Retriever _retriever;
    private readonly Indexer _indexer;
    private readonly ISemanticCacheService? _cacheService;
    private readonly IHybridSearchService? _hybridSearchService;
    private readonly ISmallToBigRetriever? _smallToBigRetriever;
    private readonly IQualityMonitoringService? _qualityMonitor;
    private readonly IAdaptiveSearchService? _adaptiveSearchService;
    private readonly ILogger<FluxIndexContext> _logger;
    // Null: the cache's own configured threshold decides (SemanticCacheOptions.SimilarityThreshold unset).
    private readonly float? _cacheSimilarityThreshold;
    private bool _disposed;

    // The request a semantic cache entry answered, stored with it (SearchMetadata.AdditionalProperties) so a later hit
    // is used only for a request those results can answer.
    private const string CachedMaxResultsKey = "fluxindex.maxResults";
    private const string CachedMinScoreKey = "fluxindex.minScore";

    public FluxIndexContext(
        Retriever retriever,
        Indexer indexer,
        IServiceProvider serviceProvider,
        ILogger<FluxIndexContext>? logger = null,
        ISemanticCacheService? cacheService = null,
        IHybridSearchService? hybridSearchService = null,
        ISmallToBigRetriever? smallToBigRetriever = null,
        IQualityMonitoringService? qualityMonitor = null,
        IAdaptiveSearchService? adaptiveSearchService = null,
        Configuration.SemanticCacheOptions? semanticCacheOptions = null)
    {
        _retriever = retriever;
        _indexer = indexer;
        ServiceProvider = serviceProvider;
        _cacheService = cacheService;
        _hybridSearchService = hybridSearchService;
        _smallToBigRetriever = smallToBigRetriever;
        _qualityMonitor = qualityMonitor;
        _adaptiveSearchService = adaptiveSearchService;
        _cacheSimilarityThreshold = semanticCacheOptions?.SimilarityThreshold;
        _logger = logger ?? NullLogger<FluxIndexContext>.Instance;

        if (_cacheService != null)
        {
            LogSemanticCachingEnabled(_logger);
        }

        if (_qualityMonitor != null)
        {
            LogQualityMonitoringEnabled(_logger);
            _ = _qualityMonitor.StartMonitoringAsync();
        }

        if (_hybridSearchService != null)
        {
            LogHybridSearchEnabled(_logger);
        }

        if (_smallToBigRetriever != null)
        {
            LogSmallToBigEnabled(_logger);
        }

        if (_adaptiveSearchService != null)
        {
            LogAdaptiveSearchEnabled(_logger);
        }
    }

    /// <summary>
    /// Retriever 접근자
    /// </summary>
    public Retriever Retriever => _retriever;

    /// <summary>
    /// Indexer 접근자
    /// </summary>
    public Indexer Indexer => _indexer;

    /// <summary>
    /// ServiceProvider 접근자
    /// </summary>
    public IServiceProvider ServiceProvider { get; }

    /// <summary>
    /// FluxIndexContext 빌더 생성
    /// </summary>
    public static FluxIndexContextBuilder CreateBuilder()
    {
        return new FluxIndexContextBuilder();
    }

    // Convenience methods - delegate to Retriever

    /// <summary>
    /// 벡터 검색 - 시맨틱 캐싱 지원
    /// </summary>
    /// <remarks>
    /// With a semantic cache registered (<see cref="ISemanticCacheService"/> — opt-in through
    /// <c>SemanticCacheOptions.Provider</c> or <c>ConfigureServices</c>), a search is first looked up there: the results
    /// stored for the most similar earlier query <em>in the same scope</em> answer it when that query asked for at least as
    /// many results with a minimum score no higher, trimmed to this request. Otherwise the search runs and its results are
    /// stored. The scope is the <paramref name="filter"/>'s (<see cref="FilterScope.Of"/>): a filtered search reads and
    /// fills only its scope's entries, so two tenants asking the same question never share an answer. Every indexer write
    /// empties the cache, and a cache that fails is skipped, never the search. Cached results carry no vector/keyword
    /// sub-scores or highlights.
    /// </remarks>
    public async Task<IEnumerable<SearchResult>> SearchAsync(
        string query,
        int? maxResults = null,
        float? minScore = null,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("Query cannot be null or empty", nameof(query));

        var startTime = DateTime.UtcNow;

        // Entries are partitioned by the filter's scope, so a filtered search is cached within its scope only.
        var semanticCache = _cacheService;
        var scope = FilterScope.Of(filter);
        var effectiveMaxResults = maxResults ?? _retriever.Options.DefaultMaxResults;
        var effectiveMinScore = minScore ?? _retriever.Options.DefaultMinScore;

        try
        {
            // 1. 시맨틱 캐시 확인
            if (semanticCache != null)
            {
                var cachedResult = await LookUpSemanticCacheAsync(semanticCache, query, scope, cancellationToken);
                var usable = cachedResult is not null
                    && CanAnswer(cachedResult, effectiveMaxResults, effectiveMinScore);
                if (cachedResult != null && usable)
                {
                    LogCacheHit(_logger, query, cachedResult.SimilarityScore);

                    var cachedResults = ConvertCachedToSDKSearchResults(cachedResult.Results)
                        .Where(r => r.Score >= effectiveMinScore)
                        .Take(effectiveMaxResults)
                        .ToList();

                    // 품질 모니터링 (캐시 히트)
                    if (_qualityMonitor != null)
                    {
                        var responseTime = DateTime.UtcNow - startTime;
                        var metadata = new Dictionary<string, object>
                        {
                            ["cache_hit"] = true,
                            ["search_strategy"] = "cached"
                        };

                        var coreCachedResults = cachedResults.Select(ConvertToCore).ToList();
                        _ = _qualityMonitor.EvaluateSearchQualityAsync(query, coreCachedResults, responseTime, metadata, cancellationToken);
                    }

                    return cachedResults;
                }

                LogCacheMiss(_logger, query);
            }

            // 2. 실제 검색 수행
            var coreResults = await _retriever.SearchAsync(query, maxResults, minScore, filter, cancellationToken);
            var sdkResults = ConvertToSDKSearchResults(coreResults).ToList();

            // 3. 결과 캐싱 (검색 결과가 있는 경우만)
            if (semanticCache != null && sdkResults.Count != 0)
            {
                await StoreInSemanticCacheAsync(
                    semanticCache, query, scope, sdkResults, effectiveMaxResults, effectiveMinScore, cancellationToken);
            }

            var duration = DateTime.UtcNow - startTime;

            // 품질 모니터링 (실제 검색)
            if (_qualityMonitor != null)
            {
                var metadata = new Dictionary<string, object>
                {
                    ["cache_hit"] = false,
                    ["search_strategy"] = "vector"
                };

                var coreSearchResults = sdkResults.Select(ConvertToCore).ToList();
                _ = _qualityMonitor.EvaluateSearchQualityAsync(query, coreSearchResults, duration, metadata, cancellationToken);
            }

            LogSearchCompleted(_logger, query, sdkResults.Count, duration.TotalMilliseconds);

            return sdkResults;
        }
        catch (Exception ex)
        {
            var duration = DateTime.UtcNow - startTime;

            // 품질 모니터링 (검색 실패)
            if (_qualityMonitor != null)
            {
                var failedResults = new List<SearchResult>();
                var metadata = new Dictionary<string, object>
                {
                    ["cache_hit"] = false,
                    ["search_strategy"] = "vector",
                    ["error"] = ex.Message
                };

                var coreFailedResults = failedResults.Select(ConvertToCore).ToList();
                _ = _qualityMonitor.EvaluateSearchQualityAsync(query, coreFailedResults, duration, metadata, cancellationToken);
            }

            LogSearchFailed(_logger, ex, query, duration.TotalMilliseconds);
            throw;
        }
    }

    /// <summary>
    /// 하이브리드 검색 (기존 Retriever 위임)
    /// </summary>
    public async Task<IEnumerable<SearchResult>> HybridSearchAsync(
        string keyword,
        string query,
        int? maxResults = null,
        float vectorWeight = 0.7f,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        var coreResults = await _retriever.HybridSearchAsync(keyword, query, maxResults, vectorWeight, filter, cancellationToken);
        return ConvertToSDKSearchResults(coreResults);
    }

    /// <summary>
    /// 새로운 하이브리드 검색 (HybridSearchService 사용)
    /// </summary>
    public async Task<HybridSearchResponse> HybridSearchV2Async(
        string query,
        FluxIndex.Core.Domain.Models.HybridSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_hybridSearchService == null)
        {
            throw new InvalidOperationException("HybridSearchService is not configured. Please configure it using the FluxIndexClientBuilder.");
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Query cannot be null or empty", nameof(query));
        }

        try
        {
            var startTime = DateTime.UtcNow;
            var response = await _hybridSearchService.SearchAsync(query, options, cancellationToken);
            if (_retriever.RetrievalGuard is { } pipeline)
            {
                response = response with
                {
                    Results = await RagSecurityGuard.ApplyAsync(
                        pipeline, _logger, response.Results,
                        r => new RetrievedItem(r.Chunk.Id, r.Chunk.Content, r.Chunk.DocumentId, r.FusedScore),
                        (r, content) => r with { Chunk = r.Chunk.WithContent(content) },
                        cancellationToken),
                };
            }

            var duration = DateTime.UtcNow - startTime;

            LogHybridSearchCompleted(_logger, query, response.Results.Count, duration.TotalMilliseconds);

            return response;
        }
        catch (Exception ex)
        {
            LogHybridSearchFailed(_logger, ex, query);
            throw;
        }
    }

    #region Adaptive Search Methods (DAT-enabled)

    /// <summary>
    /// Adaptive Search with Dynamic Alpha Tuning (DAT).
    /// Automatically selects optimal search strategy and fusion weights based on query analysis.
    /// Research shows 6.6% improvement in retrieval quality with query-adaptive weights.
    /// </summary>
    /// <param name="query">Search query</param>
    /// <param name="options">Adaptive search options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Adaptive search result with strategy information</returns>
    public async Task<AdaptiveSearchResult> AdaptiveSearchAsync(
        string query,
        AdaptiveSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_adaptiveSearchService == null)
        {
            throw new InvalidOperationException(
                "AdaptiveSearchService is not configured. " +
                "Use FluxIndexContextBuilder to enable adaptive search.");
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Query cannot be null or empty", nameof(query));
        }

        try
        {
            var startTime = DateTime.UtcNow;
            var result = await GuardAsync(await _adaptiveSearchService.SearchAsync(query, options, cancellationToken), cancellationToken);
            var duration = DateTime.UtcNow - startTime;

            var resultCount = result.Documents.Count();
            var strategyName = result.UsedStrategy.ToString();
            LogAdaptiveSearchCompleted(_logger, query, strategyName, resultCount, duration.TotalMilliseconds);

            return result;
        }
        catch (Exception ex)
        {
            LogAdaptiveSearchFailed(_logger, ex, query);
            throw;
        }
    }

    /// <summary>
    /// Adaptive search with forced strategy.
    /// Useful for testing or when a specific strategy is required.
    /// </summary>
    /// <param name="query">Search query</param>
    /// <param name="strategy">Forced search strategy</param>
    /// <param name="options">Adaptive search options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Adaptive search result with strategy information</returns>
    public async Task<AdaptiveSearchResult> AdaptiveSearchWithStrategyAsync(
        string query,
        FluxIndex.Core.Application.Interfaces.SearchStrategy strategy,
        AdaptiveSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_adaptiveSearchService == null)
        {
            throw new InvalidOperationException(
                "AdaptiveSearchService is not configured. " +
                "Use FluxIndexContextBuilder to enable adaptive search.");
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Query cannot be null or empty", nameof(query));
        }

        return await GuardAsync(
            await _adaptiveSearchService.SearchWithStrategyAsync(query, strategy, options, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Adaptive results carry each chunk as a <see cref="Document"/> whose <c>chunk_id</c>/<c>chunk_content</c>
    /// metadata hold the chunk; the documents are built per call, so a sanitized one is rewritten in place.
    /// </summary>
    private async Task<AdaptiveSearchResult> GuardAsync(AdaptiveSearchResult result, CancellationToken cancellationToken)
    {
        if (_retriever.RetrievalGuard is not { } pipeline)
            return result;

        result.Documents = await RagSecurityGuard.ApplyAsync(
            pipeline, _logger, result.Documents,
            d => new RetrievedItem(
                d.Metadata.TryGetValue("chunk_id", out var id) && id is string chunkId ? chunkId : d.Id,
                d.Metadata.TryGetValue("chunk_content", out var text) && text is string content ? content : d.Content,
                d.Id,
                d.Metadata.TryGetValue("relevance_score", out var score) && score is IConvertible convertible
                    ? convertible.ToDouble(System.Globalization.CultureInfo.InvariantCulture) : 0d),
            (d, content) =>
            {
                if (d.Metadata.ContainsKey("chunk_content"))
                    d.Metadata["chunk_content"] = content;
                else
                    d.Content = content;
                return d;
            },
            cancellationToken);
        return result;
    }

    /// <summary>
    /// Indicates whether adaptive search (DAT) is available.
    /// </summary>
    public bool SupportsAdaptiveSearch => _adaptiveSearchService != null;

    /// <summary>
    /// Gets performance report for all search strategies.
    /// </summary>
    public async Task<StrategyPerformanceReport?> GetStrategyPerformanceReportAsync(
        CancellationToken cancellationToken = default)
    {
        if (_adaptiveSearchService == null)
        {
            return null;
        }

        return await _adaptiveSearchService.GetPerformanceReportAsync(cancellationToken);
    }

    /// <summary>
    /// Provides feedback on search results for adaptive learning.
    /// </summary>
    /// <param name="query">Original search query</param>
    /// <param name="result">Search result to provide feedback on</param>
    /// <param name="feedback">User feedback</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task ProvideSearchFeedbackAsync(
        string query,
        AdaptiveSearchResult result,
        UserFeedback feedback,
        CancellationToken cancellationToken = default)
    {
        if (_adaptiveSearchService == null)
        {
            LogFeedbackIgnored(_logger);
            return;
        }

        await _adaptiveSearchService.UpdateFeedbackAsync(query, result, feedback, cancellationToken);
        LogSearchFeedbackRecorded(_logger, query);
    }

    #endregion

    /// <summary>
    /// 문서 조회 (Retriever 위임)
    /// </summary>
    public async Task<Document?> GetDocumentAsync(
        string documentId,
        CancellationToken cancellationToken = default)
    {
        return await _retriever.GetDocumentAsync(documentId, cancellationToken);
    }

    /// <summary>
    /// 문서 수 조회 (Retriever 위임)
    /// </summary>
    public async Task<int> GetDocumentCountAsync(CancellationToken cancellationToken = default)
    {
        var stats = await _retriever.GetStatisticsAsync(cancellationToken);
        return stats.TotalDocuments;
    }

    /// <summary>
    /// 청크 수 조회 (Retriever 위임)
    /// </summary>
    public async Task<int> GetChunkCountAsync(CancellationToken cancellationToken = default)
    {
        var stats = await _retriever.GetStatisticsAsync(cancellationToken);
        return stats.TotalChunks;
    }

    #region Quantized Search Methods

    /// <summary>
    /// 양자화 지원 여부 확인
    /// </summary>
    public bool SupportsQuantization => _retriever.SupportsQuantization;

    /// <summary>
    /// 양자화기 인스턴스
    /// </summary>
    public IVectorQuantizer? Quantizer => _retriever.Quantizer;

    /// <summary>
    /// 양자화 벡터를 사용한 빠른 근사 검색
    /// </summary>
    /// <param name="query">검색 쿼리</param>
    /// <param name="maxResults">최대 결과 수</param>
    /// <param name="minScore">최소 유사도 점수</param>
    /// <param name="cancellationToken">취소 토큰</param>
    /// <returns>검색 결과 목록</returns>
    public async Task<IEnumerable<SearchResult>> SearchQuantizedAsync(
        string query,
        int? maxResults = null,
        float minScore = 0.0f,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("Query cannot be null or empty", nameof(query));

        var coreResults = await _retriever.SearchQuantizedAsync(query, maxResults, minScore, cancellationToken);
        return ConvertToSDKSearchResults(coreResults);
    }

    /// <summary>
    /// 양자화 후보 선택 + 원본 벡터 리랭킹 검색
    /// 양자화로 빠르게 후보군을 선택한 후, 원본 벡터로 정확하게 리랭킹
    /// </summary>
    /// <param name="query">검색 쿼리</param>
    /// <param name="maxResults">최대 결과 수</param>
    /// <param name="candidateMultiplier">후보군 배수 (기본 3배)</param>
    /// <param name="minScore">최소 유사도 점수</param>
    /// <param name="cancellationToken">취소 토큰</param>
    /// <returns>리랭킹된 검색 결과</returns>
    public async Task<IEnumerable<SearchResult>> SearchWithRerankAsync(
        string query,
        int? maxResults = null,
        int candidateMultiplier = 3,
        float minScore = 0.0f,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("Query cannot be null or empty", nameof(query));

        var coreResults = await _retriever.SearchWithRerankAsync(query, maxResults, candidateMultiplier, minScore, cancellationToken);
        return ConvertToSDKSearchResults(coreResults);
    }

    /// <summary>
    /// 양자화 저장소 통계 조회
    /// </summary>
    public async Task<QuantizedStorageStats?> GetQuantizedStatsAsync(CancellationToken cancellationToken = default)
    {
        return await _retriever.GetQuantizedStatsAsync(cancellationToken);
    }

    #endregion

    // Convenience methods - delegate to Indexer

    /// <summary>
    /// 문서 인덱싱 (Indexer 위임)
    /// </summary>
    public async Task<string> IndexAsync(
        Document document,
        CancellationToken cancellationToken = default)
    {
        return await _indexer.IndexDocumentAsync(document, cancellationToken);
    }

    /// <summary>
    /// 청크 인덱싱 (Indexer 위임)
    /// </summary>
    public async Task<string> IndexChunksAsync(
        IEnumerable<DocumentChunkModel> chunks,
        string? documentId = null,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return await _indexer.IndexChunksAsync(chunks, documentId, metadata, cancellationToken);
    }

    /// <summary>
    /// 문서 삭제 (Indexer 위임)
    /// </summary>
    public async Task<bool> DeleteDocumentAsync(
        string documentId,
        CancellationToken cancellationToken = default)
    {
        return await _indexer.DeleteByDocumentIdAsync(documentId, cancellationToken);
    }

    /// <summary>
    /// 문서 업데이트 (Indexer 위임)
    /// </summary>
    public async Task UpdateDocumentAsync(
        string documentId,
        Document updatedDocument,
        CancellationToken cancellationToken = default)
    {
        await _indexer.UpdateDocumentAsync(documentId, updatedDocument, cancellationToken);
    }

    /// <summary>
    /// 통계 조회 - 시맨틱 캐시 통계 포함
    /// </summary>
    public async Task<ClientStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        var retrieverStats = await _retriever.GetStatisticsAsync(cancellationToken);
        var indexerStats = await _indexer.GetStatisticsAsync(cancellationToken);

        // 시맨틱 캐시 통계 수집 (임시 비활성화)
        // Core.Application.Interfaces.CacheStatistics? cacheStats = null;
        // if (_cacheService != null)
        // {
        //     try
        //     {
        //         cacheStats = await _cacheService.GetCacheStatisticsAsync(cancellationToken);
        //     }
        //     catch (Exception ex)
        //     {
        //         _logger.LogWarning(ex, "Failed to get cache statistics");
        //     }
        // }

        return new ClientStatistics
        {
            TotalDocuments = retrieverStats.TotalDocuments,
            TotalChunks = retrieverStats.TotalChunks,
            AverageChunksPerDocument = retrieverStats.AverageChunksPerDocument,
            CacheEnabled = retrieverStats.CacheEnabled || _cacheService != null,
            VectorStoreProvider = retrieverStats.VectorStoreProvider,
            ResolvedStoreName = retrieverStats.ResolvedStoreName,
            DetectedDimension = retrieverStats.DetectedDimension,
            DefaultChunkSize = indexerStats.DefaultChunkSize,
            DefaultChunkOverlap = indexerStats.DefaultChunkOverlap,
            EmbeddingModel = indexerStats.EmbeddingModel,

            // 시맨틱 캐시 통계 추가 (임시 비활성화)
            SemanticCacheEnabled = _cacheService != null,
            CacheHitRate = 0f, // cacheStats?.HitRate ?? 0f,
            CacheResponseTime = 0, // cacheStats?.AverageResponseTimeMs ?? 0,
            CachedItemsCount = 0, // cacheStats?.TotalEntries ?? 0,
            CacheMemoryUsageMB = 0 // cacheStats != null ? cacheStats.CacheSizeBytes / 1024.0 / 1024.0 : 0
        };
    }

    /// <summary>
    /// The registered semantic cache's statistics, as the cache reports them; null when no
    /// <see cref="ISemanticCacheService"/> is registered or the cache could not answer.
    /// </summary>
    public async Task<SemanticCacheStatistics?> GetCacheStatisticsAsync(CancellationToken cancellationToken = default)
    {
        if (_cacheService == null)
            return null;

        try
        {
            return await _cacheService.GetCacheStatisticsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailedToGetCacheStatistics(_logger, ex);
            return null;
        }
    }

    /// <summary>
    /// Pre-loads the semantic cache: runs an unfiltered <see cref="SearchAsync"/> for each query, so its results are
    /// stored and a later similar query is answered from the cache. Returns true when every query was searched, false
    /// when no semantic cache is registered or a search failed (the failure is logged and the rest still run).
    /// </summary>
    /// <param name="commonQueries">Queries to warm; blank ones are skipped, duplicates searched once.</param>
    /// <param name="maxResults">Results stored per query. A cached entry serves later requests for this many results or
    /// fewer, so warm with the largest count your searches ask for. Null uses the search default.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<bool> WarmupCacheAsync(
        IEnumerable<string> commonQueries,
        int? maxResults = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commonQueries);
        if (_cacheService == null)
        {
            LogCacheNotAvailableForWarmup(_logger);
            return false;
        }

        var warmed = true;
        foreach (var query in commonQueries.Where(q => !string.IsNullOrWhiteSpace(q)).Distinct(StringComparer.Ordinal))
        {
            try
            {
                await SearchAsync(query, maxResults, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogCacheWarmupFailed(_logger, ex);
                warmed = false;
            }
        }

        return warmed;
    }

    /// <summary>
    /// 캐시 최적화 실행
    /// </summary>
    public async Task OptimizeCacheAsync(CancellationToken cancellationToken = default)
    {
        if (_cacheService == null)
        {
            LogCacheNotAvailableForOptimization(_logger);
            return;
        }

        try
        {
            await _cacheService.CompactCacheAsync(cancellationToken);
            LogCacheOptimizationCompleted(_logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogCacheOptimizationFailed(_logger, ex);
        }
    }

    /// <summary>
    /// Convert VectorSearchResult to SDK SearchResult
    /// </summary>
    private static IEnumerable<SearchResult> ConvertToSDKSearchResults(IEnumerable<VectorSearchResult> vectorResults)
    {
        return vectorResults.Select(vr => new SearchResult
        {
            Id = vr.DocumentChunk.Id,
            DocumentId = vr.DocumentChunk.DocumentId,
            Content = vr.DocumentChunk.Content,
            Score = (float)vr.Score,
            ChunkIndex = vr.DocumentChunk.ChunkIndex,
            Metadata = vr.DocumentChunk.Metadata ?? new Dictionary<string, object>()
        });
    }

    /// <summary>
    /// Small-to-Big 검색 - 정밀 검색 후 컨텍스트 확장
    /// </summary>
    public async Task<IEnumerable<SmallToBigSearchResult>> SmallToBigSearchAsync(
        string query,
        SmallToBigSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_smallToBigRetriever == null)
        {
            LogSmallToBigNotConfigured(_logger);
            return Enumerable.Empty<SmallToBigSearchResult>();
        }

        try
        {
            var coreOptions = options?.ToCoreOptions() ?? new FluxIndex.Core.Domain.Models.SmallToBigOptions();
            var results = await _smallToBigRetriever.SearchAsync(query, coreOptions, cancellationToken);
            var guarded = await GuardAsync(results.ToList(), cancellationToken);

            return guarded.Select(g => new SmallToBigSearchResult
            {
                PrimaryChunk = ConvertEntityToCache(g.Primary),
                ContextChunks = g.Context.Select(ConvertEntityToCache).ToList(),
                RelevanceScore = g.Source.RelevanceScore,
                WindowSize = g.Source.WindowSize,
                ExpansionReason = g.Source.ExpansionReason,
                ContextQuality = g.Source.ContextQuality,
                CombinedText = SmallToBigResult.Combine(g.Primary, g.Context)
            });
        }
        catch (Exception ex)
        {
            LogSmallToBigSearchFailed(_logger, ex, query);
            throw;
        }
    }

    /// <summary>
    /// Guards every chunk a small-to-big result hands out — the primary and its context — in one pipeline call.
    /// A blocked primary drops the result; a blocked context chunk drops that chunk; sanitized chunks are copies.
    /// </summary>
    private async Task<List<(SmallToBigResult Source, DocumentChunkEntity Primary, List<DocumentChunkEntity> Context)>> GuardAsync(
        List<SmallToBigResult> results, CancellationToken cancellationToken)
    {
        if (_retriever.RetrievalGuard is not { } pipeline)
            return results.Select(r => (r, r.PrimaryChunk, r.ContextChunks)).ToList();

        var chunks = results.SelectMany(r => r.ContextChunks.Prepend(r.PrimaryChunk)).ToList();
        var verdicts = await RagSecurityGuard.JudgeAsync(
            pipeline, _logger,
            chunks.Select(c => new RetrievedItem(c.Id, c.Content, c.DocumentId, c.Score ?? 0f)).ToList(),
            cancellationToken);

        var guarded = new List<(SmallToBigResult, DocumentChunkEntity, List<DocumentChunkEntity>)>(results.Count);
        var next = 0;
        foreach (var result in results)
        {
            var primary = Apply(result.PrimaryChunk, verdicts[next++]);
            var context = new List<DocumentChunkEntity>(result.ContextChunks.Count);
            foreach (var chunk in result.ContextChunks)
            {
                if (Apply(chunk, verdicts[next++]) is { } kept)
                    context.Add(kept);
            }

            if (primary is not null)
                guarded.Add((result, primary, context));
        }

        return guarded;

        static DocumentChunkEntity? Apply(DocumentChunkEntity chunk, RetrievalVerdict verdict) =>
            verdict.Block ? null
            : verdict.Replacement is { } replacement ? chunk.WithContent(replacement)
            : chunk;
    }

    /// <summary>
    /// 쿼리 복잡도 분석
    /// </summary>
    public async Task<QueryComplexityResult?> AnalyzeQueryComplexityAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (_smallToBigRetriever == null)
        {
            LogSmallToBigNotConfigured(_logger);
            return null;
        }

        try
        {
            var analysis = await _smallToBigRetriever.AnalyzeQueryComplexityAsync(query, cancellationToken);

            return new QueryComplexityResult
            {
                OverallComplexity = analysis.OverallComplexity,
                LexicalComplexity = analysis.LexicalComplexity,
                SemanticComplexity = analysis.SemanticComplexity,
                RecommendedWindowSize = analysis.RecommendedWindowSize,
                AnalysisConfidence = analysis.AnalysisConfidence
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogQueryComplexityAnalysisFailed(_logger, ex, query);
            return null;
        }
    }

    /// <summary>
    /// Convert cached SearchResult to SDK SearchResult
    /// </summary>
    /// <summary>A semantic cache lookup that cannot fail the search: an error is logged and answered as a miss.</summary>
    private async Task<CachedSearchResult?> LookUpSemanticCacheAsync(
        ISemanticCacheService cache, string query, string scope, CancellationToken cancellationToken)
    {
        try
        {
            return await cache.GetCachedResultAsync(query, scope, _cacheSimilarityThreshold, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogSemanticCacheLookupFailed(_logger, ex);
            return null;
        }
    }

    /// <summary>
    /// Stores a search's results with the request they answered (<see cref="CanAnswer"/> reads it back). A failure is
    /// logged; the search has its results either way.
    /// </summary>
    private async Task StoreInSemanticCacheAsync(
        ISemanticCacheService cache,
        string query,
        string scope,
        IReadOnlyList<SearchResult> results,
        int maxResults,
        float minScore,
        CancellationToken cancellationToken)
    {
        var chunks = results.Select(r => new DocumentChunkModel
        {
            Id = r.Id,
            DocumentId = r.DocumentId,
            Content = r.Content,
            ChunkIndex = r.ChunkIndex,
            Metadata = new Dictionary<string, object>(r.Metadata),
            Score = r.Score
        }).ToList();

        var metadata = new SearchMetadata
        {
            TotalDocuments = chunks.Count,
            SearchAlgorithm = "vector",
            AdditionalProperties = new Dictionary<string, object>
            {
                [CachedMaxResultsKey] = maxResults,
                [CachedMinScoreKey] = minScore
            }
        };

        try
        {
            await cache.SetCachedResultAsync(query, scope, chunks, metadata, ttl: null, cancellationToken);
            LogCachedSearchResults(_logger, query, chunks.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogSemanticCacheStoreFailed(_logger, ex);
        }
    }

    /// <summary>
    /// Whether a cache entry answers a request for <paramref name="maxResults"/> results scoring at least
    /// <paramref name="minScore"/>: it was stored by this method's counterpart for a request with a minimum score no
    /// higher, and either asked for at least as many results or held fewer than it asked for (so it had them all).
    /// An entry without that record (stored by another caller) answers nothing here.
    /// </summary>
    private static bool CanAnswer(CachedSearchResult cached, int maxResults, float minScore)
    {
        var recorded = cached.Metadata?.AdditionalProperties;
        if (recorded is null
            || !TryReadNumber(recorded.GetValueOrDefault(CachedMaxResultsKey), out var storedMaxResults)
            || !TryReadNumber(recorded.GetValueOrDefault(CachedMinScoreKey), out var storedMinScore))
        {
            return false;
        }

        // Compared as float, the type it was recorded in: a JSON round trip reads 0.7f back as the double 0.7, which
        // is above (double)0.7f.
        if (minScore < (float)storedMinScore)
            return false;

        return maxResults <= storedMaxResults || cached.Results.Count < storedMaxResults;
    }

    private static bool TryReadNumber(object? value, out double number)
    {
        switch (Core.Application.Utilities.MetadataValues.ToPlain(value))
        {
            case int i: number = i; return true;
            case long l: number = l; return true;
            case float f: number = f; return true;
            case double d: number = d; return true;
            default: number = 0; return false;
        }
    }

    private static IEnumerable<SearchResult> ConvertCachedToSDKSearchResults(IReadOnlyList<DocumentChunkModel> cachedResults)
    {
        return cachedResults.Select(cr => new SearchResult
        {
            Id = cr.Id,
            DocumentId = cr.DocumentId,
            Content = cr.Content,
            Score = cr.Score,
            ChunkIndex = cr.ChunkIndex,
            Metadata = cr.Metadata ?? new Dictionary<string, object>()
        });
    }

    /// <summary>
    /// Core DocumentChunk를 SDK DocumentChunk로 변환
    /// </summary>
    private static DocumentChunkModel ConvertToSDKChunk(DocumentChunkEntity coreChunk)
    {
        var sdkChunk = DocumentChunkModel.Create(
            coreChunk.DocumentId,
            coreChunk.Content,
            coreChunk.ChunkIndex,
            1, // totalChunks - default value
            coreChunk.Embedding,
            0f, // score - default value
            coreChunk.TokenCount,
            coreChunk.Metadata);

        // 새 인스턴스를 생성하여 ID 설정
        return new DocumentChunkModel
        {
            Id = coreChunk.Id,
            DocumentId = sdkChunk.DocumentId,
            Content = sdkChunk.Content,
            ChunkIndex = sdkChunk.ChunkIndex,
            TotalChunks = sdkChunk.TotalChunks,
            Embedding = sdkChunk.Embedding,
            Score = sdkChunk.Score,
            TokenCount = sdkChunk.TokenCount,
            Metadata = sdkChunk.Metadata,
            CreatedAt = sdkChunk.CreatedAt
        };
    }

    private static DocumentChunkEntity ConvertToEntityChunk(DocumentChunkModel modelChunk)
    {
        return DocumentChunkEntity.Create(
            modelChunk.DocumentId,
            modelChunk.Content,
            modelChunk.ChunkIndex,
            modelChunk.TotalChunks
        );
    }

    /// <summary>
    /// Entity DocumentChunk를 Model CacheDocumentChunk로 변환
    /// </summary>
    private DocumentChunkModel ConvertEntityToCache(DocumentChunkEntity entityChunk)
    {
        return new DocumentChunkModel
        {
            Id = entityChunk.Id,
            DocumentId = entityChunk.DocumentId,
            Content = entityChunk.Content,
            ChunkIndex = entityChunk.ChunkIndex,
            Score = 0f,
            Metadata = entityChunk.Metadata ?? new Dictionary<string, object>()
        };
    }

    /// <summary>
    /// 실시간 품질 대시보드 조회
    /// </summary>
    public async Task<QualityDashboard?> GetQualityDashboardAsync(
        TimeSpan? timeWindow = null,
        CancellationToken cancellationToken = default)
    {
        if (_qualityMonitor == null)
        {
            LogQualityMonitoringNotEnabled(_logger);
            return null;
        }

        var window = timeWindow ?? TimeSpan.FromHours(1);
        return await _qualityMonitor.GetRealTimeMetricsAsync(window, cancellationToken);
    }

    /// <summary>
    /// 품질 경고 조회
    /// </summary>
    public async Task<IReadOnlyList<QualityAlert>?> GetQualityAlertsAsync(
        AlertSeverity? severity = null,
        TimeSpan? timeWindow = null,
        CancellationToken cancellationToken = default)
    {
        if (_qualityMonitor == null)
        {
            LogQualityMonitoringNotEnabled(_logger);
            return null;
        }

        return await _qualityMonitor.GetQualityAlertsAsync(severity, timeWindow, cancellationToken);
    }

    /// <summary>
    /// 품질 트렌드 분석
    /// </summary>
    public async Task<QualityTrends?> GetQualityTrendsAsync(
        TimeSpan? period = null,
        TimeSpan? granularity = null,
        CancellationToken cancellationToken = default)
    {
        if (_qualityMonitor == null)
        {
            LogQualityMonitoringNotEnabled(_logger);
            return null;
        }

        var analysisWindow = period ?? TimeSpan.FromHours(6);
        var dataGranularity = granularity ?? TimeSpan.FromMinutes(30);

        return await _qualityMonitor.AnalyzeQualityTrendsAsync(analysisWindow, dataGranularity, cancellationToken);
    }

    /// <summary>
    /// 품질 임계값 설정
    /// </summary>
    public async Task SetQualityThresholdsAsync(
        MonitoringThresholds thresholds,
        CancellationToken cancellationToken = default)
    {
        if (_qualityMonitor == null)
        {
            LogQualityMonitoringNotEnabled(_logger);
            return;
        }

        await _qualityMonitor.SetQualityThresholdsAsync(thresholds, cancellationToken);
        LogQualityThresholdsUpdated(_logger);
    }

    /// <summary>
    /// SDK SearchResult를 Core SearchResult로 변환
    /// </summary>
    // The quality monitor measures the scored chunks a search returned (score, document). The SDK result keeps both.
    private static VectorSearchResult ConvertToCore(SearchResult sdkResult) => new()
    {
        DocumentChunk = new DocumentChunkEntity
        {
            Id = sdkResult.Id,
            DocumentId = sdkResult.DocumentId,
            Content = sdkResult.Content,
            ChunkIndex = sdkResult.ChunkIndex,
        },
        Score = sdkResult.Score,
        Metadata = sdkResult.Metadata,
    };

    /// <summary>
    /// Asynchronous dispose. Disposes the service provider with <c>DisposeAsync</c>, so a service that implements only
    /// <see cref="IAsyncDisposable"/> (for example one registered through <c>ConfigureServices</c>) is released too.
    /// The synchronous <see cref="Dispose()"/> cannot release such a service: the container throws on it, and the
    /// registrations after it are not disposed. Prefer <c>await using</c>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        try
        {
            if (_qualityMonitor != null)
            {
                try
                {
                    await _qualityMonitor.StopMonitoringAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogFailedToStopQualityMonitoring(_logger, ex);
                }
            }

            ReleaseStorage();

            if (ServiceProvider is IAsyncDisposable asyncProvider)
                await asyncProvider.DisposeAsync().ConfigureAwait(false);
            else if (ServiceProvider is IDisposable disposableProvider)
                disposableProvider.Dispose();

            LogDisposedSuccessfully(_logger);
        }
        catch (Exception ex)
        {
            LogDisposeError(_logger, ex);
        }

        _disposed = true;
        GC.SuppressFinalize(this);
    }

    private void ReleaseStorage()
    {
        // 2. Dispose VectorStore (DbContext) to close DB connections

        if (ServiceProvider.GetService(typeof(IVectorStore)) is IDisposable vectorStore)

        {

            vectorStore.Dispose();

        }



        // 3. Dispose SQLite DbContext explicitly (via reflection to avoid storage dependency)

        var dbContextType = Type.GetType("FluxIndex.Storage.SQLite.SQLiteDbContext, FluxIndex.Storage.SQLite");

        if (dbContextType != null)

        {

            var dbContextObj = ServiceProvider.GetService(dbContextType);

            if (dbContextObj != null)

            {

                // Close connection explicitly before disposing

                // DbContext.Database.CloseConnection() via reflection

                var databaseProp = dbContextObj.GetType().GetProperty("Database");

                var database = databaseProp?.GetValue(dbContextObj);

                if (database != null)

                {

                    var closeMethod = database.GetType().GetMethod("CloseConnection", BindingFlags.Public | BindingFlags.Instance);

                    closeMethod?.Invoke(database, null);

                }



                (dbContextObj as IDisposable)?.Dispose();

            }

        }
    }

    /// <summary>
    /// Dispose pattern implementation for proper resource cleanup
    /// ✅ Issue #3 fix: Ensures SQLite connections are properly closed
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            try
            {
                // 1. Stop quality monitoring if enabled
                if (_qualityMonitor != null)
                {
                    try
                    {
                        _qualityMonitor.StopMonitoringAsync().GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        LogFailedToStopQualityMonitoring(_logger, ex);
                    }
                }

                // 2-3. Close the vector store and the SQLite DbContext
                ReleaseStorage();

                // 4. Dispose ServiceProvider
                if (ServiceProvider is IDisposable disposableProvider)
                {
                    disposableProvider.Dispose();
                }

                LogDisposedSuccessfully(_logger);
            }
            catch (Exception ex)
            {
                LogDisposeError(_logger, ex);
            }
        }

        _disposed = true;
    }

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Information, Message = "FluxIndexContext initialized with semantic caching enabled")]
    private static partial void LogSemanticCachingEnabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "FluxIndexContext initialized with quality monitoring enabled")]
    private static partial void LogQualityMonitoringEnabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "FluxIndexClient initialized with hybrid search enabled")]
    private static partial void LogHybridSearchEnabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "FluxIndexClient initialized with Small-to-Big retrieval enabled")]
    private static partial void LogSmallToBigEnabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "FluxIndexClient initialized with adaptive search (DAT) enabled")]
    private static partial void LogAdaptiveSearchEnabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cache hit for query: '{Query}' (similarity: {Similarity:F3})")]
    private static partial void LogCacheHit(ILogger logger, string query, float similarity);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cache miss for query: '{Query}' - proceeding with retrieval")]
    private static partial void LogCacheMiss(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cached search results for query: '{Query}' ({Count} results)")]
    private static partial void LogCachedSearchResults(ILogger logger, string query, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Semantic cache lookup failed; searching without it")]
    private static partial void LogSemanticCacheLookupFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing search results in the semantic cache failed")]
    private static partial void LogSemanticCacheStoreFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Search completed: query='{Query}', results={Count}, duration={Duration}ms")]
    private static partial void LogSearchCompleted(ILogger logger, string query, int count, double duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Search failed: query='{Query}', duration={Duration}ms")]
    private static partial void LogSearchFailed(ILogger logger, Exception exception, string query, double duration);

    [LoggerMessage(Level = LogLevel.Information, Message = "Hybrid search completed: query='{Query}', results={Count}, duration={Duration}ms")]
    private static partial void LogHybridSearchCompleted(ILogger logger, string query, int count, double duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Hybrid search failed: query='{Query}'")]
    private static partial void LogHybridSearchFailed(ILogger logger, Exception exception, string query);

    [LoggerMessage(Level = LogLevel.Information, Message = "Adaptive search completed: query='{Query}', strategy={Strategy}, results={Count}, duration={Duration}ms")]
    private static partial void LogAdaptiveSearchCompleted(ILogger logger, string query, string strategy, int count, double duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Adaptive search failed: query='{Query}'")]
    private static partial void LogAdaptiveSearchFailed(ILogger logger, Exception exception, string query);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Feedback ignored: AdaptiveSearchService is not configured")]
    private static partial void LogFeedbackIgnored(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Search feedback recorded for query: '{Query}'")]
    private static partial void LogSearchFeedbackRecorded(ILogger logger, string query);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to get cache statistics")]
    private static partial void LogFailedToGetCacheStatistics(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache service is not available for warmup")]
    private static partial void LogCacheNotAvailableForWarmup(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cache warmup failed")]
    private static partial void LogCacheWarmupFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache service is not available for optimization")]
    private static partial void LogCacheNotAvailableForOptimization(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cache optimization completed successfully")]
    private static partial void LogCacheOptimizationCompleted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cache optimization failed")]
    private static partial void LogCacheOptimizationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Small-to-Big retriever is not configured")]
    private static partial void LogSmallToBigNotConfigured(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Small-to-Big search failed for query: {Query}")]
    private static partial void LogSmallToBigSearchFailed(ILogger logger, Exception exception, string query);

    [LoggerMessage(Level = LogLevel.Error, Message = "Query complexity analysis failed for: {Query}")]
    private static partial void LogQueryComplexityAnalysisFailed(ILogger logger, Exception exception, string query);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Quality monitoring is not enabled")]
    private static partial void LogQualityMonitoringNotEnabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Quality thresholds updated successfully")]
    private static partial void LogQualityThresholdsUpdated(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to stop quality monitoring")]
    private static partial void LogFailedToStopQualityMonitoring(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "FluxIndexContext disposed successfully")]
    private static partial void LogDisposedSuccessfully(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error disposing FluxIndexContext")]
    private static partial void LogDisposeError(ILogger logger, Exception exception);

    #endregion
}

/// <summary>
/// FluxIndex 컨텍스트 인터페이스
/// </summary>
public interface IFluxIndexContext : IDisposable, IAsyncDisposable
{
    Retriever Retriever { get; }
    Indexer Indexer { get; }
    IServiceProvider ServiceProvider { get; }

    // Convenience methods
    /// <summary>
    /// 벡터 검색. <paramref name="maxResults"/>/<paramref name="minScore"/> 를 생략하면 <see cref="RetrieverOptions"/> 의 기본값
    /// (빌더 <c>WithSearchOptions</c>) — 0.38.0 전에는 이 인터페이스(0.5)와 구현(0.2)의 기본 임계값이 서로 달랐다.
    /// </summary>
    Task<IEnumerable<SearchResult>> SearchAsync(string query, int? maxResults = null, float? minScore = null, Dictionary<string, object>? filter = null, CancellationToken cancellationToken = default);
    Task<IEnumerable<SearchResult>> HybridSearchAsync(string keyword, string query, int? maxResults = null, float vectorWeight = 0.7f, Dictionary<string, object>? filter = null, CancellationToken cancellationToken = default);
    Task<HybridSearchResponse> HybridSearchV2Async(string query, FluxIndex.Core.Domain.Models.HybridSearchOptions? options = null, CancellationToken cancellationToken = default);
    Task<Document?> GetDocumentAsync(string documentId, CancellationToken cancellationToken = default);
    Task<string> IndexAsync(Document document, CancellationToken cancellationToken = default);
    Task<string> IndexChunksAsync(IEnumerable<DocumentChunkModel> chunks, string? documentId = null, Dictionary<string, object>? metadata = null, CancellationToken cancellationToken = default);
    Task<bool> DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default);
    Task UpdateDocumentAsync(string documentId, Document updatedDocument, CancellationToken cancellationToken = default);
    Task<ClientStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);
    Task<int> GetDocumentCountAsync(CancellationToken cancellationToken = default);
    Task<int> GetChunkCountAsync(CancellationToken cancellationToken = default);

    // Quantized Search APIs
    /// <summary>양자화 지원 여부</summary>
    bool SupportsQuantization { get; }
    /// <summary>양자화기 인스턴스</summary>
    IVectorQuantizer? Quantizer { get; }
    /// <summary>양자화 벡터를 사용한 빠른 근사 검색</summary>
    Task<IEnumerable<SearchResult>> SearchQuantizedAsync(string query, int? maxResults = null, float minScore = 0.0f, CancellationToken cancellationToken = default);
    /// <summary>양자화 후보 선택 + 원본 벡터 리랭킹 검색</summary>
    Task<IEnumerable<SearchResult>> SearchWithRerankAsync(string query, int? maxResults = null, int candidateMultiplier = 3, float minScore = 0.0f, CancellationToken cancellationToken = default);
    /// <summary>양자화 저장소 통계 조회</summary>
    Task<QuantizedStorageStats?> GetQuantizedStatsAsync(CancellationToken cancellationToken = default);

    // Adaptive Search APIs (DAT) — throw InvalidOperationException when no IAdaptiveSearchService is registered
    /// <summary>Whether an <see cref="IAdaptiveSearchService"/> is registered.</summary>
    bool SupportsAdaptiveSearch { get; }
    /// <summary>Adaptive search: picks a strategy and fusion weights from the query.</summary>
    Task<AdaptiveSearchResult> AdaptiveSearchAsync(string query, AdaptiveSearchOptions? options = null, CancellationToken cancellationToken = default);
    /// <summary>Adaptive search with a forced strategy.</summary>
    Task<AdaptiveSearchResult> AdaptiveSearchWithStrategyAsync(string query, FluxIndex.Core.Application.Interfaces.SearchStrategy strategy, AdaptiveSearchOptions? options = null, CancellationToken cancellationToken = default);
    /// <summary>Per-strategy performance report, or null without adaptive search.</summary>
    Task<StrategyPerformanceReport?> GetStrategyPerformanceReportAsync(CancellationToken cancellationToken = default);
    /// <summary>Feedback on an adaptive search result, for its learning.</summary>
    Task ProvideSearchFeedbackAsync(string query, AdaptiveSearchResult result, UserFeedback feedback, CancellationToken cancellationToken = default);

    // Small-to-Big APIs — empty / null when no ISmallToBigRetriever is registered
    /// <summary>Small-to-big search: a precise match expanded with its surrounding context.</summary>
    Task<IEnumerable<SmallToBigSearchResult>> SmallToBigSearchAsync(string query, SmallToBigSearchOptions? options = null, CancellationToken cancellationToken = default);
    /// <summary>Query complexity analysis.</summary>
    Task<QueryComplexityResult?> AnalyzeQueryComplexityAsync(string query, CancellationToken cancellationToken = default);

    // Semantic Cache APIs — null / false / no-op when no ISemanticCacheService is registered
    /// <summary>Semantic cache statistics.</summary>
    Task<SemanticCacheStatistics?> GetCacheStatisticsAsync(CancellationToken cancellationToken = default);
    /// <summary>Pre-loads the semantic cache by searching each query once (see <see cref="FluxIndexContext.WarmupCacheAsync"/>).</summary>
    Task<bool> WarmupCacheAsync(IEnumerable<string> commonQueries, int? maxResults = null, CancellationToken cancellationToken = default);
    /// <summary>Runs semantic cache maintenance.</summary>
    Task OptimizeCacheAsync(CancellationToken cancellationToken = default);

    // Quality Monitoring APIs
    Task<QualityDashboard?> GetQualityDashboardAsync(TimeSpan? timeWindow = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QualityAlert>?> GetQualityAlertsAsync(AlertSeverity? severity = null, TimeSpan? timeWindow = null, CancellationToken cancellationToken = default);
    Task<QualityTrends?> GetQualityTrendsAsync(TimeSpan? period = null, TimeSpan? granularity = null, CancellationToken cancellationToken = default);
    Task SetQualityThresholdsAsync(MonitoringThresholds thresholds, CancellationToken cancellationToken = default);
}

/// <summary>
/// 클라이언트 통계
/// </summary>
public class ClientStatistics
{
    public int TotalDocuments { get; set; }
    public int TotalChunks { get; set; }
    public double AverageChunksPerDocument { get; set; }
    public bool CacheEnabled { get; set; }
    public string VectorStoreProvider { get; set; } = string.Empty;
    public string? ResolvedStoreName { get; set; }
    public int? DetectedDimension { get; set; }
    public int DefaultChunkSize { get; set; }
    public int DefaultChunkOverlap { get; set; }
    public string EmbeddingModel { get; set; } = string.Empty;

    // 시맨틱 캐시 관련 속성
    public bool SemanticCacheEnabled { get; set; }
    public float CacheHitRate { get; set; }
    public double CacheResponseTime { get; set; }
    public long CachedItemsCount { get; set; }
    public double CacheMemoryUsageMB { get; set; }
}