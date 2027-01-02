using System;
using System.Collections.Generic;

namespace FluxIndex.SDK;

/// <summary>
/// 검색 응답 모델
/// </summary>
public class SearchResponse
{
    public string Query { get; set; } = string.Empty;
    public List<SearchResult> Results { get; set; } = new();
    public int TotalResults { get; set; }
    public TimeSpan SearchTime { get; set; }
    public Dictionary<string, object> Metadata { get; set; } = new();

    /// <summary>
    /// What each leg of a hybrid search did: completed, failed, not available or searching an empty index, and how many
    /// candidates it found. Empty for a vector-only search, whose failure is an exception. Before you read few results as
    /// "nothing else matches", check <see cref="IsDegraded"/> and a keyword leg that reports
    /// <see cref="Core.Domain.Models.HybridLegStatus.IndexEmpty"/>.
    /// </summary>
    public IReadOnlyList<Core.Domain.Models.HybridLegReport> Legs { get; set; } = [];

    /// <summary>True when a leg failed and <see cref="Results"/> come from the legs that were left.</summary>
    public bool IsDegraded => Legs.Any(leg => leg.Status == Core.Domain.Models.HybridLegStatus.Failed);
}

/// <summary>
/// 검색 결과 항목
/// </summary>
public class SearchResult
{
    public string Id { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public float Score { get; set; }
    public float? VectorScore { get; set; }
    public float? KeywordScore { get; set; }

    /// <summary>
    /// The score retrieval gave this result before a reranker replaced <see cref="Score"/>. Null when the
    /// search was not reranked.
    /// </summary>
    public float? RetrievalScore { get; set; }
    public Dictionary<string, object> Metadata { get; set; } = new();
    public Dictionary<string, object> Highlights { get; set; } = new();
    public int ChunkIndex { get; set; }
}

/// <summary>
/// 검색 옵션
/// </summary>
public class SearchOptions
{
    public int TopK { get; set; } = 10;
    public float MinSimilarity { get; set; }
    /// <summary>
    /// 읽히지 않는다 — <see cref="SearchResult"/> 에는 임베딩을 실을 필드가 없어 이 스위치가 바꿀 출력이 없다.
    /// 결과에 벡터가 필요하면 저장소(<c>IVectorStore</c>)에서 청크를 직접 읽는다.
    /// </summary>
    public bool IncludeVectors { get; set; }
    /// <summary>
    /// Metadata conditions every result must meet, applied on the vector and the keyword leg alike. A scalar value matches
    /// that value; a collection matches any of its elements (<c>["tag"] = new[] { "a", "b" }</c>); the key
    /// <see cref="Core.Application.Interfaces.FilterKeys.DocumentId"/> scopes to documents. A value of another shape (an
    /// object, a nested or empty collection) throws <see cref="ArgumentException"/> when the search starts.
    /// </summary>
    public Dictionary<string, object> MetadataFilters { get; set; } = new();

    /// <summary>
    /// GraphRAG 검색 요청.
    /// <see cref="Retriever.SearchAsync(string, SearchOptions?, CancellationToken)"/> 는 그래프 검색을 수행하지 않는다 —
    /// 그래프 질의는 조회 대상 청크로 만든 인덱스가 필요해 자유 텍스트 검색 한 번으로는 성립하지 않는다.
    /// - null / false (기본값): 그래프 검색 없음. 서비스가 등록돼 있어도 자동 활성화되지 않는다.
    /// - true: 예외 — 서비스 미등록이면 <see cref="InvalidOperationException"/>, 등록돼 있으면
    ///   <see cref="NotSupportedException"/>(<c>IGraphRAGService.BuildIndexAsync</c>/<c>LoadIndexAsync</c> 뒤
    ///   <c>QueryAsync</c> 를 직접 호출하라는 안내). 요청을 조용히 버리지 않기 위한 동작이다.
    /// 그래프 질의 옵션(<c>GraphRAGQueryOptions</c>)도 이 검색이 아니라 <c>IGraphRAGService.QueryAsync</c> 에 넘긴다.
    /// </summary>
    public bool? UseGraphRAG { get; set; }

    /// <summary>
    /// 하이브리드 검색 활성화 (Vector + Keyword).
    /// - null (기본값): IHybridSearchService가 등록되어 있으면 자동 활성화
    /// - true: 강제 활성화 (서비스 미등록 시 오류)
    /// - false: 강제 비활성화
    /// </summary>
    public bool? UseHybridSearch { get; set; }

    /// <summary>
    /// Reorders the retrieved candidates with the registered <c>IReranker</c> and returns its top
    /// <see cref="TopK"/>. Off by default: a registered reranker does nothing until a search asks for it.
    /// True with no <c>IReranker</c> registered throws <see cref="InvalidOperationException"/> rather than
    /// returning results that were silently not reranked.
    /// </summary>
    public bool UseReranker { get; set; }

    /// <summary>
    /// How many candidates retrieval fetches for the reranker to order. Null uses three times
    /// <see cref="TopK"/>. A reranker only reorders what it is given, so fetching <see cref="TopK"/>
    /// would leave it nothing to promote. Read only when <see cref="UseReranker"/> is set.
    /// </summary>
    public int? RerankCandidateCount { get; set; }

    /// <summary>
    /// Cuts each candidate to this many characters before the reranker sees it. Null (the default) sends the whole chunk
    /// and leaves the limit to the reranker's model. Read only when <see cref="UseReranker"/> is set.
    /// </summary>
    public int? RerankMaxContentLength { get; set; }

    /// <summary>
    /// Gives the reranker the headings a chunk sits under (<c>heading_path</c> in its metadata) before the chunk's text. On by default;
    /// the returned content is unchanged. Read only when <see cref="UseReranker"/> is set.
    /// </summary>
    public bool RerankIncludeHeadings { get; set; } = true;

    /// <summary>
    /// Weight of the vector leg when the search runs hybrid. Unset: the hybrid search service chooses it per query.
    /// </summary>
    public float? VectorWeight { get; set; }

    /// <summary>
    /// Weight of the keyword leg when the search runs hybrid. Unset: the hybrid search service chooses it per query.
    /// </summary>
    public float? KeywordWeight { get; set; }

    /// <summary>
    /// How a hybrid search fuses the vector and keyword legs. Unset: the hybrid search service chooses it per query.
    /// </summary>
    public Core.Domain.Models.FusionMethod? FusionMethod { get; set; }

    /// <summary>
    /// The <c>k</c> constant of reciprocal rank fusion. Unset keeps the service default (60).
    /// </summary>
    public double? RrfK { get; set; }

    /// <summary>
    /// How many candidates each leg of a hybrid search brings to the fusion, whatever <see cref="TopK"/> asks for. Unset
    /// keeps the service default (100). Up to this many results, a higher <see cref="TopK"/> keeps the order of the ones
    /// above; past it the legs widen with <see cref="TopK"/> and the order can change.
    /// </summary>
    public int? HybridCandidateCount { get; set; }

    /// <summary>
    /// How far down a leg's own hits may fall in a hybrid search's list: the leg's hit of rank r stands at position r times
    /// this at the latest. Unset keeps the service default (5); 0 orders by the fused score alone. With <see cref="TopK"/>
    /// below this value that position lies past the end of the list, so for fewer than five results lower this to
    /// <see cref="TopK"/> or less. See
    /// <see cref="Core.Domain.Models.HybridSearchOptions.KeepLegHitsWithin"/>.
    /// </summary>
    public int? KeepLegHitsWithin { get; set; }

    /// <summary>
    /// What a hybrid search does when one of its legs fails: answer from the other and report it in
    /// <see cref="SearchResponse.Legs"/> (the default), or throw
    /// <see cref="Core.Domain.Models.HybridSearchLegException"/>. When no leg that carries weight is left it throws either way.
    /// </summary>
    public Core.Domain.Models.LegFailureMode LegFailure { get; set; }
}
