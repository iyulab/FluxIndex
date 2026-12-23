using System.Text.Json;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace FluxIndex.Core.Tests.Services;

/// <summary>
/// A leg that fails used to become an empty list: the answer looked like a search that found less. It is reported on the
/// response, can be made to throw, and is never read as «nothing matches» when no other leg answers.
/// </summary>
public class HybridLegReportTests
{
    private readonly IVectorStore _vectorStore = Substitute.For<IVectorStore>();
    private readonly IKeywordSearchService _keyword = Substitute.For<IKeywordSearchService>();
    private readonly IEmbeddingService _embedding = Substitute.For<IEmbeddingService>();

    public HybridLegReportTests()
    {
        _embedding.GenerateQueryEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([1f, 0f]);
        _vectorStore.SearchAsync(Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<Dictionary<string, object>?>(), Arg.Any<CancellationToken>())
            .Returns([Chunk("v1", 0.9f), Chunk("v2", 0.8f), Chunk("v3", 0.7f)]);
        _keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>())
            .Returns([new KeywordSearchResult { Chunk = Chunk("k1"), Score = 3 }, new KeywordSearchResult { Chunk = Chunk("k2"), Score = 2 }]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DocumentChunk Chunk(string id, float? score = null) => new() { Id = id, DocumentId = "doc-" + id, Content = id, Score = score };

    private HybridSearchService Service() => new(_vectorStore, _keyword, _embedding, NullLogger<HybridSearchService>.Instance);

    private void FailKeyword() => _keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>())
        .ThrowsAsync(new InvalidOperationException("index offline"));

    private void FailEmbedding() => _embedding.GenerateQueryEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
        .ThrowsAsync(new HttpRequestException("embedding server down"));

    private static HybridSearchOptions Rrf(double vector = 0.5, double keyword = 0.5) => new()
    {
        FusionMethod = FusionMethod.RRF, VectorWeight = vector, SparseWeight = keyword,
    };

    [Fact]
    public async Task A_search_whose_legs_both_ran_reports_their_counts()
    {
        var response = await Service().SearchAsync("q", Rrf(), Ct);

        Assert.False(response.IsDegraded);
        Assert.Equal(
            [new(HybridLeg.Vector, HybridLegStatus.Completed, 3), new(HybridLeg.Keyword, HybridLegStatus.Completed, 2)],
            response.Legs);
        Assert.Equal(FusionMethod.RRF, response.Fusion!.Method);
        Assert.Equal(5, response.Results.Count);
    }

    private void EmptyKeyword(bool indexIsEmpty)
    {
        _keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>()).Returns([]);
        _keyword.IsEmptyAsync(Arg.Any<CancellationToken>()).Returns(indexIsEmpty);
    }

    [Theory]
    [InlineData(true, HybridLegStatus.IndexEmpty)]
    [InlineData(false, HybridLegStatus.Completed)]
    public async Task No_keyword_row_says_whether_the_index_held_anything(bool indexIsEmpty, HybridLegStatus expected)
    {
        EmptyKeyword(indexIsEmpty);

        var response = await Service().SearchAsync("q", Rrf(), Ct);

        Assert.Equal(new(HybridLeg.Keyword, expected, 0), response.Legs[1]);
        Assert.False(response.IsDegraded);
        Assert.Equal(3, response.Results.Count);
    }

    [Fact]
    public async Task An_empty_index_is_not_an_answer_when_the_vector_leg_failed()
    {
        FailEmbedding();
        EmptyKeyword(indexIsEmpty: true);

        await Assert.ThrowsAsync<HybridSearchLegException>(() => Service().SearchAsync("q", Rrf(), Ct));
    }

    [Fact]
    public async Task The_index_is_asked_whether_it_is_empty_only_when_no_row_came()
    {
        await Service().SearchAsync("q", Rrf(), Ct);

        await _keyword.DidNotReceive().IsEmptyAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("exact term", "exact term")]
    [InlineData(" ", "a question")]
    [InlineData(null, "a question")]
    public async Task KeywordQuery_is_what_the_keyword_leg_searches(string? keywordQuery, string searched)
    {
        var options = Rrf();
        options.KeywordQuery = keywordQuery;

        await Service().SearchAsync("a question", options, Ct);

        await _keyword.Received(1).SearchAsync(searched, Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>());
        await _embedding.Received(1).GenerateQueryEmbeddingAsync("a question", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_keyword_leg_is_reported_beside_the_vector_rows()
    {
        FailKeyword();

        var response = await Service().SearchAsync("q", Rrf(), Ct);

        Assert.Equal(["v1", "v2", "v3"], response.Results.Select(r => r.Chunk.Id));
        Assert.True(response.IsDegraded);
        var failed = Assert.Single(response.Legs, l => l.Status == HybridLegStatus.Failed);
        Assert.Equal((HybridLeg.Keyword, 0), (failed.Leg, failed.Count));
        Assert.Equal("index offline", failed.Exception!.Message);
    }

    [Fact]
    public async Task A_failed_query_embedding_is_reported_as_the_vector_leg()
    {
        FailEmbedding();

        var response = await Service().SearchAsync("q", Rrf(), Ct);

        Assert.Equal(["k1", "k2"], response.Results.Select(r => r.Chunk.Id));
        Assert.IsType<HttpRequestException>(Assert.Single(response.Legs, l => l.Leg == HybridLeg.Vector).Exception);
    }

    [Fact]
    public async Task Throw_mode_throws_and_names_the_leg()
    {
        FailKeyword();
        var options = Rrf();
        options.LegFailure = LegFailureMode.Throw;

        var ex = await Assert.ThrowsAsync<HybridSearchLegException>(() => Service().SearchAsync("q", options, Ct));

        Assert.Contains("Keyword (InvalidOperationException: index offline)", ex.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal(2, ex.Legs.Count);
    }

    [Fact]
    public async Task Throw_mode_changes_nothing_when_no_leg_fails()
    {
        var options = Rrf();
        options.LegFailure = LegFailureMode.Throw;

        Assert.Equal(5, (await Service().SearchAsync("q", options, Ct)).Results.Count);
    }

    [Fact]
    public async Task Both_legs_down_is_an_outage_not_an_empty_result()
    {
        FailKeyword();
        FailEmbedding();

        var ex = await Assert.ThrowsAsync<HybridSearchLegException>(() => Service().SearchAsync("q", Rrf(), Ct));

        Assert.Equal([HybridLeg.Vector, HybridLeg.Keyword], ex.Legs.Where(l => l.Status == HybridLegStatus.Failed).Select(l => l.Leg));
    }

    [Fact]
    public async Task The_only_leg_with_weight_down_throws_and_the_weightless_one_down_does_not()
    {
        FailEmbedding();

        await Assert.ThrowsAsync<HybridSearchLegException>(() => Service().SearchAsync("q", Rrf(vector: 1, keyword: 0), Ct));
        Assert.Equal(["k1", "k2"], (await Service().SearchAsync("q", Rrf(vector: 0, keyword: 1), Ct)).Results.Select(r => r.Chunk.Id));
    }

    [Theory]
    [InlineData(FusionMethod.Product, 0.5)]
    [InlineData(FusionMethod.HarmonicMean, 0.5)]
    [InlineData(FusionMethod.Product, 0)] // these methods read no weight
    public async Task A_method_that_needs_both_legs_throws_when_one_is_down(FusionMethod method, double keywordWeight)
    {
        FailKeyword();
        var options = Rrf(keyword: keywordWeight);
        options.FusionMethod = method;

        await Assert.ThrowsAsync<HybridSearchLegException>(() => Service().SearchAsync("q", options, Ct));
    }

    [Fact]
    public async Task A_vector_store_that_refuses_the_filter_tells_the_caller()
    {
        _vectorStore.SearchAsync(Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<Dictionary<string, object>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ArgumentException("unsupported filter value"));

        await Assert.ThrowsAsync<ArgumentException>(() => Service().SearchAsync("q", Rrf(), Ct));
    }

    [Fact]
    public async Task A_failed_search_for_prior_documents_keeps_the_rows_and_is_reported()
    {
        var calls = 0;
        _vectorStore.SearchAsync(Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<Dictionary<string, object>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1 ? [Chunk("v1", 0.9f)] : throw new InvalidOperationException("store offline"));
        var options = Rrf(vector: 1, keyword: 0);
        options.DocumentPriors = new Dictionary<string, double> { ["doc-elsewhere"] = 1 };

        var response = await Service().SearchAsync("q", options, Ct);

        Assert.Contains(response.Results, r => r.Chunk.Id == "v1");
        var vector = Assert.Single(response.Legs, l => l.Leg == HybridLeg.Vector);
        Assert.Equal((HybridLegStatus.Failed, 1), (vector.Status, vector.Count));
    }

    [Fact]
    public async Task A_vector_search_that_found_nothing_answered_even_when_the_search_for_prior_documents_failed()
    {
        var calls = 0;
        _vectorStore.SearchAsync(Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<Dictionary<string, object>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1 ? [] : throw new InvalidOperationException("store offline"));
        var options = Rrf(vector: 1, keyword: 0);
        options.DocumentPriors = new Dictionary<string, double> { ["doc-elsewhere"] = 1 };

        var response = await Service().SearchAsync("q", options, Ct);

        Assert.True(response.IsDegraded);
        Assert.Equal(0, response.Legs[0].Count);
    }

    [Fact]
    public async Task A_keyword_only_context_has_no_vector_leg_which_is_not_a_failure()
    {
        var service = new HybridSearchService(_vectorStore, _keyword, NoEmbeddingService.Instance, NullLogger<HybridSearchService>.Instance);
        var options = Rrf();
        options.LegFailure = LegFailureMode.Throw;

        var response = await service.SearchAsync("q", options, Ct);

        Assert.False(response.IsDegraded);
        Assert.Equal(HybridLegStatus.NotAvailable, response.Legs[0].Status);
        Assert.Equal(["k1", "k2"], response.Results.Select(r => r.Chunk.Id));
    }

    [Fact]
    public async Task A_batch_reports_the_legs_of_each_query()
    {
        FailKeyword();

        var batch = await Service().SearchBatchAsync(["a", "b"], Rrf(), Ct);

        Assert.All(batch, r => Assert.Contains(r.Legs, l => l is { Leg: HybridLeg.Keyword, Status: HybridLegStatus.Failed }));
    }

    [Fact]
    public void A_report_is_serialized_without_its_exception()
    {
        var json = JsonSerializer.Serialize(
            new HybridLegReport(HybridLeg.Keyword, HybridLegStatus.Failed, 0) { Exception = new InvalidOperationException("Host=db.internal") });

        Assert.DoesNotContain("db.internal", json, StringComparison.Ordinal);
        Assert.Equal(new HybridLegReport(HybridLeg.Keyword, HybridLegStatus.Failed, 0), JsonSerializer.Deserialize<HybridLegReport>(json));
    }
}
