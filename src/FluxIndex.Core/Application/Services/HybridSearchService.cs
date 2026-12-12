using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Models;
using FluxIndex.Core.Domain.Models;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DomainHybridSearchResult = FluxIndex.Core.Domain.Models.HybridSearchResult;
using DomainHybridSearchOptions = FluxIndex.Core.Domain.Models.HybridSearchOptions;

namespace FluxIndex.Core.Application.Services;

/// <summary>
/// 하이브리드 검색 서비스 - 벡터 + 키워드 융합 검색
/// </summary>
public partial class HybridSearchService : IHybridSearchService
{
    private readonly IVectorStore _vectorStore;
    private readonly IKeywordSearchService _keywordSearchService;
    private readonly IEmbeddingService _embeddingService;
    private readonly IVectorQuantizer? _quantizer;
    private readonly IDynamicFusionService? _dynamicFusion;
    private readonly IGraphChunkRetriever? _graphRetriever;
    private readonly ILogger<HybridSearchService> _logger;

    /// <summary>
    /// Creates the service without quantized search or Dynamic Alpha Tuning.
    /// </summary>
    public HybridSearchService(
        IVectorStore vectorStore,
        IKeywordSearchService keywordSearchService,
        IEmbeddingService embeddingService,
        ILogger<HybridSearchService> logger)
        : this(vectorStore, keywordSearchService, embeddingService, logger, quantizer: null, dynamicFusion: null, graphRetriever: null)
    {
    }

    /// <summary>
    /// Creates the service with the optional collaborators a container provides: a <paramref name="quantizer"/> for
    /// quantized two-stage search, a <paramref name="dynamicFusion"/> service for
    /// <see cref="HybridSearchOptions.EnableDynamicAlphaTuning"/> and a <paramref name="graphRetriever"/> for
    /// <see cref="HybridSearchOptions.GraphOptions"/>. One constructor takes them all, so a container resolves
    /// whichever of them is registered; with one constructor per combination it picked the longest one it could fill
    /// and dropped Dynamic Alpha Tuning whenever no quantizer was registered.
    /// </summary>
    public HybridSearchService(
        IVectorStore vectorStore,
        IKeywordSearchService keywordSearchService,
        IEmbeddingService embeddingService,
        ILogger<HybridSearchService> logger,
        IVectorQuantizer? quantizer = null,
        IDynamicFusionService? dynamicFusion = null,
        IGraphChunkRetriever? graphRetriever = null)
    {
        _vectorStore = vectorStore ?? throw new ArgumentNullException(nameof(vectorStore));
        _keywordSearchService = keywordSearchService ?? throw new ArgumentNullException(nameof(keywordSearchService));
        _embeddingService = embeddingService ?? throw new ArgumentNullException(nameof(embeddingService));
        _quantizer = quantizer;
        _dynamicFusion = dynamicFusion;
        _graphRetriever = graphRetriever;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// 양자화 검색 지원 여부
    /// </summary>
    public bool SupportsQuantizedSearch => _quantizer != null && _vectorStore is IQuantizedVectorStore;

    /// <summary>
    /// 하이브리드 검색 실행
    /// </summary>
    public async Task<IReadOnlyList<HybridSearchResult>> SearchAsync(
        string query,
        HybridSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<HybridSearchResult>();

        options ??= new HybridSearchOptions();
        HybridFusion.ValidatePriors(options.DocumentPriors, options.PriorWeight);

        if (_logger.IsEnabled(LogLevel.Information))
            LogHybridSearch16(_logger, query);
        var stopwatch = Stopwatch.StartNew();

        // HybridSearchOptions.TimeoutMs bounds the whole search. The legs run on the linked token, so their
        // catch-alls (which let only the token they are given through) pass a timeout up instead of turning it
        // into an empty leg, and the expiry below becomes a TimeoutException rather than a short result.
        var timeoutMs = options.TimeoutMs;
        using var timeout = timeoutMs > 0 ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        timeout?.CancelAfter(timeoutMs);
        var searchToken = timeout?.Token ?? cancellationToken;

        try
        {
            // 1. 융합 결정 — 호출자가 지정한 값은 그대로, 비운 값만 DAT 또는 쿼리 휴리스틱이 채운다
            (options, var fusion) = await ResolveFusionAsync(query, options, searchToken);
            fusion = HybridGraphLeg.Prepare(fusion, options, _graphRetriever);

            // 2. 병렬로 벡터 · 키워드 · (요청 시) 그래프 검색 실행
            var vectorTask = ExecuteVectorSearchAsync(query, options, searchToken);
            var sparseTask = ExecuteSparseSearchAsync(query, options, searchToken);
            var graphTask = HybridGraphLeg.RunAsync(_graphRetriever, query, options, _logger, searchToken);

            await Task.WhenAll(vectorTask, sparseTask, graphTask);

            var (vectorResults, queryEmbedding) = await vectorTask;
            var sparseResults = await sparseTask;
            var graphResults = await graphTask;

            // A leg whose backend ignored the token and failed some other way after the deadline was degraded to
            // empty by its catch-all; past the limit the answer is a timeout, not that partial result.
            searchToken.ThrowIfCancellationRequested();

            LogHybridSearch13(_logger, vectorResults.Count, sparseResults.Count);
            if (options.GraphOptions is not null)
                LogGraphLegResults(_logger, graphResults.Count);

            // 3. 결과 융합
            // A document with a positive prior that no leg found is searched for under the same scope and merged into the
            // vector leg by its real similarity.
            if (queryEmbedding is not null && options.DocumentPriors is { Count: > 0 })
            {
                vectorResults = await PullInPriorDocumentsAsync(
                    queryEmbedding, options, vectorResults, sparseResults, graphResults, searchToken);
            }

            var fusedResults = HybridFusion.Fuse(
                vectorResults, sparseResults, graphResults, fusion, options.MaxResults, options.MinFusedScore,
                options.DocumentPriors, options.PriorWeight);

            stopwatch.Stop();
            LogHybridSearch12(_logger, fusedResults.Count, stopwatch.ElapsedMilliseconds);

            return fusedResults;
        }
        catch (OperationCanceledException ex) when (timeout is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Information))
                LogHybridSearch11(_logger, ex, query);
            throw new TimeoutException($"The hybrid search did not complete within {timeoutMs} ms (HybridSearchOptions.TimeoutMs).", ex);
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Information))
                LogHybridSearch11(_logger, ex, query);
            throw;
        }
    }

    /// <summary>
    /// 배치 하이브리드 검색
    /// </summary>
    public async Task<IReadOnlyList<BatchHybridSearchResult>> SearchBatchAsync(
        IReadOnlyList<string> queries,
        HybridSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (queries.Count == 0)
            return Array.Empty<BatchHybridSearchResult>();

        options ??= new HybridSearchOptions();

        LogHybridSearch10(_logger, queries.Count);

        var batchResults = new List<BatchHybridSearchResult>();

        // 배치 크기로 나누어 처리
        const int batchSize = 5;
        for (int i = 0; i < queries.Count; i += batchSize)
        {
            var batch = queries.Skip(i).Take(batchSize).ToList();
            var batchTasks = batch.Select(async query =>
            {
                var stopwatch = Stopwatch.StartNew();
                var results = await SearchAsync(query, options, cancellationToken);
                var strategy = LeavesFusionToService(options)
                    ? await RecommendSearchStrategyAsync(query, cancellationToken)
                    : new HybridSearchStrategy { Type = SearchStrategyType.Balanced };

                stopwatch.Stop();

                return new BatchHybridSearchResult
                {
                    Query = query,
                    Results = results,
                    SearchTimeMs = stopwatch.Elapsed.TotalMilliseconds,
                    Strategy = strategy
                };
            });

            var batchResult = await Task.WhenAll(batchTasks);
            batchResults.AddRange(batchResult);

            if (cancellationToken.IsCancellationRequested)
                break;
        }

        LogHybridSearch9(_logger, batchResults.Count);
        return batchResults.AsReadOnly();
    }

    /// <summary>
    /// 검색 전략 추천
    /// </summary>
    public async Task<HybridSearchStrategy> RecommendSearchStrategyAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask; // 비동기 인터페이스 준수

        var characteristics = AnalyzeQueryCharacteristics(query);
        var strategy = DetermineOptimalStrategy(characteristics);

        if (_logger.IsEnabled(LogLevel.Information))
            LogHybridSearch8(_logger, query, strategy.Type);

        return strategy;
    }

    /// <summary>
    /// 융합 성능 평가
    /// </summary>
    public async Task<FusionPerformanceMetrics> EvaluateFusionPerformanceAsync(
        IReadOnlyList<string> testQueries,
        IReadOnlyList<IReadOnlyList<string>> groundTruth,
        CancellationToken cancellationToken = default)
    {
        if (testQueries.Count != groundTruth.Count)
            throw new ArgumentException("The number of test queries does not match the number of ground-truth entries.");

        LogHybridSearch7(_logger, testQueries.Count);

        var metrics = new List<QueryMetrics>();
        var searchTimes = new List<double>();
        var fusionMethodMetrics = new Dictionary<FusionMethod, List<double>>();

        for (int i = 0; i < testQueries.Count; i++)
        {
            var query = testQueries[i];
            var truth = groundTruth[i];

            var stopwatch = Stopwatch.StartNew();

            // 기본 옵션으로 검색
            var results = await SearchAsync(query, new HybridSearchOptions(), cancellationToken);

            stopwatch.Stop();
            searchTimes.Add(stopwatch.Elapsed.TotalMilliseconds);

            // 메트릭 계산
            var queryMetrics = CalculateQueryMetrics(results, truth);
            metrics.Add(queryMetrics);

            if (cancellationToken.IsCancellationRequested)
                break;
        }

        // 전체 메트릭 집계
        var avgPrecision = metrics.Average(m => m.Precision);
        var avgRecall = metrics.Average(m => m.Recall);
        var avgF1 = metrics.Average(m => m.F1Score);
        var avgMRR = metrics.Average(m => m.MRR);
        var avgNDCG = metrics.Average(m => m.NDCG);

        var performanceMetrics = new FusionPerformanceMetrics
        {
            Precision = avgPrecision,
            Recall = avgRecall,
            F1Score = avgF1,
            MRR = avgMRR,
            NDCG = avgNDCG,
            AverageSearchTimeMs = searchTimes.Average(),
            ContributionRatio = (0.7, 0.3) // 기본 가중치 기반
        };

        if (_logger.IsEnabled(LogLevel.Information))
            LogHybridSearch6(_logger, avgPrecision, avgRecall, avgF1);

        return performanceMetrics;
    }

    #region Private Methods

    private async Task<(IReadOnlyList<VectorSearchResult> Results, float[]? Embedding)> ExecuteVectorSearchAsync(
        string query,
        HybridSearchOptions options,
        CancellationToken cancellationToken)
    {
        // Keyword-only context: no vector leg to run. Skipped explicitly rather than through the failure handler below,
        // which exists for a vector backend that errors, not for one that was never configured.
        if (FluxIndex.Core.Application.Services.NoEmbeddingService.IsKeywordOnly(_embeddingService))
            return ([], null);

        try
        {
            // 쿼리 임베딩 생성
            var embedding = await _embeddingService.GenerateQueryEmbeddingAsync(query, cancellationToken);

            IEnumerable<(Domain.Entities.DocumentChunk Chunk, float Score)>? searchResults = null;

            // 양자화 검색 사용 여부 확인
            if (options.UseQuantizedSearch && SupportsQuantizedSearch)
            {
                searchResults = await ExecuteQuantizedVectorSearchAsync(
                    embedding,
                    options,
                    cancellationToken);
            }

            // 양자화 검색 미사용 또는 지원하지 않는 경우 일반 검색
            if (searchResults == null)
            {
                var filters = options.EffectiveVectorFilters is { Count: > 0 } effective
                    ? new Dictionary<string, object>(effective)
                    : null;
                var vectorResults = await _vectorStore.SearchAsync(
                    embedding,
                    VectorLegSize(options),
                    (float)options.VectorOptions.MinScore,
                    filters,
                    cancellationToken);

                searchResults = vectorResults.Select(chunk => (chunk, chunk.Score ?? 0f));
            }

            // DocumentChunk 엔티티를 VectorSearchResult로 변환
            var results = searchResults.Select((item, index) => new VectorSearchResult
            {
                DocumentChunk = item.Chunk,
                Score = item.Score,
                Rank = index + 1,
                Distance = 1.0 - item.Score // 점수를 거리로 변환
            }).ToList();

            return (results, embedding);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogHybridSearch5(_logger, ex);
            return (Array.Empty<VectorSearchResult>(), null);
        }
    }

    /// <summary>
    /// Searches the vector leg once more for the documents with a positive prior that no leg found - same embedding, same
    /// scope narrowed to those documents - and merges the best chunk of each into the leg by its score, re-ranked.
    /// </summary>
    private async Task<IReadOnlyList<VectorSearchResult>> PullInPriorDocumentsAsync(
        float[] embedding,
        HybridSearchOptions options,
        IReadOnlyList<VectorSearchResult> vectorResults,
        IReadOnlyList<SparseSearchResult> sparseResults,
        IReadOnlyList<GraphChunkHit> graphResults,
        CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in vectorResults) found.Add(hit.DocumentChunk.DocumentId);
        foreach (var hit in sparseResults) found.Add(hit.Chunk.DocumentId);
        foreach (var hit in graphResults) found.Add(hit.Chunk.DocumentId);

        var scope = new Dictionary<string, object>(options.EffectiveVectorFilters);
        var allowed = scope.TryGetValue(FilterKeys.DocumentId, out var scoped) ? DocumentIdsOf(scoped) : null;

        var wanted = options.DocumentPriors!
            .Where(p => p.Value > 0 && !found.Contains(p.Key) && (allowed is null || allowed.Contains(p.Key)))
            .OrderByDescending(p => p.Value)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Take(Math.Max(options.MaxResults, 0))
            .Select(p => p.Key)
            .ToList();
        if (wanted.Count == 0)
            return vectorResults;

        scope[FilterKeys.DocumentId] = wanted;
        try
        {
            // A few chunks per document, so one document's chunks do not crowd out another document's best one.
            var hits = await _vectorStore.SearchAsync(
                embedding, wanted.Count * 3, (float)options.VectorOptions.MinScore, scope, cancellationToken);
            var known = new HashSet<string>(vectorResults.Select(hit => hit.DocumentChunk.Id), StringComparer.Ordinal);
            var pulled = hits
                .GroupBy(chunk => chunk.DocumentId, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(chunk => chunk.Score ?? 0f).First())
                .Where(chunk => !known.Contains(chunk.Id));

            return vectorResults
                .Select(hit => (Chunk: hit.DocumentChunk, hit.Score))
                .Concat(pulled.Select(chunk => (Chunk: chunk, Score: (double)(chunk.Score ?? 0f))))
                .OrderByDescending(item => item.Score)
                .Select((item, index) => new VectorSearchResult
                {
                    DocumentChunk = item.Chunk,
                    Score = item.Score,
                    Rank = index + 1,
                    Distance = 1.0 - item.Score,
                })
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogHybridSearch5(_logger, ex);
            return vectorResults;
        }
    }

    // The document ids a document_id filter value admits: a scalar or a collection (match any).
    private static HashSet<string> DocumentIdsOf(object value) => value switch
    {
        string single => new HashSet<string>([single], StringComparer.Ordinal),
        System.Collections.IEnumerable many => new HashSet<string>(
            many.Cast<object?>().Where(v => v is not null).Select(v => v!.ToString()!), StringComparer.Ordinal),
        _ => new HashSet<string>([value.ToString()!], StringComparer.Ordinal),
    };

    /// <summary>
    /// 양자화 검색 실행 (Two-Stage: 양자화 검색 → 리랭킹)
    /// </summary>
    private async Task<IEnumerable<(Domain.Entities.DocumentChunk Chunk, float Score)>?> ExecuteQuantizedVectorSearchAsync(
        float[] embedding,
        HybridSearchOptions options,
        CancellationToken cancellationToken)
    {
        if (_quantizer == null || _vectorStore is not IQuantizedVectorStore quantizedStore)
        {
            return null;
        }

        try
        {
            // 쿼리 벡터 양자화
            var quantizedQuery = await _quantizer.QuantizeAsync(embedding, cancellationToken);

            var legSize = VectorLegSize(options);
            if (_logger.IsEnabled(LogLevel.Information))
                LogHybridSearch4(_logger, legSize, options.QuantizedCandidateMultiplier);

            // Two-Stage 검색: 양자화 검색 후 원본 벡터로 리랭킹
            // The same filters the plain vector leg applies: a quantized leg must not widen the search's scope.
            var filters = options.EffectiveVectorFilters is { Count: > 0 } effective
                ? new Dictionary<string, object>(effective)
                : null;
            var results = await quantizedStore.SearchWithRerankAsync(
                embedding,
                quantizedQuery,
                legSize,
                options.QuantizedCandidateMultiplier,
                options.QuantizedMinScore,
                filters,
                cancellationToken);

            return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogHybridSearch3(_logger, ex);
            return null;
        }
    }

    private async Task<IReadOnlyList<SparseSearchResult>> ExecuteSparseSearchAsync(
        string query,
        HybridSearchOptions options,
        CancellationToken cancellationToken)
    {
        var keywordOptions = ToKeywordSearchOptions(options);

        try
        {
            var keywordResults = await _keywordSearchService.SearchAsync(
                query, keywordOptions, cancellationToken);

            return keywordResults.Select(result => new SparseSearchResult
            {
                Chunk = result.Chunk,
                Score = result.Score,
                MatchedTerms = result.MatchedTerms,
                TermFrequencies = result.TermFrequencies
            }).ToArray();
        }
        catch (ArgumentException)
        {
            // A malformed filter is a caller error, not a backend outage. Degrading to vector-only
            // here would answer a scoped query with unscoped results and report success — the caller
            // would never learn their scope was discarded. Backend failures still degrade below;
            // this one has to reach the caller.
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogHybridSearch2(_logger, ex);
            return Array.Empty<SparseSearchResult>();
        }
    }

    /// <summary>
    /// How many candidates a leg fetches: its own <c>MaxResults</c>, but never fewer than the fused list
    /// is asked to return. The legs default to 10, so a caller that set only
    /// <see cref="HybridSearchOptions.MaxResults"/> got two lists of 10 fused into at most 20 results —
    /// about 15 after duplicates — whatever it asked for.
    /// </summary>
    private static int VectorLegSize(HybridSearchOptions options)
        => Math.Max(options.VectorOptions.MaxResults, options.MaxResults);

    /// <summary>
    /// Adapts the fusion-facing sparse options onto the keyword service contract.
    /// The two records exist because <c>HybridSearchOptions.SparseOptions</c> is public shape while
    /// <see cref="IKeywordSearchService"/> is the backend contract; only the interface was unified.
    /// </summary>
    private static KeywordSearchOptions ToKeywordSearchOptions(HybridSearchOptions options)
    {
        var sparseOptions = options.SparseOptions ?? new SparseSearchOptions();
        var filters = options.EffectiveSparseFilters;

        return new KeywordSearchOptions
        {
            MaxResults = Math.Max(sparseOptions.MaxResults, options.MaxResults),
            MinScore = sparseOptions.MinScore,
            K1 = sparseOptions.K1,
            B = sparseOptions.B,
            EnableTermExpansion = sparseOptions.EnableTermExpansion,
            // Was dropped here while the vector leg honoured its own equivalent — an option the
            // contract declares and the adapter discards is the same silent-ignore class as the
            // missing filter below.
            EnablePhraseSearch = sparseOptions.EnablePhraseSearch,
            MetadataFilter = filters is { Count: > 0 } ? filters : null
        };
    }

    private static QueryCharacteristics AnalyzeQueryCharacteristics(string query)
    {
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var length = tokens.Length;

        return new QueryCharacteristics
        {
            Length = length,
            ContainsTechnicalTerms = ContainsTechnicalTerms(tokens),
            ContainsCjk = KeywordSearch.CjkBigramTextAnalyzer.ContainsCjk(query),
        };
    }

    private static HybridSearchStrategy DetermineOptimalStrategy(QueryCharacteristics characteristics)
    {
        // A CJK query is vector-first at any length (see QueryCharacteristics.ContainsCjk); otherwise the whitespace length
        // stands for the query's shape - short lookups lean on the keyword leg, long natural-language queries on the vector leg.
        var strategyType = characteristics.ContainsCjk
            ? SearchStrategyType.VectorFirst
            : characteristics.Length switch
            {
                <= 2 => SearchStrategyType.SparseFirst, // 짧은 키워드
                <= 5 => SearchStrategyType.Balanced,    // 중간 길이
                _ => SearchStrategyType.VectorFirst     // 긴 자연어 쿼리
            };

        // Relative score fusion (each leg's scores min-max normalized, then a convex combination) with weights near the
        // middle: normalized scores already carry each leg's confidence, so the lean stays mild. Measured against the former
        // default (RRF 0.3/0.6/0.8, WeightedSum for technical terms) on four sets, nDCG@10: MIRACL-ko +0.017, AutoRAG-ko
        // (held out) +0.058, SciFact +0.031, NFCorpus -0.003.
        var fusionMethod = FusionMethod.RelativeScoreFusion;

        var weights = strategyType switch
        {
            SearchStrategyType.VectorFirst => (0.6, 0.4),
            SearchStrategyType.SparseFirst => (0.4, 0.6),
            _ => (0.5, 0.5)
        };

        return new HybridSearchStrategy
        {
            Type = strategyType,
            RecommendedFusion = fusionMethod,
            RecommendedWeights = weights,
            Confidence = 0.8,
            Reasoning = $"{characteristics.Length} token(s){(characteristics.ContainsCjk ? ", CJK" : "")}{(characteristics.ContainsTechnicalTerms ? ", technical terms" : "")}",
            QueryCharacteristics = characteristics
        };
    }

    /// <summary>
    /// True when the caller left any of the fusion method or the two weights for the service to choose.
    /// </summary>
    private static bool LeavesFusionToService(HybridSearchOptions options) =>
        options.FusionMethod is null || options.VectorWeight is null || options.SparseWeight is null;

    /// <summary>
    /// Decides the fusion for one query. A value the caller set is used as is; only the unset ones are filled — by
    /// Dynamic Alpha Tuning when it is enabled and registered, otherwise by the query heuristic. The returned options
    /// carry the DAT quantization recommendation, if any.
    /// </summary>
    private async Task<(HybridSearchOptions Options, AppliedFusion Fusion)> ResolveFusionAsync(
        string query,
        HybridSearchOptions options,
        CancellationToken cancellationToken)
    {
        if (!LeavesFusionToService(options))
        {
            return (options, new AppliedFusion(
                options.FusionMethod!.Value, options.VectorWeight!.Value, options.SparseWeight!.Value, options.RrfK,
                FusionSelection.Caller));
        }

        if (options.EnableDynamicAlphaTuning)
        {
            // Asked for and unavailable: falling back to the heuristic here ran the default fusion under an option
            // that said otherwise, and nothing told the caller.
            if (_dynamicFusion is null)
                throw new InvalidOperationException(
                    "HybridSearchOptions.EnableDynamicAlphaTuning is set, but this hybrid search service has no IDynamicFusionService. " +
                    "Register one with services.AddDynamicAlphaTuning() (the SDK builder and AddFluxIndexCore register it), or pass one to the constructor.");

            var datConfig = await _dynamicFusion.CalculateDynamicWeightsAsync(query, cancellationToken);
            if (_logger.IsEnabled(LogLevel.Information))
                LogHybridSearch15(_logger, datConfig.VectorWeight, datConfig.SparseWeight, datConfig.RecommendedFusion, datConfig.QueryType);

            return (
                options with { UseQuantizedSearch = datConfig.UseQuantizedSearch || options.UseQuantizedSearch },
                new AppliedFusion(
                    options.FusionMethod ?? datConfig.RecommendedFusion,
                    options.VectorWeight ?? datConfig.VectorWeight,
                    options.SparseWeight ?? datConfig.SparseWeight,
                    options.RrfK,
                    FusionSelection.DynamicAlphaTuning));
        }

        var strategy = await RecommendSearchStrategyAsync(query, cancellationToken);
        if (_logger.IsEnabled(LogLevel.Information))
            LogHybridSearch14(_logger, strategy.Type);

        return (options, new AppliedFusion(
            options.FusionMethod ?? strategy.RecommendedFusion,
            options.VectorWeight ?? strategy.RecommendedWeights.VectorWeight,
            options.SparseWeight ?? strategy.RecommendedWeights.SparseWeight,
            options.RrfK,
            FusionSelection.QueryHeuristic));
    }

    private static readonly char[] TokenPunctuation = ['.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '"', '\''];

    private static bool ContainsTechnicalTerms(string[] tokens)
    {
        // Whole tokens only. A substring test read "email", "maintain" and "html" as the technical
        // terms AI and ML, which moved those queries to weighted-sum fusion — a different ranking and a
        // different score scale from the rank fusion every other query gets.
        var technicalTerms = new[] { "API", "HTTP", "JSON", "SQL", "AI", "ML" };
        return tokens.Any(token => technicalTerms.Any(term =>
            token.Trim(TokenPunctuation).Equals(term, StringComparison.OrdinalIgnoreCase)));
    }

    private static QueryMetrics CalculateQueryMetrics(IReadOnlyList<HybridSearchResult> results, IReadOnlyList<string> groundTruth)
    {
        var resultIds = results.Select(r => r.Chunk.Id).ToHashSet();
        var truthSet = groundTruth.ToHashSet();

        var tp = resultIds.Intersect(truthSet).Count(); // True Positives
        var fp = resultIds.Except(truthSet).Count();    // False Positives
        var fn = truthSet.Except(resultIds).Count();    // False Negatives

        var precision = tp + fp > 0 ? (double)tp / (tp + fp) : 0.0;
        var recall = tp + fn > 0 ? (double)tp / (tp + fn) : 0.0;
        var f1 = precision + recall > 0 ? 2 * precision * recall / (precision + recall) : 0.0;

        // MRR 계산
        var mrr = 0.0;
        for (int i = 0; i < results.Count; i++)
        {
            if (truthSet.Contains(results[i].Chunk.Id))
            {
                mrr = 1.0 / (i + 1);
                break;
            }
        }

        return new QueryMetrics
        {
            Precision = precision,
            Recall = recall,
            F1Score = f1,
            MRR = mrr,
            NDCG = CalculateNDCG(results, truthSet)
        };
    }

    private static double CalculateNDCG(IReadOnlyList<HybridSearchResult> results, HashSet<string> groundTruth)
    {
        // 간단한 NDCG 계산
        double dcg = 0.0;
        double idcg = 0.0;

        for (int i = 0; i < Math.Min(results.Count, 10); i++)
        {
            var relevance = groundTruth.Contains(results[i].Chunk.Id) ? 1.0 : 0.0;
            dcg += relevance / Math.Log2(i + 2);
        }

        for (int i = 0; i < Math.Min(groundTruth.Count, 10); i++)
        {
            idcg += 1.0 / Math.Log2(i + 2);
        }

        return idcg > 0 ? dcg / idcg : 0.0;
    }

    #endregion

    /// <summary>
    /// ID로 청크 조회 (Small-to-Big 컨텍스트 확장용)
    /// </summary>
    public async Task<FluxIndex.Core.Domain.Entities.DocumentChunk?> GetChunkByIdAsync(string chunkId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(chunkId))
            return null;

        try
        {
            // VectorStore를 통해 청크 조회
            var chunks = await _vectorStore.GetChunksByIdsAsync(new[] { chunkId }, cancellationToken);
            return chunks.FirstOrDefault();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Information))
                LogHybridSearch1(_logger, ex, chunkId);
            return null;
        }
    }

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Information, Message = "Hybrid search started: {Query}")]
    private static partial void LogHybridSearch16(ILogger logger, string query);
    [LoggerMessage(Level = LogLevel.Information, Message = "DAT applied: Vector={VectorWeight:F2}, Sparse={SparseWeight:F2}, Fusion={Fusion}, Type={QueryType}")]
    private static partial void LogHybridSearch15(ILogger logger, double vectorWeight, double sparseWeight, FusionMethod fusion, FluxIndex.Core.Application.Interfaces.QueryType queryType);
    [LoggerMessage(Level = LogLevel.Information, Message = "Auto strategy selected: {Strategy}")]
    private static partial void LogHybridSearch14(ILogger logger, SearchStrategyType strategy);
    [LoggerMessage(Level = LogLevel.Information, Message = "Individual searches completed - vector: {VectorCount}, keyword: {SparseCount}")]
    private static partial void LogHybridSearch13(ILogger logger, int vectorCount, int sparseCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "Graph leg completed: {GraphCount} chunks")]
    private static partial void LogGraphLegResults(ILogger logger, int graphCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "Hybrid search completed: {ResultCount} results, {ElapsedMs}ms")]
    private static partial void LogHybridSearch12(ILogger logger, int resultCount, long elapsedMs);
    [LoggerMessage(Level = LogLevel.Error, Message = "Error during hybrid search: {Query}")]
    private static partial void LogHybridSearch11(ILogger logger, Exception exception, string query);
    [LoggerMessage(Level = LogLevel.Information, Message = "Batch hybrid search started: {QueryCount} queries")]
    private static partial void LogHybridSearch10(ILogger logger, int queryCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "Batch hybrid search completed: {QueryCount} queries processed")]
    private static partial void LogHybridSearch9(ILogger logger, int queryCount);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Search strategy recommended: {Query} -> {Strategy}")]
    private static partial void LogHybridSearch8(ILogger logger, string query, SearchStrategyType strategy);
    [LoggerMessage(Level = LogLevel.Information, Message = "Fusion performance evaluation started: {QueryCount} queries")]
    private static partial void LogHybridSearch7(ILogger logger, int queryCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "Fusion performance evaluation completed - P: {Precision:F3}, R: {Recall:F3}, F1: {F1:F3}")]
    private static partial void LogHybridSearch6(ILogger logger, double precision, double recall, double f1);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Vector search failed, returning empty results")]
    private static partial void LogHybridSearch5(ILogger logger, Exception exception);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Quantized two-stage search running: TopK={TopK}, CandidateMultiplier={Multiplier}")]
    private static partial void LogHybridSearch4(ILogger logger, int topK, int multiplier);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Quantized search failed, falling back to regular search")]
    private static partial void LogHybridSearch3(ILogger logger, Exception exception);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Keyword search failed, returning empty results")]
    private static partial void LogHybridSearch2(ILogger logger, Exception exception);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Chunk retrieval failed: {ChunkId}")]
    private static partial void LogHybridSearch1(ILogger logger, Exception exception, string chunkId);

    #endregion
}

#region Helper Classes

/// <summary>
/// 쿼리별 메트릭
/// </summary>
internal sealed class QueryMetrics
{
    public double Precision { get; init; }
    public double Recall { get; init; }
    public double F1Score { get; init; }
    public double MRR { get; init; }
    public double NDCG { get; init; }
}

#endregion
