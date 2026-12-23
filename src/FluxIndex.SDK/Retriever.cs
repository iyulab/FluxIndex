using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Models;
using FluxIndex.Core.Application.Services.Base;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using DocumentChunkEntity = FluxIndex.Core.Domain.Entities.DocumentChunk;
using DocumentChunkModel = FluxIndex.Core.Domain.Models.CacheDocumentChunk;
using RankedResultCore = FluxIndex.Core.Domain.Models.RankedResult;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using FluxIndex.SDK.Services;
using FluxIndex.Core.Application.Services;

namespace FluxIndex.SDK;

/// <summary>
/// Retriever - 벡터 검색 및 문서 조회 담당 (Phase 3: DX 개선으로 이벤트 및 진행률 모니터링 지원)
/// </summary>
public partial class Retriever
{
    private readonly IVectorStore _vectorStore;
    private readonly IDocumentRepository _documentRepository;
    private readonly IEmbeddingService _embeddingService;

    /// <summary>
    /// Whether this retriever runs without an embedding service (<see cref="NoEmbeddingService"/>): keyword search
    /// works, hybrid search runs its keyword leg alone, and vector or similarity search throws.
    /// </summary>
    public bool IsKeywordOnly => NoEmbeddingService.IsKeywordOnly(_embeddingService);

    /// <summary>
    /// The vector store, bound to the embedding identity as it stands now - on each use rather than at construction, so
    /// a host whose model is chosen at run time can build the retriever before a model is set, and a model that changes
    /// under a store already bound to another fails here (<c>EmbeddingModelMismatchException</c>) instead of searching
    /// vectors of another model.
    /// </summary>
    private IVectorStore VectorStore
    {
        get
        {
            if (!IsKeywordOnly)
                _vectorStore.BindIdentity(_embeddingService.GetIdentity());
            return _vectorStore;
        }
    }

    private readonly ICacheService? _cacheService;
    private readonly IRankFusionService? _rankFusionService;
    private readonly IVectorQuantizer? _vectorQuantizer;
    private readonly ILogger<Retriever> _logger;
    private readonly RetrieverOptions _options;

    /// <summary>The defaults this retriever applies to an omitted <c>maxResults</c>/<c>minScore</c>.</summary>
    internal RetrieverOptions Options => _options;

    // GraphRAG & Hybrid Search auto-detection support
    private readonly IHybridSearchService? _hybridSearchService;
    private readonly IGraphRAGService? _graphRAGService;

    // The keyword leg's single backend. Both KeywordSearchAsync (v1) and the hybrid path read this
    // one index — two implementations of "the keyword index" is how they drift apart.
    private readonly IKeywordSearchService? _keywordSearchService;

    // Phase 7.3: In-memory embedding cache for same-query optimization
    private readonly Dictionary<string, float[]> _embeddingCache = new();
    private readonly object _embeddingCacheLock = new();

    // Quantization support
    private readonly IQuantizedVectorStore? _quantizedVectorStore;

    // Opt-in RAG poisoning/indirect-injection guard (IRetrievalGuard). Null by default — nothing
    // changes for consumers who don't supply one. Applied to what every public search path returns
    // (GuardAsync): a registered pipeline is a promise about every result this retriever hands out.
    private readonly IRetrievalGuard? _retrievalGuard;

    // Opt-in per search (SearchOptions.UseReranker); null when no reranker is registered.
    private readonly IReranker? _reranker;

    // Phase 3: 이벤트 기반 모니터링
    /// <summary>
    /// 검색 시작 시 발생하는 이벤트
    /// </summary>
    public event EventHandler<SearchStartedEventArgs>? SearchStarted;

    /// <summary>
    /// 검색 완료 시 발생하는 이벤트
    /// </summary>
    public event EventHandler<SearchCompletedEventArgs>? SearchCompleted;

    /// <summary>
    /// 검색 실패 시 발생하는 이벤트
    /// </summary>
    public event EventHandler<SearchFailedEventArgs>? SearchFailed;

    public Retriever(
        IVectorStore vectorStore,
        IDocumentRepository documentRepository,
        IEmbeddingService embeddingService,
        RetrieverOptions options,
        ICacheService? cacheService = null,
        IRankFusionService? rankFusionService = null,
        IVectorQuantizer? vectorQuantizer = null,
        ILogger<Retriever>? logger = null,
        IHybridSearchService? hybridSearchService = null,
        IGraphRAGService? graphRAGService = null,
        IKeywordSearchService? keywordSearchService = null,
        IRetrievalGuard? retrievalGuard = null,
        IReranker? reranker = null)
    {
        _reranker = reranker;
        _vectorStore = vectorStore;
        _documentRepository = documentRepository;
        _embeddingService = embeddingService;
        _options = options;
        _cacheService = cacheService;
        _rankFusionService = rankFusionService; // ?? new RankFusionService();
        _vectorQuantizer = vectorQuantizer;
        _logger = logger ?? NullLogger<Retriever>.Instance;
        _hybridSearchService = hybridSearchService;
        _graphRAGService = graphRAGService;
        _keywordSearchService = keywordSearchService;
        _retrievalGuard = retrievalGuard;

        // Check if vector store supports quantization
        _quantizedVectorStore = vectorStore as IQuantizedVectorStore;
    }

    /// <summary>
    /// The pipeline this retriever guards with — read by <see cref="FluxIndexContext"/> so the paths it serves
    /// without the retriever are guarded by the same registration, not a second one that could disagree.
    /// </summary>
    internal IRetrievalGuard? RetrievalGuard => _retrievalGuard;

    /// <summary>
    /// 양자화 지원 여부 확인
    /// </summary>
    public bool SupportsQuantization => _quantizedVectorStore?.SupportsQuantization ?? false;

    /// <summary>
    /// 양자화기 인스턴스 (읽기 전용)
    /// </summary>
    public IVectorQuantizer? Quantizer => _vectorQuantizer ?? _quantizedVectorStore?.Quantizer;

    /// <summary>
    /// 하이브리드 검색 지원 여부 확인 (IHybridSearchService 등록 시 true)
    /// </summary>
    public bool SupportsHybridSearch => _hybridSearchService != null;

    /// <summary>
    /// GraphRAG 검색 지원 여부 확인 (IGraphRAGService 등록 시 true)
    /// </summary>
    public bool SupportsGraphRAG => _graphRAGService != null;

    /// <summary>
    /// 벡터 유사도 검색
    /// </summary>
    /// <param name="query">검색 질의</param>
    /// <param name="maxResults">최대 결과 수. 생략(null)하면 <see cref="RetrieverOptions.DefaultMaxResults"/>(빌더 <c>WithSearchOptions</c>).</param>
    /// <param name="minScore">최소 유사도. 생략(null)하면 <see cref="RetrieverOptions.DefaultMinScore"/>(기본 0.2).</param>
    /// <param name="filter">청크 메타데이터 필터</param>
    /// <param name="cancellationToken">취소 토큰</param>
    public async Task<IEnumerable<VectorSearchResult>> SearchAsync(
        string query,
        int? maxResults = null,
        float? minScore = null,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        return await SearchAsync(query, null, maxResults, minScore, filter, cancellationToken);
    }

    /// <summary>
    /// 벡터 유사도 검색 (Phase 3: 진행률 모니터링 지원). 생략한 <paramref name="maxResults"/>/<paramref name="minScore"/> 는
    /// <see cref="RetrieverOptions"/> 의 기본값을 쓴다 — 0.38.0 전에는 <c>WithSearchOptions</c> 가 채운 그 값을 아무도 읽지 않았다.
    /// </summary>
    public async Task<IEnumerable<VectorSearchResult>> SearchAsync(
        string query,
        IProgress<SearchProgress>? progress,
        int? maxResults = null,
        float? minScore = null,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        return await GuardAsync(
            await SearchResolvedAsync(
                query, progress,
                maxResults ?? _options.DefaultMaxResults,
                minScore ?? _options.DefaultMinScore,
                filter, cancellationToken),
            cancellationToken);
    }

    private async Task<IEnumerable<VectorSearchResult>> SearchResolvedAsync(
        string query,
        IProgress<SearchProgress>? progress,
        int maxResults,
        float minScore,
        Dictionary<string, object>? filter,
        CancellationToken cancellationToken)
    {
        var queryId = Guid.NewGuid().ToString();
        var startTime = DateTime.UtcNow;

        try
        {
            // Phase 3: 이벤트 발생 - 검색 시작
            SearchStarted?.Invoke(this, new SearchStartedEventArgs
            {
                QueryId = queryId,
                Query = query,
                SearchType = "Vector",
                TopK = maxResults,
                StartedAt = startTime
            });

            LogSearching(_logger, query);

            // Phase 3: 진행률 보고 - 시작 (0%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = query,
                CurrentStep = 0,
                TotalSteps = 5,
                ProgressPercentage = 0,
                Status = "Starting",
                Message = "Checking cache"
            });

            // Check cache first. The key is computed once, with the generation current *now*: re-deriving it at store
            // time could file results read before an indexer write under the generation that write created.
            string? cacheKey = null;
            if (_cacheService != null)
            {
                var generation = await SearchCacheKeys.CurrentGenerationAsync(_cacheService, cancellationToken);
                cacheKey = SearchCacheKeys.Search(generation, query, maxResults, minScore, filter);
                var cachedResults = await _cacheService.GetAsync<List<VectorSearchResult>>(cacheKey, cancellationToken);
                if (cachedResults != null)
                {
                    LogCacheHit(_logger, query);

                    // Phase 3: 진행률 보고 - 캐시 히트 (100%)
                    progress?.Report(new SearchProgress
                    {
                        QueryId = queryId,
                        Query = query,
                        CurrentStep = 5,
                        TotalSteps = 5,
                        ProgressPercentage = 100,
                        Status = "Completed",
                        Message = "Retrieved from cache",
                        ResultsFound = cachedResults.Count
                    });

                    // Phase 3: 이벤트 발생 - 검색 완료 (캐시)
                    SearchCompleted?.Invoke(this, new SearchCompletedEventArgs
                    {
                        QueryId = queryId,
                        Query = query,
                        SearchType = "Vector",
                        ResultsFound = cachedResults.Count,
                        RequestedTopK = maxResults,
                        ProcessingTime = DateTime.UtcNow - startTime
                    });

                    return cachedResults;
                }
            }

            // Phase 3: 진행률 보고 - 임베딩 생성 (25%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = query,
                CurrentStep = 1,
                TotalSteps = 5,
                ProgressPercentage = 25,
                Status = "Processing",
                Message = "Generating query embedding"
            });

            // Phase 7.3: Check embedding cache first
            float[] queryEmbedding;
            lock (_embeddingCacheLock)
            {
                if (_embeddingCache.TryGetValue(query, out var cachedEmbedding))
                {
                    queryEmbedding = cachedEmbedding;
                    LogEmbeddingCacheHit(_logger, query);
                }
                else
                {
                    queryEmbedding = null!;
                }
            }

            // Generate embedding for query if not cached
            if (queryEmbedding == null)
            {
                queryEmbedding = await _embeddingService.GenerateQueryEmbeddingAsync(query, cancellationToken);

                // Phase 7.3: Cache the embedding
                lock (_embeddingCacheLock)
                {
                    if (!_embeddingCache.ContainsKey(query))
                    {
                        _embeddingCache[query] = queryEmbedding;
                        LogCachedEmbedding(_logger, query);

                        // Limit cache size to prevent memory issues (keep last 1000 queries)
                        if (_embeddingCache.Count > 1000)
                        {
                            var oldestKey = _embeddingCache.Keys.First();
                            _embeddingCache.Remove(oldestKey);
                        }
                    }
                }
            }

            // Phase 3: 진행률 보고 - 벡터 검색 (50%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = query,
                CurrentStep = 2,
                TotalSteps = 5,
                ProgressPercentage = 50,
                Status = "Searching",
                Message = "Searching vector store"
            });

            // Search in vector store (pass filter for database-level filtering)
            var searchResults = await VectorStore.SearchAsync(
                queryEmbedding,
                maxResults,
                minScore,
                filter,
                cancellationToken);

            // Convert DocumentChunks to VectorSearchResults.
            // Storage providers populate chunk.Score with actual cosine similarity
            // (or distance-derived similarity); SearchResultProcessor.FilterAndSort
            // stamps it onto the chunk before discarding the wrapper. We read it back
            // here. If a custom IVectorStore returns chunks without a score, fall back
            // to 0.0f rather than misleading 1.0f.
            var rankedChunks = searchResults.ToList();
            var results = rankedChunks.Select((chunk, index) => new VectorSearchResult
            {
                DocumentChunk = chunk,
                Score = chunk.Score ?? 0.0f,
                Rank = index,
                Distance = chunk.Score is float s ? Math.Max(0f, 1f - s) : 0f,
                Metadata = chunk.Metadata ?? new()
            }).ToList();

            // Phase 3: 진행률 보고 - 필터링 (75%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = query,
                CurrentStep = 3,
                TotalSteps = 5,
                ProgressPercentage = 75,
                Status = "Filtering",
                Message = "Applying metadata filters",
                ResultsFound = results.Count
            });

            // Apply metadata filter if provided
            if (filter != null && filter.Count != 0)
            {
                results = ApplyFilter(results, filter);
            }

            // Cache results
            if (_cacheService != null && cacheKey != null && results.Count != 0)
            {
                await _cacheService.SetAsync(cacheKey, results, _options.CacheDuration, cancellationToken);
            }

            // Phase 3: 진행률 보고 - 완료 (100%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = query,
                CurrentStep = 5,
                TotalSteps = 5,
                ProgressPercentage = 100,
                Status = "Completed",
                Message = $"Found {results.Count} results",
                ResultsFound = results.Count
            });

            LogFoundResults(_logger, results.Count, query);

            // Phase 3: 이벤트 발생 - 검색 완료
            SearchCompleted?.Invoke(this, new SearchCompletedEventArgs
            {
                QueryId = queryId,
                Query = query,
                SearchType = "Vector",
                ResultsFound = results.Count,
                RequestedTopK = maxResults,
                ProcessingTime = DateTime.UtcNow - startTime
            });

            return results;
        }
        catch (Exception ex)
        {
            // Phase 3: 이벤트 발생 - 검색 실패
            SearchFailed?.Invoke(this, new SearchFailedEventArgs
            {
                QueryId = queryId,
                Query = query,
                ErrorMessage = ex.Message,
                Exception = ex
            });
            throw;
        }
    }

    private async Task<List<SearchResult>> RerankAsync(
        string query,
        List<SearchResult> results,
        SearchOptions options,
        CancellationToken cancellationToken)
    {
        if (results.Count == 0)
            return results;

        var topK = options.TopK;
        var byId = new Dictionary<string, SearchResult>(StringComparer.Ordinal);
        var candidates = new List<RetrievalCandidate>(results.Count);
        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            byId[result.Id] = result;
            candidates.Add(new RetrievalCandidate
            {
                Id = result.Id,
                DocumentId = result.DocumentId,
                ChunkId = result.Id,
                Content = result.Content,
                InitialScore = result.Score,
                InitialRank = i + 1,
                Metadata = result.Metadata,
            });
        }

        var reranked = await _reranker!.RerankAsync(
            query, candidates, new RerankOptions { TopN = topK, MaxContentLength = options.RerankMaxContentLength }, cancellationToken);

        var ordered = new List<SearchResult>(topK);
        foreach (var item in reranked.OrderBy(r => r.NewRank).ThenByDescending(r => r.RerankScore))
        {
            if (ordered.Count == topK || !byId.Remove(item.Id, out var result))
                continue;

            result.RetrievalScore = result.Score;
            result.Score = item.RerankScore;
            ordered.Add(result);
        }

        return ordered;
    }

    /// <summary>
    /// SearchOptions 기반 검색 (자동 기능 감지 지원).
    /// UseHybridSearch가 null이면 등록된 서비스에 따라 자동 활성화됩니다.
    /// GraphRAG는 이 메서드가 수행하지 않는다 — <see cref="SearchOptions.UseGraphRAG"/> 가 <c>true</c> 이면
    /// 조용히 무시하는 대신 예외를 던진다(서비스 미등록: <see cref="InvalidOperationException"/>,
    /// 등록됨: <see cref="NotSupportedException"/> — 그래프 질의는 <c>IGraphRAGService.QueryAsync</c> 로 직접 호출).
    /// </summary>
    /// <param name="query">검색 쿼리</param>
    /// <param name="options">검색 옵션 (null이면 기본값 사용)</param>
    /// <param name="cancellationToken">취소 토큰</param>
    /// <returns>검색 응답</returns>
    public async Task<SearchResponse> SearchAsync(
        string query,
        SearchOptions? options,
        CancellationToken cancellationToken = default)
    {
        options ??= new SearchOptions();
        var startTime = DateTime.UtcNow;

        // Auto-detect Hybrid Search based on registered services
        var useHybridSearch = options.UseHybridSearch ?? (_hybridSearchService != null);

        // Validate explicitly enabled features
        if (options.UseHybridSearch == true && _hybridSearchService == null)
        {
            throw new InvalidOperationException(
                "UseHybridSearch is enabled but IHybridSearchService is not registered. " +
                "Register one (the builder registers HybridSearchService by default, and AddQdrantWithHybridSearch does over a Qdrant store) or leave UseHybridSearch unset.");
        }

        if (options.UseReranker && _reranker == null)
        {
            throw new InvalidOperationException(
                "UseReranker is set but no IReranker is registered. Register one (AddLMSupplyReranker, " +
                "AddOpenAICompatibleReranker, or your own IReranker) or leave UseReranker unset.");
        }

        // The reranker orders candidates, so retrieval fetches more than the caller will get back.
        var fetchCount = options.UseReranker
            ? Math.Max(options.TopK, options.RerankCandidateCount ?? options.TopK * 3)
            : options.TopK;

        // GraphRAG needs an index built from the chunks being queried, which a free-text search does not
        // have, so this method never runs it — and an explicit request must not be dropped silently.
        if (options.UseGraphRAG == true)
        {
            if (_graphRAGService == null)
            {
                throw new InvalidOperationException(
                    "UseGraphRAG is enabled but IGraphRAGService is not registered. " +
                    "Register it with ConfigureServices(s => s.AddFullGraphRAG()), or register your own IGraphRAGService.");
            }

            throw new NotSupportedException(
                "UseGraphRAG is not supported by Retriever.SearchAsync: graph retrieval needs an index built " +
                "from a known set of chunks. Build or load one with IGraphRAGService.BuildIndexAsync/LoadIndexAsync " +
                "and query it with IGraphRAGService.QueryAsync.");
        }

        // A filter outside the contract fails here, before any work, on every path alike.
        Core.Application.Services.Base.VectorStoreBase.ValidateFilters(options.MetadataFilters);
        var filter = options.MetadataFilters?.Count > 0
            ? new Dictionary<string, object>(options.MetadataFilters)
            : null;

        List<SearchResult> results;
        IReadOnlyList<HybridLegReport> legs = [];

        // Hybrid search when enabled
        if (useHybridSearch && _hybridSearchService != null)
        {
            LogHybridSearchActivated(_logger, query);
            (results, legs) = await HybridSearchResolvedAsync(query, options, fetchCount, cancellationToken);
        }
        // Default: Vector-only search
        else
        {
            // The unguarded core: this method guards its own result once, below.
            var vectorResults = await SearchResolvedAsync(
                query,
                progress: null,
                fetchCount,
                options.MinSimilarity,
                filter,
                cancellationToken);

            results = vectorResults.Select(r =>
            {
                var metadata = r.Metadata ?? new Dictionary<string, object>();
                EnsureStandardMetadata(metadata, r.DocumentChunk.ChunkIndex, r.DocumentChunk.TotalChunks, r.DocumentChunk.TokenCount);
                return new SearchResult
                {
                    Id = r.DocumentChunk.Id,
                    DocumentId = r.DocumentChunk.DocumentId,
                    Content = r.DocumentChunk.Content,
                    Score = (float)r.Score,
                    VectorScore = (float)r.Score,
                    ChunkIndex = r.DocumentChunk.ChunkIndex,
                    Metadata = metadata
                };
            }).ToList();
        }

        if (_retrievalGuard != null)
        {
            results = await RagSecurityGuard.ApplyAsync(_retrievalGuard, _logger, results, cancellationToken);
        }

        // After the security pass: a document it removed must not reach the reranker's model either.
        if (options.UseReranker && _reranker != null)
        {
            results = await RerankAsync(query, results, options, cancellationToken);
        }

        return new SearchResponse
        {
            Query = query,
            Results = results,
            TotalResults = results.Count,
            SearchTime = DateTime.UtcNow - startTime,
            Legs = legs,
            Metadata = new Dictionary<string, object>
            {
                ["reranked"] = options.UseReranker,
                ["useHybridSearch"] = useHybridSearch,
                ["hybridSearchAvailable"] = SupportsHybridSearch,
                ["graphRAGAvailable"] = SupportsGraphRAG
            }
        };
    }

    /// <summary>
    /// The unguarded hybrid core of <see cref="SearchAsync(string, SearchOptions?, CancellationToken)"/>: the fused results
    /// before the retrieval guard and the reranker, read from and stored in the search cache like the vector path's
    /// (<see cref="RetrieverOptions.CacheDuration"/>, invalidated by every indexer write). The key carries the filter's scope
    /// (<see cref="Core.Application.Interfaces.FilterScope"/>), so a scoped search is cached per scope. An answer
    /// with a failed leg is not stored: the outage would outlive itself by the cache duration.
    /// </summary>
    private async Task<(List<SearchResult> Results, IReadOnlyList<HybridLegReport> Legs)> HybridSearchResolvedAsync(
        string query,
        SearchOptions options,
        int fetchCount,
        CancellationToken cancellationToken)
    {
        // Computed once, with the generation current now — as in SearchResolvedAsync.
        string? cacheKey = null;
        if (_cacheService != null)
        {
            var generation = await SearchCacheKeys.CurrentGenerationAsync(_cacheService, cancellationToken);
            cacheKey = SearchCacheKeys.HybridSearch(generation, query, fetchCount, options);
            var cached = await _cacheService.GetAsync<CachedHybridSearch>(cacheKey, cancellationToken);
            if (cached != null)
            {
                LogCacheHit(_logger, query);
                return (cached.Results, cached.Legs);
            }
        }

        var hybridOptions = HybridSearchOptionsMapper.FromSearchOptions(options);
        hybridOptions.MaxResults = fetchCount;
        // The hybrid service reads the same store: bind it to the current identity first.
        _ = VectorStore;
        var hybrid = await _hybridSearchService!.SearchAsync(query, hybridOptions, cancellationToken);

        // A failed leg has been logged and is reported; only a silent one needs the hint.
        if (!hybrid.IsDegraded)
            WarnIfSparseLegContributedNothing(hybrid.Results, query);

        var results = hybrid.Results.Select(r =>
        {
            var metadata = r.Chunk.Metadata ?? new();
            EnsureStandardMetadata(metadata, r.Chunk.ChunkIndex, r.Chunk.TotalChunks, r.Chunk.TokenCount);
            return new SearchResult
            {
                Id = r.Chunk.Id,
                DocumentId = r.Chunk.DocumentId,
                Content = r.Chunk.Content,
                Score = (float)r.FusedScore,
                VectorScore = (float)r.VectorScore,
                KeywordScore = (float)r.SparseScore,
                ChunkIndex = r.Chunk.ChunkIndex,
                Metadata = metadata
            };
        }).ToList();

        if (_cacheService != null && cacheKey != null && results.Count != 0 && !hybrid.IsDegraded)
        {
            await _cacheService.SetAsync(
                cacheKey, new CachedHybridSearch { Results = results, Legs = [.. hybrid.Legs] }, _options.CacheDuration, cancellationToken);
        }

        return (results, hybrid.Legs);
    }

    /// <summary>A hybrid search as it is cached. A distributed cache serializes it.</summary>
    internal sealed class CachedHybridSearch
    {
        public List<SearchResult> Results { get; set; } = [];

        public List<HybridLegReport> Legs { get; set; } = [];
    }

    /// <summary>
    /// Applies the opt-in <see cref="IRetrievalGuard"/> to what a public search path returns
    /// (<see cref="RagSecurityGuard"/>). Every public path that hands out chunk content ends here; the
    /// unguarded <c>*ResolvedAsync</c> cores are what other paths compose, so nothing is validated twice.
    /// </summary>
    private async Task<IEnumerable<VectorSearchResult>> GuardAsync(
        IEnumerable<VectorSearchResult> results,
        CancellationToken cancellationToken)
    {
        return _retrievalGuard is null
            ? results
            : await RagSecurityGuard.ApplyAsync(_retrievalGuard, _logger, results, cancellationToken);
    }

    /// <summary>
    /// 하이브리드 검색 (키워드 + 벡터) with RRF fusion
    /// </summary>
    /// <remarks>
    /// 키워드 레그는 등록된 <c>IKeywordSearchService</c> 를 읽는다 — 영속 스토어가 키워드 인덱스를 등록하면
    /// (예: SQLite) 재시작 뒤에도 그 인덱스를 본다. 기본 인메모리 BM25 만 등록된 경우에는 이 프로세스가 인덱싱한
    /// 문서만 본다.
    /// </remarks>
    public async Task<IEnumerable<VectorSearchResult>> HybridSearchAsync(
        string keyword,
        string query,
        int? maxResults = null,
        double vectorWeight = 0.7,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        return await HybridSearchAsync(keyword, query, null, maxResults, vectorWeight, filter, cancellationToken);
    }

    /// <summary>
    /// 하이브리드 검색 (키워드 + 벡터) with RRF fusion (Phase 3: 진행률 모니터링 지원).
    /// 생략한 <paramref name="maxResults"/> 는 <see cref="RetrieverOptions.DefaultMaxResults"/>.
    /// </summary>
    public async Task<IEnumerable<VectorSearchResult>> HybridSearchAsync(
        string keyword,
        string query,
        IProgress<SearchProgress>? progress,
        int? maxResults = null,
        double vectorWeight = 0.7,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        return await GuardAsync(
            await HybridSearchResolvedAsync(
                keyword, query, progress, maxResults ?? _options.DefaultMaxResults, vectorWeight, filter, cancellationToken),
            cancellationToken);
    }

    private async Task<IEnumerable<VectorSearchResult>> HybridSearchResolvedAsync(
        string keyword,
        string query,
        IProgress<SearchProgress>? progress,
        int maxResults,
        double vectorWeight,
        Dictionary<string, object>? filter,
        CancellationToken cancellationToken)
    {
        var queryId = Guid.NewGuid().ToString();
        var startTime = DateTime.UtcNow;

        try
        {
            // Phase 3: 이벤트 발생 - 검색 시작
            SearchStarted?.Invoke(this, new SearchStartedEventArgs
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                SearchType = "Hybrid",
                TopK = maxResults,
                StartedAt = startTime,
                Parameters = new Dictionary<string, object>
                {
                    ["keyword"] = keyword,
                    ["query"] = query,
                    ["vectorWeight"] = vectorWeight
                }
            });

            LogHybridSearch(_logger, keyword, query);

            // Phase 3: 진행률 보고 - 시작 (0%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                CurrentStep = 0,
                TotalSteps = 4,
                ProgressPercentage = 0,
                Status = "Starting",
                Message = "Starting hybrid search"
            });

            // Phase 3: 진행률 보고 - 벡터 검색 (25%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                CurrentStep = 1,
                TotalSteps = 4,
                ProgressPercentage = 25,
                Status = "Vector Search",
                Message = "Performing vector similarity search"
            });

            // Perform vector search
            // Unguarded legs: the fused result is guarded once by the public overload.
            // Keyword-only: there is no vector leg, so the keyword leg alone ranks (explicitly, not by catching a failure).
            var vectorResults = IsKeywordOnly
                ? []
                : await SearchResolvedAsync(query, progress: null, maxResults * 2, 0, filter, cancellationToken);

            // Phase 3: 진행률 보고 - 키워드 검색 (50%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                CurrentStep = 2,
                TotalSteps = 4,
                ProgressPercentage = 50,
                Status = "Keyword Search",
                Message = "Performing keyword search"
            });

            // Perform keyword search
            var keywordResults = await KeywordSearchResolvedAsync(keyword, progress: null, maxResults * 2, filter, cancellationToken);

            WarnIfKeywordLegContributedNothing(keywordResults, vectorResults, keyword);

            // Phase 3: 진행률 보고 - 결과 통합 (75%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                CurrentStep = 3,
                TotalSteps = 4,
                ProgressPercentage = 75,
                Status = "Fusion",
                Message = "Fusing results with RRF/weighted fusion"
            });

            // Use RRF fusion if weights are equal, otherwise use weighted fusion
            if (_rankFusionService is null)
                throw new InvalidOperationException("RankFusionService is required for hybrid search.");

            IEnumerable<VectorSearchResult> combinedResults;

            if (Math.Abs(vectorWeight - 0.5) < 0.01) // Equal weights, use RRF
            {
                var resultSets = new Dictionary<string, IEnumerable<RankedResultCore>>
                {
                    ["vector"] = ConvertToRankedResults(vectorResults, "vector"),
                    ["keyword"] = ConvertToRankedResults(keywordResults, "keyword")
                };

                var fusedResults = _rankFusionService.FuseWithRRF(resultSets, k: 60, topN: maxResults);
                combinedResults = ConvertFromRankedResults(fusedResults);
            }
            else // Use weighted fusion
            {
                var resultSets = new Dictionary<string, (IEnumerable<RankedResultCore> results, double weight)>
                {
                    ["vector"] = (ConvertToRankedResults(vectorResults, "vector"), vectorWeight),
                    ["keyword"] = (ConvertToRankedResults(keywordResults, "keyword"), 1.0 - vectorWeight)
                };

                var fusedResults = _rankFusionService.FuseWithWeights(resultSets, topN: maxResults);
                combinedResults = ConvertFromRankedResults(fusedResults);
            }

            var finalResults = combinedResults.ToList();

            // Phase 3: 진행률 보고 - 완료 (100%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                CurrentStep = 4,
                TotalSteps = 4,
                ProgressPercentage = 100,
                Status = "Completed",
                Message = $"Found {finalResults.Count} hybrid results",
                ResultsFound = finalResults.Count
            });

            // Phase 3: 이벤트 발생 - 검색 완료
            SearchCompleted?.Invoke(this, new SearchCompletedEventArgs
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                SearchType = "Hybrid",
                ResultsFound = finalResults.Count,
                RequestedTopK = maxResults,
                ProcessingTime = DateTime.UtcNow - startTime,
                Metadata = new Dictionary<string, object>
                {
                    ["vectorResults"] = vectorResults.Count(),
                    ["keywordResults"] = keywordResults.Count(),
                    ["vectorWeight"] = vectorWeight
                }
            });

            return finalResults;
        }
        catch (Exception ex)
        {
            // Phase 3: 이벤트 발생 - 검색 실패
            SearchFailed?.Invoke(this, new SearchFailedEventArgs
            {
                QueryId = queryId,
                Query = $"Hybrid: {keyword} | {query}",
                ErrorMessage = ex.Message,
                Exception = ex
            });
            throw;
        }
    }

    /// <summary>
    /// 키워드 기반 검색
    /// </summary>
    /// <remarks>
    /// 등록된 <c>IKeywordSearchService</c> 를 읽는다 — 영속 스토어가 키워드 인덱스를 등록하면(예: SQLite)
    /// 재시작 뒤에도 결과가 있다. 기본 인메모리 BM25 만 등록된 경우에는 이 프로세스가 인덱싱한 문서만 본다.
    /// </remarks>
    public async Task<IEnumerable<VectorSearchResult>> KeywordSearchAsync(
        string keyword,
        int? maxResults = null,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        return await KeywordSearchAsync(keyword, null, maxResults, filter, cancellationToken);
    }

    /// <summary>
    /// 키워드 기반 검색 (Phase 3: 진행률 모니터링 지원). 생략한 <paramref name="maxResults"/> 는
    /// <see cref="RetrieverOptions.DefaultMaxResults"/>.
    /// </summary>
    public async Task<IEnumerable<VectorSearchResult>> KeywordSearchAsync(
        string keyword,
        IProgress<SearchProgress>? progress,
        int? maxResults = null,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        return await GuardAsync(
            await KeywordSearchResolvedAsync(
                keyword, progress, maxResults ?? _options.DefaultMaxResults, filter, cancellationToken),
            cancellationToken);
    }

    private async Task<IEnumerable<VectorSearchResult>> KeywordSearchResolvedAsync(
        string keyword,
        IProgress<SearchProgress>? progress,
        int maxResults,
        Dictionary<string, object>? filter,
        CancellationToken cancellationToken)
    {
        var queryId = Guid.NewGuid().ToString();
        var startTime = DateTime.UtcNow;

        try
        {
            // Phase 3: 이벤트 발생 - 검색 시작
            SearchStarted?.Invoke(this, new SearchStartedEventArgs
            {
                QueryId = queryId,
                Query = keyword,
                SearchType = "Keyword",
                TopK = maxResults,
                StartedAt = startTime
            });

            LogKeywordSearch(_logger, keyword);

            // Phase 3: 진행률 보고 - 시작 (0%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = keyword,
                CurrentStep = 0,
                TotalSteps = 5,
                ProgressPercentage = 0,
                Status = "Starting",
                Message = "Starting keyword search"
            });

            // Phase 3: 진행률 보고 - 문서 검색 (25%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = keyword,
                CurrentStep = 1,
                TotalSteps = 5,
                ProgressPercentage = 25,
                Status = "Searching",
                Message = "Searching document repository"
            });

            // The keyword index is the authority here. This used to run through
            // IDocumentRepository.SearchByKeywordAsync plus a substring scan over each document's
            // chunks, which meant the v1 entry point had its own notion of "the keyword index" —
            // process-local, unranked, and empty after a restart even when a persistent keyword
            // backend was registered. One backend, two entry points.
            var keywordMatches = _keywordSearchService is null
                ? []
                : await _keywordSearchService.SearchAsync(
                    keyword,
                    new Core.Application.Interfaces.KeywordSearchOptions
                    {
                        MaxResults = maxResults,
                        // Pushed into the query: filtering the global top N afterwards returns nothing for a scope
                        // whose chunks lose the global ranking (the interface's own remark).
                        MetadataFilter = filter is { Count: > 0 } ? filter : null,
                    },
                    cancellationToken);

            // Phase 3: 진행률 보고 - 청크 처리 (50%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = keyword,
                CurrentStep = 2,
                TotalSteps = 5,
                ProgressPercentage = 50,
                Status = "Processing",
                Message = $"Processing {keywordMatches.Count} keyword matches"
            });

            var results = keywordMatches.Select(match => new VectorSearchResult
            {
                DocumentChunk = match.Chunk,
                Score = (float)match.Score,
                Rank = 0,
                Distance = 0,
                Metadata = match.Chunk.Metadata is null
                    ? new Dictionary<string, object>()
                    : new Dictionary<string, object>(match.Chunk.Metadata)
            }).ToList();

            // Phase 3: 진행률 보고 - 필터링 (75%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = keyword,
                CurrentStep = 3,
                TotalSteps = 5,
                ProgressPercentage = 75,
                Status = "Filtering",
                Message = "Applying metadata filters and sorting",
                ResultsFound = results.Count
            });

            // Apply filter if provided
            if (filter != null && filter.Count != 0)
            {
                results = ApplyFilter(results, filter);
            }

            var finalResults = results.OrderByDescending(r => r.Score).Take(maxResults).ToList();

            // Phase 3: 진행률 보고 - 완료 (100%)
            progress?.Report(new SearchProgress
            {
                QueryId = queryId,
                Query = keyword,
                CurrentStep = 5,
                TotalSteps = 5,
                ProgressPercentage = 100,
                Status = "Completed",
                Message = $"Found {finalResults.Count} keyword matches",
                ResultsFound = finalResults.Count
            });

            // Phase 3: 이벤트 발생 - 검색 완료
            SearchCompleted?.Invoke(this, new SearchCompletedEventArgs
            {
                QueryId = queryId,
                Query = keyword,
                SearchType = "Keyword",
                ResultsFound = finalResults.Count,
                RequestedTopK = maxResults,
                ProcessingTime = DateTime.UtcNow - startTime
            });

            return finalResults;
        }
        catch (Exception ex)
        {
            // Phase 3: 이벤트 발생 - 검색 실패
            SearchFailed?.Invoke(this, new SearchFailedEventArgs
            {
                QueryId = queryId,
                Query = keyword,
                ErrorMessage = ex.Message,
                Exception = ex
            });
            throw;
        }
    }

    /// <summary>
    /// 문서 ID로 조회
    /// </summary>
    public async Task<Document?> GetDocumentAsync(
        string documentId,
        CancellationToken cancellationToken = default)
    {
        LogGettingDocument(_logger, documentId);
        
        // Check cache
        if (_cacheService != null)
        {
            var cachedDoc = await _cacheService.GetAsync<Document>(SearchCacheKeys.Document(documentId), cancellationToken);
            if (cachedDoc != null)
                return cachedDoc;
        }

        var stored = await _documentRepository.GetByIdAsync(documentId, cancellationToken);
        Document? document = null;

        if (stored != null)
        {
            // The repository hands out the record it holds, which may still carry the chunks it was indexed with. The
            // chunks come from the store instead, onto a copy: adding them to the record returned every chunk twice and
            // grew the stored record on each read.
            document = new Document
            {
                Id = stored.Id,
                FileName = stored.FileName,
                FilePath = stored.FilePath,
                Content = stored.Content,
                ContentHash = stored.ContentHash,
                Status = stored.Status,
                CreatedAt = stored.CreatedAt,
                UpdatedAt = stored.UpdatedAt,
                Metadata = new Dictionary<string, object>(stored.Metadata),
            };

            var chunks = await VectorStore.GetByDocumentIdAsync(documentId, cancellationToken);
            foreach (var chunk in chunks.OrderBy(c => c.ChunkIndex))
            {
                document.AddChunk(chunk);
            }

            // Cache document
            if (_cacheService != null)
            {
                await _cacheService.SetAsync(SearchCacheKeys.Document(documentId), document, _options.CacheDuration, cancellationToken);
            }
        }

        return document;
    }

    /// <summary>
    /// 청크 ID로 조회
    /// </summary>
    public async Task<DocumentChunkEntity?> GetChunkAsync(
        string chunkId,
        CancellationToken cancellationToken = default)
    {
        LogGettingChunk(_logger, chunkId);
        return await VectorStore.GetByIdAsync(chunkId, cancellationToken);
    }

    /// <summary>
    /// Documents similar to <paramref name="documentId"/>, one result per document (its best-matching chunk), best first,
    /// the source document excluded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With an embedding service the whole document is the query: the mean of its chunk vectors, searched like any
    /// vector, with <paramref name="minScore"/> as the similarity floor (default 0.5, separate from the search
    /// threshold). Keyword-only (<see cref="IsKeywordOnly"/>, or a document whose chunks have no vectors yet) the
    /// document's most frequent terms are the keyword query, ranked by BM25; <paramref name="minScore"/> does not apply
    /// to those scores. Either way <paramref name="filter"/> scopes the candidates the way it scopes a search.
    /// </para>
    /// <para>An unknown document yields no results.</para>
    /// </remarks>
    public async Task<IEnumerable<VectorSearchResult>> FindSimilarAsync(
        string documentId,
        int? maxResults = null,
        float minScore = 0.5f,
        Dictionary<string, object>? filter = null,
        CancellationToken cancellationToken = default)
    {
        return await GuardAsync(
            await FindSimilarResolvedAsync(documentId, maxResults ?? _options.DefaultMaxResults, minScore, filter, cancellationToken),
            cancellationToken);
    }

    /// <summary>How many terms of the source document make up the keyword query of a keyword-only similarity search.</summary>
    private const int SimilarityQueryTerms = 24;

    private async Task<IEnumerable<VectorSearchResult>> FindSimilarResolvedAsync(
        string documentId,
        int maxResults,
        float minScore,
        Dictionary<string, object>? filter,
        CancellationToken cancellationToken)
    {
        LogFindingSimilarDocuments(_logger, documentId);

        var chunks = (await VectorStore.GetByDocumentIdAsync(documentId, cancellationToken)).ToList();
        if (chunks.Count == 0 || maxResults <= 0)
            return [];

        var vectors = chunks.Where(c => c.Embedding is { Length: > 0 }).Select(c => c.Embedding!).ToList();
        var candidates = !IsKeywordOnly && vectors.Count > 0
            ? await SimilarByVectorAsync(Centroid(vectors), chunks.Count, maxResults, minScore, filter, cancellationToken)
            : await SimilarByKeywordAsync(chunks, maxResults, filter, cancellationToken);

        // One result per document: its best chunk. The source document is never its own neighbour.
        return candidates
            .Where(r => r.DocumentChunk.DocumentId != documentId)
            .GroupBy(r => r.DocumentChunk.DocumentId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(r => r.Score).First())
            .OrderByDescending(r => r.Score)
            .Take(maxResults)
            .Select((r, rank) => new VectorSearchResult
            {
                DocumentChunk = r.DocumentChunk,
                Score = r.Score,
                Rank = rank + 1,
                Distance = r.Distance,
                Metadata = r.Metadata,
            })
            .ToList();
    }

    private async Task<List<VectorSearchResult>> SimilarByVectorAsync(
        float[] query, int sourceChunks, int maxResults, float minScore, Dictionary<string, object>? filter, CancellationToken cancellationToken)
    {
        // Several chunks per document come back, and the source's own chunks rank first: fetch enough to still have
        // maxResults other documents after grouping.
        var topK = (maxResults + 1) * 4 + sourceChunks;
        var hits = await VectorStore.SearchAsync(query, topK, minScore, filter, cancellationToken);
        return hits.Select(chunk => new VectorSearchResult
        {
            DocumentChunk = chunk,
            Score = chunk.Score ?? 0f,
            Distance = 1f - (chunk.Score ?? 0f),
            Metadata = chunk.Metadata ?? new(),
        }).ToList();
    }

    private async Task<List<VectorSearchResult>> SimilarByKeywordAsync(
        List<DocumentChunkEntity> chunks, int maxResults, Dictionary<string, object>? filter, CancellationToken cancellationToken)
    {
        if (_keywordSearchService is null)
            return [];

        var query = SimilarityQuery(chunks.Select(c => c.Content));
        if (query.Length == 0)
            return [];

        var matches = await _keywordSearchService.SearchAsync(
            query,
            new Core.Application.Interfaces.KeywordSearchOptions
            {
                MaxResults = (maxResults + 1) * 4 + chunks.Count,
                MetadataFilter = filter is { Count: > 0 } ? filter : null,
            },
            cancellationToken);

        return matches.Select(match => new VectorSearchResult
        {
            DocumentChunk = match.Chunk,
            Score = (float)match.Score,
            Metadata = match.Chunk.Metadata ?? new(),
        }).ToList();
    }

    /// <summary>
    /// The keyword query standing for a whole document: its most frequent terms (letters or digits, two or more
    /// characters), most frequent first; ties keep first appearance. The keyword analyzer tokenizes it like any query.
    /// </summary>
    internal static string SimilarityQuery(IEnumerable<string> contents)
    {
        var counts = new Dictionary<string, (int Count, int First)>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (var content in contents)
        {
            foreach (System.Text.RegularExpressions.Match m in SimilarityTermPattern().Matches(content ?? string.Empty))
            {
                var term = m.Value;
                counts[term] = counts.TryGetValue(term, out var seen) ? (seen.Count + 1, seen.First) : (1, position);
                position++;
            }
        }

        return string.Join(' ', counts
            .OrderByDescending(kv => kv.Value.Count)
            .ThenBy(kv => kv.Value.First)
            .Take(SimilarityQueryTerms)
            .Select(kv => kv.Key));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[\p{L}\p{N}]{2,}")]
    private static partial System.Text.RegularExpressions.Regex SimilarityTermPattern();

    /// <summary>The L2-normalized mean of the vectors: the document as one point in the vector space.</summary>
    private static float[] Centroid(List<float[]> vectors)
    {
        var dimension = vectors[0].Length;
        var sum = new float[dimension];
        foreach (var v in vectors.Where(v => v.Length == dimension))
        {
            for (var i = 0; i < dimension; i++)
                sum[i] += v[i];
        }

        var norm = MathF.Sqrt(sum.Sum(x => x * x));
        if (norm > 0f)
        {
            for (var i = 0; i < dimension; i++)
                sum[i] /= norm;
        }
        return sum;
    }

    /// <summary>
    /// 통계 정보 조회
    /// </summary>
    public async Task<RetrievalStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        var chunkCount = await VectorStore.CountAsync(cancellationToken);

        // Prefer vector store's distinct document count over in-memory repository
        // (InMemoryDocumentRepository resets on restart, but vector store is persistent)
        var docCount = await VectorStore.GetDistinctDocumentCountAsync(cancellationToken);
        if (docCount == 0)
        {
            // Fallback to document repository for stores that haven't implemented GetDistinctDocumentCountAsync
            docCount = await _documentRepository.GetCountAsync(cancellationToken);
        }

        return new RetrievalStatistics
        {
            TotalDocuments = docCount,
            TotalChunks = chunkCount,
            AverageChunksPerDocument = docCount > 0 ? (double)chunkCount / docCount : 0,
            CacheEnabled = _cacheService != null,
            VectorStoreProvider = _vectorStore.GetType().Name,
            ResolvedStoreName = _vectorStore.ResolvedStoreName,
            DetectedDimension = _vectorStore.DetectedDimension
        };
    }

    private static void EnsureStandardMetadata(Dictionary<string, object> metadata, int chunkIndex, int totalChunks, int tokenCount)
    {
        metadata["chunkIndex"] = chunkIndex;
        metadata["totalChunks"] = totalChunks;
        metadata["tokenCount"] = tokenCount;
    }

    /// <summary>
    /// Filters results to those whose metadata matches every filter entry, under the same semantics
    /// the stores use (<see cref="VectorStoreBase.MatchesMetadataFilter"/>). Reusing it is what keeps
    /// a value that round-tripped through a JSON column (materialized as <c>JsonElement</c>) matching
    /// the raw CLR value the caller filtered on; raw object equality does not.
    /// </summary>
    private static List<VectorSearchResult> ApplyFilter(List<VectorSearchResult> results, Dictionary<string, object> filter)
    {
        var matcher = MetadataFilterMatcher.Compile(filter);
        return results.Where(r => matcher.Matches(r.DocumentChunk.DocumentId, r.Metadata)).ToList();
    }

    private static IEnumerable<VectorSearchResult> CombineResults(
        IEnumerable<VectorSearchResult> vectorResults,
        IEnumerable<VectorSearchResult> keywordResults,
        double vectorWeight)
    {
        var keywordWeight = 1.0 - vectorWeight;
        var combined = new Dictionary<string, VectorSearchResult>();

        // Add vector results
        foreach (var result in vectorResults)
        {
            var key = $"{result.DocumentChunk.DocumentId}:{result.DocumentChunk.Id}";
            combined[key] = result;
        }

        // Combine with keyword results
        foreach (var result in keywordResults)
        {
            var key = $"{result.DocumentChunk.DocumentId}:{result.DocumentChunk.Id}";
            if (combined.TryGetValue(key, out var existing))
            {
                // Create new result with combined score
                combined[key] = new VectorSearchResult
                {
                    DocumentChunk = existing.DocumentChunk,
                    Score = existing.Score * vectorWeight + result.Score * keywordWeight,
                    Rank = existing.Rank,
                    Distance = existing.Distance,
                    Metadata = existing.Metadata
                };
            }
            else
            {
                combined[key] = new VectorSearchResult
                {
                    DocumentChunk = result.DocumentChunk,
                    Score = result.Score * keywordWeight,
                    Rank = result.Rank,
                    Distance = result.Distance,
                    Metadata = result.Metadata
                };
            }
        }

        return combined.Values.OrderByDescending(r => r.Score);
    }

    private static DocumentChunkModel ConvertToModelChunk(DocumentChunkEntity entityChunk)
    {
        var modelChunk = DocumentChunkModel.Create(
            entityChunk.DocumentId,
            entityChunk.Content,
            entityChunk.ChunkIndex,
            entityChunk.TotalChunks,
            entityChunk.Embedding,
            0f, // score
            entityChunk.TokenCount,
            entityChunk.Metadata
        );

        // Preserve the Id from the entity
        return new DocumentChunkModel
        {
            Id = entityChunk.Id,
            DocumentId = modelChunk.DocumentId,
            Content = modelChunk.Content,
            ChunkIndex = modelChunk.ChunkIndex,
            TotalChunks = modelChunk.TotalChunks,
            Embedding = modelChunk.Embedding,
            Score = modelChunk.Score,
            TokenCount = modelChunk.TokenCount,
            Metadata = modelChunk.Metadata,
            CreatedAt = modelChunk.CreatedAt
        };
    }

    private static IEnumerable<RankedResultCore> ConvertToRankedResults(IEnumerable<VectorSearchResult> searchResults, string source)
    {
        return searchResults.Select((r, index) => new RankedResultCore
        {
            Id = r.DocumentChunk.Id,
            DocumentId = r.DocumentChunk.DocumentId,
            ChunkId = r.DocumentChunk.Id,
            Content = r.DocumentChunk.Content,
            Score = (float)r.Score,
            Rank = index + 1,
            Source = source,
            Metadata = r.Metadata
        });
    }

    private static IEnumerable<VectorSearchResult> ConvertFromRankedResults(IEnumerable<RankedResultCore> rankedResults)
    {
        return rankedResults.Select(r => new VectorSearchResult
        {
            DocumentChunk = new DocumentChunkEntity  // Use entity directly
            {
                Id = r.ChunkId,
                DocumentId = r.DocumentId,
                Content = r.Content,
                ChunkIndex = 0,
                TokenCount = 0,
                Metadata = r.Metadata ?? new Dictionary<string, object>()
            },
            Score = (float)r.Score,
            Rank = r.Rank,
            Distance = 0,
            Metadata = r.Metadata ?? new Dictionary<string, object>()
        });
    }

}


/// <summary>
/// Retriever 옵션
/// </summary>
/// <summary>
/// Retriever 옵션 — <see cref="FluxIndexContextBuilder.WithSearchOptions"/> / <c>WithIndexerOptions</c> 류로 설정한다.
/// </summary>
public class RetrieverOptions
{
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// <c>SearchAsync</c>·<c>HybridSearchAsync</c>·<c>KeywordSearchAsync</c>·<c>FindSimilarAsync</c>·양자화 검색이
    /// <c>maxResults</c> 를 생략했을 때의 결과 수.
    /// </summary>
    public int DefaultMaxResults { get; set; } = 10;

    /// <summary>
    /// <c>SearchAsync</c> 가 <c>minScore</c> 를 생략했을 때의 최소 유사도. 기본 0.2 — 0.38.0 전까지 메서드 파라미터
    /// 상수가 0.2 였고(이 속성은 0.5 로 선언만 돼 있었다) 그 실효값을 유지한다. <c>FindSimilarAsync</c>(0.5)와
    /// 양자화 검색(0.0)은 자기 기본을 갖는다.
    /// </summary>
    public float DefaultMinScore { get; set; } = 0.2f;
}

/// <summary>
/// 통계 정보
/// </summary>
public class RetrievalStatistics
{
    public int TotalDocuments { get; set; }
    public int TotalChunks { get; set; }
    public double AverageChunksPerDocument { get; set; }
    public bool CacheEnabled { get; set; }
    public string VectorStoreProvider { get; set; } = string.Empty;
    public string? ResolvedStoreName { get; set; }
    public int? DetectedDimension { get; set; }
}