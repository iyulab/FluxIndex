using FluxIndex.Core.Domain.Entities;

namespace FluxIndex.Core.Domain.Models;

/// <summary>
/// 하이브리드 검색 결과
/// </summary>
public record HybridSearchResult
{
    /// <summary>
    /// 문서 청크
    /// </summary>
    public DocumentChunk Chunk { get; init; } = new();

    /// <summary>
    /// 최종 융합 점수. A row that <see cref="HybridSearchOptions.KeepLegHitsWithin"/> moved up reports the score of the best row
    /// it now stands before.
    /// </summary>
    public double FusedScore { get; init; }

    /// <summary>
    /// 벡터 검색 점수
    /// </summary>
    public double VectorScore { get; init; }

    /// <summary>
    /// BM25 키워드 점수
    /// </summary>
    public double SparseScore { get; init; }

    /// <summary>
    /// 벡터 검색 순위
    /// </summary>
    public int VectorRank { get; init; }

    /// <summary>
    /// 키워드 검색 순위
    /// </summary>
    public int SparseRank { get; init; }

    /// <summary>
    /// The graph leg's score for this row (<see cref="GraphChunkHit.Score"/>): the sum of the weights of the query's entities
    /// and their neighbours this chunk mentions. 0 when the graph leg did not find the row or was off.
    /// </summary>
    public double GraphScore { get; init; }

    /// <summary>
    /// The row's 1-based rank in the graph leg; <see cref="int.MaxValue"/> when the graph leg did not find it or was off.
    /// </summary>
    public int GraphRank { get; init; } = int.MaxValue;

    /// <summary>
    /// What the caller's document prior (<see cref="HybridSearchOptions.DocumentPriors"/>) added to <see cref="FusedScore"/>
    /// for this row: negative when it pushed the row down, 0 when the row's document had no prior. The fused score before
    /// the prior is <c>FusedScore - PriorContribution</c>.
    /// </summary>
    public double PriorContribution { get; init; }

    /// <summary>
    /// 최종 융합 순위
    /// </summary>
    public int FusedRank { get; init; }

    /// <summary>
    /// The fusion that actually produced <see cref="FusedScore"/>: method, effective weights, and whether the caller
    /// chose them or the service filled them in. Assert on this, not on the options object you passed — the options
    /// say what you asked for, this says what ran.
    /// </summary>
    public AppliedFusion Fusion { get; init; } = AppliedFusion.Unspecified;

    /// <summary>
    /// 매칭된 키워드
    /// </summary>
    public IReadOnlyList<string> MatchedTerms { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 검색 소스 (Vector, Sparse, Both)
    /// </summary>
    public SearchSource Source { get; init; }

    /// <summary>
    /// 융합 메타데이터
    /// </summary>
    public Dictionary<string, object> FusionMetadata { get; init; } = new();

    /// <summary>
    /// Confidence score for the result (0.0 - 1.0)
    /// Higher values indicate more reliable results based on multiple signals
    /// </summary>
    public double Confidence { get; init; }

    /// <summary>
    /// Indicates whether this result is considered highly reliable
    /// Based on confidence threshold and source diversity
    /// </summary>
    public bool IsHighConfidence => Confidence >= 0.7 && (Source & SearchSource.Both) == SearchSource.Both;
}

/// <summary>
/// What a hybrid search answered: the fused rows, the fusion that ran and what each leg did. A leg that failed is reported
/// here (<see cref="Legs"/>) even when no row is left to say so.
/// </summary>
public sealed record HybridSearchResponse
{
    /// <summary>The fused rows, best first.</summary>
    public IReadOnlyList<HybridSearchResult> Results { get; init; } = [];

    /// <summary>
    /// One report per leg: vector, keyword and - when <see cref="HybridSearchOptions.GraphOptions"/> is set - graph. Empty
    /// for a blank query, which runs none.
    /// </summary>
    public IReadOnlyList<HybridLegReport> Legs { get; init; } = [];

    /// <summary>The fusion that ran, also when it returned no row. Null for a blank query.</summary>
    public AppliedFusion? Fusion { get; init; }

    /// <summary>True when a leg failed, so <see cref="Results"/> come from fewer legs than the search asked for.</summary>
    public bool IsDegraded => Legs.Any(leg => leg.Status == HybridLegStatus.Failed);
}

/// <summary>
/// 배치 하이브리드 검색 결과
/// </summary>
public class BatchHybridSearchResult
{
    /// <summary>
    /// 쿼리
    /// </summary>
    public string Query { get; init; } = string.Empty;

    /// <summary>
    /// 검색 결과 목록
    /// </summary>
    public IReadOnlyList<HybridSearchResult> Results { get; init; } = Array.Empty<HybridSearchResult>();

    /// <summary>What each leg did for this query (<see cref="HybridSearchResponse.Legs"/>).</summary>
    public IReadOnlyList<HybridLegReport> Legs { get; init; } = [];

    /// <summary>
    /// 검색 실행 시간 (밀리초)
    /// </summary>
    public double SearchTimeMs { get; init; }

    /// <summary>
    /// 사용된 검색 전략
    /// </summary>
    public HybridSearchStrategy Strategy { get; init; } = new();
}

/// <summary>
/// 하이브리드 검색 옵션
/// </summary>
public record HybridSearchOptions
{
    /// <summary>
    /// 최대 결과 수
    /// </summary>
    public int MaxResults { get; set; } = 10;

    /// <summary>
    /// How many candidates each leg brings to the fusion, whatever <see cref="MaxResults"/> asks for. Default 100. A leg
    /// brings more when its own <c>MaxResults</c> or <see cref="MaxResults"/> is higher.
    /// </summary>
    /// <remarks>
    /// The candidates decide the ranking, not only its length: relative score fusion scales each leg's scores between the
    /// lowest and the highest candidate, and a row counts for both legs only when both brought it. So up to this many
    /// results, asking for more of them keeps the order of the ones above. A lower value makes the legs cheaper and the
    /// ranking worse. The deeper the legs, the closer together their upper scores lie after that scaling, and the less a hit
    /// that only one leg brought is worth beside rows both brought; <see cref="KeepLegHitsWithin"/> bounds that.
    /// </remarks>
    public int CandidateCount { get; set; } = 100;

    /// <summary>
    /// How far down a text leg's own hits may fall in the fused list: the leg's hit of rank r stands at position
    /// <c>KeepLegHitsWithin × r</c> at the latest, so each leg's first hit is among the first five, its second among the first
    /// ten. Default 5; 0 orders by the fused score alone. A negative value throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Where rows read alike (table rows, records, part numbers) the vector leg cannot tell them apart, and the keyword leg's
    /// exact match, missing from the vector leg, would sink under rows that both legs hold.
    /// </para>
    /// <para>
    /// With <see cref="MaxResults"/> below this value the promised position lies past the end of the list, and a leg's first
    /// hit can be missing from it. To ask for fewer results, lower this to their number or less. It is not lowered by itself:
    /// the order of the first results does not depend on how many are asked for. A single result cannot hold the first hit of
    /// both legs, whatever the value.
    /// </para>
    /// <para>
    /// A row moved up reports the <see cref="HybridSearchResult.FusedScore"/> of the best row it now stands before. It does not
    /// apply to a leg of weight 0, to a row a negative <see cref="DocumentPriors"/> value pushed down, to a row under
    /// <see cref="MinFusedScore"/>, to the graph leg, or to Product and HarmonicMean, which keep only rows both legs found.
    /// </para>
    /// </remarks>
    public int KeepLegHitsWithin { get; set; } = Application.Services.HybridFusion.DefaultKeepLegHitsWithin;

    /// <summary>
    /// How the two legs are fused. Null (the default) lets the service choose per query — Dynamic Alpha Tuning when
    /// <see cref="EnableDynamicAlphaTuning"/> is on, otherwise its query heuristic. A value you set is used as is;
    /// the service never replaces it.
    /// </summary>
    public FusionMethod? FusionMethod { get; set; }

    /// <summary>
    /// RRF k 매개변수
    /// </summary>
    public double RrfK { get; set; } = 60.0;

    /// <summary>
    /// Weight of the vector leg (0.0 - 1.0). Null (the default) lets the service choose per query, like
    /// <see cref="FusionMethod"/>; a value you set is used as is. Set it together with <see cref="SparseWeight"/> —
    /// each is filled independently, so setting one leaves the other to the service.
    /// </summary>
    public double? VectorWeight { get; set; }

    /// <summary>
    /// Weight of the keyword leg (0.0 - 1.0). Null (the default) lets the service choose per query; a value you set
    /// is used as is.
    /// </summary>
    public double? SparseWeight { get; set; }

    /// <summary>
    /// Metadata conditions applied to <b>both</b> legs of the search.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A scope belongs to the query, not to a retrieval strategy, so it is declared once here rather
    /// than per leg. Filtering only one leg does not narrow a hybrid result — it fuses a scoped list
    /// with an unscoped one, and the unscoped leg's rows survive into the output. Requiring the
    /// caller to remember two places is a defect waiting to happen; this is the place.
    /// </para>
    /// <para>
    /// A leg that carries its own non-empty filter keeps it, so an advanced caller can still differ
    /// per leg deliberately. Empty (the default) means "no query-level scope", which leaves the
    /// per-leg options exactly as they behaved before.
    /// </para>
    /// </remarks>
    public Dictionary<string, object> Filters { get; set; } = new();

    /// <summary>
    /// 벡터 검색 옵션
    /// </summary>
    public VectorSearchOptions VectorOptions { get; set; } = new();

    /// <summary>
    /// 키워드 검색 옵션
    /// </summary>
    public SparseSearchOptions SparseOptions { get; set; } = new();

    /// <summary>
    /// The metadata conditions that actually apply to the vector leg: its own filter when set,
    /// otherwise the query-level one.
    /// </summary>
    public IReadOnlyDictionary<string, object> EffectiveVectorFilters =>
        VectorOptions.Filters is { Count: > 0 } ? VectorOptions.Filters : Filters;

    /// <summary>
    /// The metadata conditions that actually apply to the keyword leg: its own filter when set,
    /// otherwise the query-level one.
    /// </summary>
    public IReadOnlyDictionary<string, object> EffectiveSparseFilters =>
        SparseOptions.Filters is { Count: > 0 } ? SparseOptions.Filters : Filters;

    /// <summary>
    /// A third leg through the persisted entity graph (<see cref="Application.Interfaces.IGraphChunkRetriever"/>): chunks the
    /// graph connects to the entities the query names, fused with the vector and keyword legs. Null (the default) leaves the
    /// graph out and the search exactly as without it. Needs an <see cref="Application.Interfaces.IGraphChunkRetriever"/>
    /// (registered with any graph store); asked for without one, the search throws <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <remarks>
    /// The graph leg widens recall, so it fuses only with methods that keep a row any leg found: RRF, WeightedSum,
    /// RelativeScoreFusion and Maximum. Setting <see cref="FusionMethod"/> to Product or HarmonicMean (which keep only rows
    /// both text legs found) together with this throws <see cref="ArgumentException"/>; when the service chooses the method,
    /// it chooses RRF instead of either of them.
    /// </remarks>
    public GraphLegOptions? GraphOptions { get; set; }

    /// <summary>
    /// The metadata conditions that actually apply to the graph leg: its own filter when set, otherwise the query-level one.
    /// </summary>
    public IReadOnlyDictionary<string, object> EffectiveGraphFilters =>
        GraphOptions?.Filters is { Count: > 0 } own ? own : Filters;

    /// <summary>
    /// The text the keyword leg searches for when it should differ from the query: the exact term next to a question in
    /// natural language. Null or blank (the default) searches the query itself. The vector and graph legs and the per-query
    /// choice of fusion read the query.
    /// </summary>
    public string? KeywordQuery { get; set; }

    /// <summary>
    /// 최소 융합 점수
    /// </summary>
    public double MinFusedScore { get; set; }

    /// <summary>
    /// A signed adjustment per document, keyed by the chunk's <c>DocumentId</c> (the field the <c>document_id</c> filter key
    /// reads): the caller's own signal about a document — feedback, freshness, a pin — whose meaning the library does not
    /// know. Each value is a finite number in [-1, 1]; anything else throws <see cref="ArgumentOutOfRangeException"/>. Null
    /// (the default) changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A prior is not added raw: every row of the document gets <c>PriorWeight × prior × unit</c>, where <c>unit</c> is what
    /// a leg's first-ranked hit is worth under the fusion method that ran — <c>1 / (RrfK + 1)</c> for RRF, 1 for the
    /// normalised methods. So +1 means "worth one leg's top hit" whichever method runs. It is added after fusion and before
    /// <see cref="MinFusedScore"/> and the <see cref="MaxResults"/> cut, so a negative prior frees the slot rather than only
    /// moving the row down.
    /// </para>
    /// <para>
    /// A document with a positive prior and no chunk among the legs' candidates is pulled in: the vector leg is searched
    /// once more with the same query and the same scope (<see cref="EffectiveVectorFilters"/>, narrowed to those documents),
    /// and the best chunk of each is merged into the leg by its real similarity — so a scope always holds and the document
    /// competes with its own relevance. At most <see cref="MaxResults"/> documents are pulled, largest prior first. The
    /// keyword leg is not widened. Each hit reports what was added in <see cref="HybridSearchResult.PriorContribution"/>.
    /// Applied by <see cref="Application.Interfaces.IHybridSearchService.SearchAsync"/>.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<string, double>? DocumentPriors { get; set; }

    /// <summary>
    /// Scales every <see cref="DocumentPriors"/> value; 1 (the default) means a prior of +1 is worth one leg's top hit.
    /// Must be finite and not negative, or the search throws <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    public double PriorWeight { get; set; } = 1.0;

    /// <summary>
    /// Time limit for the whole search in milliseconds — fusion selection, both legs and fusion. A search that does not
    /// finish within it throws <see cref="TimeoutException"/>; it does not return the partial or empty result of a
    /// leg that was cut off. Zero or less (the default) sets no limit. Cancelling the caller's token still surfaces as
    /// <see cref="OperationCanceledException"/>. A batch search applies it to each query, not to the batch.
    /// </summary>
    public int TimeoutMs { get; set; }

    /// <summary>
    /// What a search does when one of its legs fails. The default, <see cref="LegFailureMode.Degrade"/>, answers from the
    /// other legs and reports the failure in <see cref="HybridSearchResponse.Legs"/>; <see cref="LegFailureMode.Throw"/>
    /// throws <see cref="HybridSearchLegException"/>.
    /// </summary>
    /// <remarks>
    /// Whatever the mode, the search throws when no leg that carries weight is left to answer: that is an outage, not an
    /// empty result. An <see cref="ArgumentException"/> from a leg (a malformed filter, a vector of the wrong dimension) is
    /// the caller's error and always reaches the caller as is.
    /// </remarks>
    public LegFailureMode LegFailure { get; set; }

    /// <summary>
    /// 양자화 검색 사용 여부 (Two-Stage 검색)
    /// </summary>
    public bool UseQuantizedSearch { get; set; }

    /// <summary>
    /// 양자화 검색 후보 배수 (리랭킹 시 원본 결과 대비 후보 수 배율)
    /// </summary>
    public int QuantizedCandidateMultiplier { get; set; } = 3;

    /// <summary>
    /// 양자화 검색 최소 점수 임계값
    /// </summary>
    public float QuantizedMinScore { get; set; }

    /// <summary>
    /// Dynamic Alpha Tuning (DAT) 활성화 여부.
    /// 활성화 시 쿼리 유형에 따라 융합 방법·가중치 중 <b>지정하지 않은 값</b>을 결정합니다(지정한 값은 그대로).
    /// 연구 결과 6.6% 검색 품질 향상이 확인되었습니다.
    /// </summary>
    public bool EnableDynamicAlphaTuning { get; set; }
}

/// <summary>
/// How a hybrid search would weigh its two legs for a query: the strategy, fusion method and weights a hybrid search
/// service applies when the caller leaves fusion unset (<see cref="FusionSelection.QueryHeuristic"/> or
/// <see cref="FusionSelection.ServiceDefault"/>). Not the adaptive search's retrieval strategy
/// (<c>FluxIndex.Core.Application.Interfaces.SearchStrategy</c>).
/// </summary>
public class HybridSearchStrategy
{
    /// <summary>
    /// 전략 유형
    /// </summary>
    public SearchStrategyType Type { get; init; }

    /// <summary>
    /// 추천 융합 방법
    /// </summary>
    public FusionMethod RecommendedFusion { get; init; }

    /// <summary>
    /// 추천 가중치
    /// </summary>
    public (double VectorWeight, double SparseWeight) RecommendedWeights { get; init; }

    /// <summary>
    /// 전략 신뢰도 (0.0 - 1.0)
    /// </summary>
    public double Confidence { get; init; }

    /// <summary>
    /// 전략 근거
    /// </summary>
    public string Reasoning { get; init; } = string.Empty;

    /// <summary>
    /// 쿼리 특성 분석
    /// </summary>
    public QueryCharacteristics QueryCharacteristics { get; init; } = new();
}

/// <summary>
/// 융합 성능 메트릭
/// </summary>
public class FusionPerformanceMetrics
{
    /// <summary>
    /// 전체 정밀도 (Precision)
    /// </summary>
    public double Precision { get; init; }

    /// <summary>
    /// 전체 재현율 (Recall)
    /// </summary>
    public double Recall { get; init; }

    /// <summary>
    /// F1 점수
    /// </summary>
    public double F1Score { get; init; }

    /// <summary>
    /// Mean Reciprocal Rank (MRR)
    /// </summary>
    public double MRR { get; init; }

    /// <summary>
    /// NDCG@K
    /// </summary>
    public double NDCG { get; init; }

    /// <summary>
    /// 융합 방법별 성능
    /// </summary>
    public Dictionary<FusionMethod, double> FusionMethodPerformance { get; init; } = new();

    /// <summary>
    /// 평균 검색 시간 (밀리초)
    /// </summary>
    public double AverageSearchTimeMs { get; init; }

    /// <summary>
    /// 벡터 vs 키워드 기여도
    /// </summary>
    public (double VectorContribution, double SparseContribution) ContributionRatio { get; init; }
}

/// <summary>
/// What the hybrid search's query heuristic reads from a query to choose its strategy and fusion — and nothing else.
/// Query classification (type, complexity, intent) is <c>IQueryComplexityAnalyzer</c>'s.
/// </summary>
public class QueryCharacteristics
{
    /// <summary>
    /// 쿼리 길이 (토큰 수) — picks the strategy (≤ 2 sparse first, ≤ 5 balanced, longer vector first).
    /// </summary>
    public int Length { get; init; }

    /// <summary>
    /// 전문 용어 포함 여부 — picks weighted-sum fusion instead of RRF.
    /// </summary>
    public bool ContainsTechnicalTerms { get; init; }

    /// <summary>
    /// Whether the query holds Korean, Japanese or Chinese text — picks the vector-first strategy whatever
    /// <see cref="Length"/> says. Whitespace tokens undercount such a query (Korean attaches particles to words; Chinese and
    /// Japanese use no spaces), and the keyword leg reads it as character bigrams, a weaker relevance signal than
    /// word-level BM25: on Korean MIRACL every keyword weight above 0.2 lost to vector-first fusion, including for queries of
    /// one or two words (two Korean words are a whole question).
    /// </summary>
    public bool ContainsCjk { get; init; }
}

/// <summary>
/// The fusion a hybrid search actually applied — reported on every <see cref="HybridSearchResult"/>.
/// </summary>
/// <param name="Method">The fusion method that ran.</param>
/// <param name="VectorWeight">The effective vector-leg weight.</param>
/// <param name="SparseWeight">The effective keyword-leg weight.</param>
/// <param name="RrfK">The reciprocal-rank constant in effect (read only by <see cref="FusionMethod.RRF"/>).</param>
/// <param name="SelectedBy">Who chose the values that were not set on the options.</param>
/// <param name="GraphWeight">The graph leg's weight (<see cref="GraphLegOptions.Weight"/>); 0 when the graph leg was off.</param>
public sealed record AppliedFusion(
    FusionMethod Method,
    double VectorWeight,
    double SparseWeight,
    double RrfK,
    FusionSelection SelectedBy,
    double GraphWeight = 0)
{
    /// <summary>
    /// Placeholder for a result built outside a hybrid search service.
    /// </summary>
    public static AppliedFusion Unspecified { get; } =
        new(FusionMethod.RelativeScoreFusion, 0, 0, 0, FusionSelection.Unspecified);
}

/// <summary>
/// Who chose the fusion values a hybrid search applied.
/// </summary>
public enum FusionSelection
{
    /// <summary>Not produced by a hybrid search service.</summary>
    Unspecified = 0,

    /// <summary>The caller set the method and both weights; the service chose nothing.</summary>
    Caller = 1,

    /// <summary>Dynamic Alpha Tuning filled the values the caller left unset.</summary>
    DynamicAlphaTuning = 2,

    /// <summary>The service's per-query heuristic filled the values the caller left unset.</summary>
    QueryHeuristic = 3,

    /// <summary>The service's fixed defaults filled the values the caller left unset.</summary>
    ServiceDefault = 4,
}

/// <summary>
/// 융합 방법
/// </summary>
public enum FusionMethod
{
    /// <summary>
    /// Reciprocal Rank Fusion - 순위 기반 융합, 점수 크기 무시
    /// </summary>
    RRF,

    /// <summary>
    /// 가중 선형 조합 - 정규화된 점수의 가중 합
    /// </summary>
    WeightedSum,

    /// <summary>
    /// 곱셈 융합 - 양쪽 모두에서 매칭된 결과만 유지 (기하 평균)
    /// </summary>
    Product,

    /// <summary>
    /// 최대값 융합 - 각 결과의 최대 점수 선택
    /// </summary>
    Maximum,

    /// <summary>
    /// 조화 평균 - 양쪽 모두에서 매칭된 결과의 조화 평균
    /// </summary>
    HarmonicMean,

    /// <summary>
    /// Relative Score Fusion (기본값, 권장)
    /// 점수 크기 정보를 보존하여 리랭킹 성능 향상.
    /// 각 검색기 내에서 점수를 min-max 정규화 후 융합.
    /// </summary>
    RelativeScoreFusion,

    /// <summary>
    /// 학습된 융합 (향후 확장)
    /// </summary>
    Learned
}

/// <summary>
/// Which legs of a hybrid search found a row. A flags value: a row the vector and keyword legs both found is
/// <see cref="Both"/>; one the graph leg also found is <c>Both | Graph</c>. Test a leg with
/// <c>source.HasFlag(SearchSource.Vector)</c>, not with <c>==</c>, when the graph leg can be on.
/// </summary>
/// <remarks>The values are explicit and stable; before the graph leg (0.97.0) they were Vector = 0, Sparse = 1, Both = 2.</remarks>
[Flags]
public enum SearchSource
{
    /// <summary>No leg (a result built outside a hybrid search).</summary>
    None = 0,

    /// <summary>The vector leg.</summary>
    Vector = 1,

    /// <summary>The keyword leg.</summary>
    Sparse = 2,

    /// <summary>The vector and keyword legs.</summary>
    Both = Vector | Sparse,

    /// <summary>The graph leg (<see cref="HybridSearchOptions.GraphOptions"/>).</summary>
    Graph = 4,
}

/// <summary>
/// 검색 전략 유형
/// </summary>
public enum SearchStrategyType
{
    /// <summary>
    /// 벡터 우선
    /// </summary>
    VectorFirst,

    /// <summary>
    /// 키워드 우선
    /// </summary>
    SparseFirst,

    /// <summary>
    /// 균형 융합
    /// </summary>
    Balanced,

    /// <summary>
    /// 적응형
    /// </summary>
    Adaptive
}

