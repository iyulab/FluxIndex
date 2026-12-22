using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace FluxIndex.Core.Tests.Services;

/// <summary>A small-to-big search answers with the hybrid search's hits, order and scores; expansion only adds context.</summary>
public class SmallToBigRankingTests
{
    private const string Query = "정책 변경 절차";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DocumentChunk Chunk(string id, string content, float score = 0f) =>
        new() { Id = id, DocumentId = "doc-" + id, Content = content, Score = score };

    /// <summary>The vector leg finds three chunks by meaning; the keyword leg finds the one that repeats the query's words.</summary>
    private static HybridSearchService Hybrid()
    {
        var vectors = Substitute.For<IVectorStore>();
        vectors.SearchAsync(Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<Dictionary<string, object>?>(), Arg.Any<CancellationToken>())
            .Returns([Chunk("meaning", "규정을 고치려면 위원회의 승인을 받는다.", 0.9f), Chunk("particle", "정책은 매년 검토한다.", 0.7f), Chunk("weakest", "회의실 예약 안내", 0.2f)]);
        var keyword = Substitute.For<IKeywordSearchService>();
        keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>())
            .Returns([new KeywordSearchResult { Chunk = Chunk("words", "정책 변경 절차 정책 변경 절차"), Score = 3 }]);
        var embedding = Substitute.For<IEmbeddingService>();
        embedding.GenerateQueryEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([1f, 0f]);
        return new HybridSearchService(vectors, keyword, embedding, NullLogger<HybridSearchService>.Instance);
    }

    private static SmallToBigRetriever SmallToBig(IHybridSearchService hybrid) =>
        new(hybrid, Substitute.For<IChunkHierarchyRepository>(), NullLogger<SmallToBigRetriever>.Instance);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public async Task Hits_order_and_scores_are_the_hybrid_searchs(int maxResults)
    {
        var hybrid = Hybrid();

        var direct = await hybrid.SearchAsync(Query, new HybridSearchOptions { MaxResults = maxResults }, Ct);
        var expanded = await SmallToBig(hybrid).SearchAsync(Query, new SmallToBigOptions { MaxResults = maxResults }, Ct);

        Assert.Equal(Math.Min(maxResults, 4), expanded.Count);
        Assert.Equal(direct.Results.Select(r => (r.Chunk.Id, r.FusedScore)), expanded.Select(r => (r.PrimaryChunk.Id, r.RelevanceScore)));
    }

    [Fact]
    public async Task A_hit_that_shares_no_word_with_the_query_is_kept_above_one_the_search_ranked_lower()
    {
        var ids = (await SmallToBig(Hybrid()).SearchAsync(Query, cancellationToken: Ct)).Select(r => r.PrimaryChunk.Id).ToList();

        Assert.Contains("meaning", ids);
        Assert.Contains("weakest", ids);
        Assert.True(ids.IndexOf("meaning") < ids.IndexOf("particle"));
    }

    [Fact]
    public async Task MinRelevanceScore_cuts_on_the_fused_score()
    {
        var retriever = SmallToBig(Hybrid());

        var all = await retriever.SearchAsync(Query, cancellationToken: Ct);
        var cut = await retriever.SearchAsync(Query, new SmallToBigOptions { MinRelevanceScore = all[1].RelevanceScore }, Ct);

        Assert.Equal(all.Where(r => r.RelevanceScore >= all[1].RelevanceScore).Select(r => r.PrimaryChunk.Id), cut.Select(r => r.PrimaryChunk.Id));
        Assert.True(cut.Count < all.Count);
    }
}
