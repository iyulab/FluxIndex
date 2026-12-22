using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace FluxIndex.Core.Tests.Services;

/// <summary>
/// What the services above hybrid search do with a failed leg: adaptive search falls back, says so and does not cache the
/// answer; a service that searches in several steps keeps what the steps before the failure found.
/// </summary>
public class HybridLegFailureInCallersTests
{
    private readonly IVectorStore _vectorStore = Substitute.For<IVectorStore>();
    private readonly IKeywordSearchService _keyword = Substitute.For<IKeywordSearchService>();
    private readonly IEmbeddingService _embedding = Substitute.For<IEmbeddingService>();
    private bool _embeddingDown = true;
    private bool _keywordDown;

    public HybridLegFailureInCallersTests()
    {
        _embedding.GenerateQueryEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => _embeddingDown ? throw new HttpRequestException("embedding server down") : new[] { 1f, 0f });
        _vectorStore.SearchAsync(Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<Dictionary<string, object>?>(), Arg.Any<CancellationToken>())
            .Returns([Chunk("v1")]);
        _keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => _keywordDown ? throw new IOException("index locked") : [new KeywordSearchResult { Chunk = Chunk("k1"), Score = 3 }]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DocumentChunk Chunk(string id) => new() { Id = id, DocumentId = "doc-" + id, Content = "q " + id, Score = 0.9f };

    private AdaptiveSearchService Adaptive()
    {
        var hybrid = new HybridSearchService(_vectorStore, _keyword, _embedding, NullLogger<HybridSearchService>.Instance);
        return new(hybrid, new SmallToBigRetriever(hybrid, Substitute.For<IChunkHierarchyRepository>(), NullLogger<SmallToBigRetriever>.Instance),
            new QueryComplexityAnalyzer(NullLogger<QueryComplexityAnalyzer>.Instance), NullLogger<AdaptiveSearchService>.Instance);
    }

    private static AdaptiveSearchOptions Force(SearchStrategy strategy) => new() { ForceStrategy = strategy, MaxResults = 1 };

    [Theory]
    [InlineData(SearchStrategy.DirectVector)]
    [InlineData(SearchStrategy.TwoStage)]
    public async Task Adaptive_search_falls_back_when_its_strategy_loses_its_leg_and_does_not_cache_the_answer(SearchStrategy strategy)
    {
        var service = Adaptive();

        var during = await service.SearchAsync("q", Force(strategy), Ct);
        _embeddingDown = false;
        var after = await service.SearchAsync("q", Force(strategy), Ct);

        Assert.Equal("doc-k1", Assert.Single(during.Documents).Id);
        Assert.Equal((true, SearchStrategy.Hybrid), (during.IsDegraded, during.UsedStrategy));
        Assert.False(after.Performance.CacheHit);
        Assert.Equal((false, strategy), (after.IsDegraded, after.UsedStrategy));
    }

    [Fact]
    public async Task Adaptive_search_reports_a_leg_its_own_strategy_lost()
    {
        var result = await Adaptive().SearchAsync("q", Force(SearchStrategy.Hybrid), Ct);

        Assert.Equal((true, SearchStrategy.Hybrid), (result.IsDegraded, result.UsedStrategy));
    }

    [Fact]
    public async Task Adaptive_search_throws_when_no_strategy_can_answer()
    {
        _keywordDown = true;

        await Assert.ThrowsAsync<HybridSearchLegException>(() => Adaptive().SearchAsync("q", Force(SearchStrategy.DirectVector), Ct));
    }

    [Fact]
    public async Task Adaptive_search_returns_nothing_found_when_a_fallback_answered_with_nothing()
    {
        _keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>()).Returns([]);

        var result = await Adaptive().SearchAsync("q", Force(SearchStrategy.DirectVector), Ct);

        Assert.Empty(result.Documents);
        Assert.True(result.IsDegraded);
    }

    private static HybridSearchLegException Outage() => new([new(HybridLeg.Vector, HybridLegStatus.Failed, 0) { Exception = new HttpRequestException("down") }]);

    /// <summary>Answers the first search and fails every later one.</summary>
    private static IHybridSearchService FailsAfterTheFirstSearch()
    {
        var calls = 0;
        var search = Substitute.For<IHybridSearchService>();
        search.SearchAsync(Arg.Any<string>(), Arg.Any<HybridSearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1
                ? new HybridSearchResponse { Results = [new HybridSearchResult { Chunk = Chunk("first"), FusedScore = 0.9 }] }
                : throw Outage());
        return search;
    }

    [Fact]
    public async Task Self_rag_keeps_the_first_iteration_when_the_refined_search_fails()
    {
        var search = FailsAfterTheFirstSearch();
        var service = new SelfRAGService(search, _embedding, null, Options.Create(new SelfRAGServiceOptions()), NullLogger<SelfRAGService>.Instance);

        var result = await service.SearchAsync("q", new SelfRAGOptions { QualityThreshold = 1.1, MaxIterations = 3 }, Ct);

        Assert.NotEmpty(result.FinalResults);
        Assert.StartsWith("Search failed in iteration 2", result.TerminationReason);
    }

    [Fact]
    public async Task Alternative_retrieval_that_fails_offers_no_documents()
    {
        var search = Substitute.For<IHybridSearchService>();
        search.SearchAsync(Arg.Any<string>(), Arg.Any<HybridSearchOptions>(), Arg.Any<CancellationToken>()).ThrowsAsync(Outage());
        var service = new CorrectiveRAGService(search, _embedding, Substitute.For<IRetrievalVerificationService>(), null,
            Options.Create(new CorrectiveRAGServiceOptions()), NullLogger<CorrectiveRAGService>.Instance);

        Assert.Empty((await service.PerformAlternativeRetrievalAsync("q", [Chunk("original")], Ct)).Documents);
        await Assert.ThrowsAsync<HybridSearchLegException>(() => service.RetrieveWithCorrectionAsync("q", cancellationToken: Ct));
    }

    [Fact]
    public async Task Multi_hop_keeps_the_hops_before_the_failed_search()
    {
        var entities = Substitute.For<IAdvancedEntityExtractionService>();
        entities.ExtractEntityGraphAsync(Arg.Any<string>(), Arg.Any<EntityExtractionOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new EntityGraph { Entities = [new ExtractedEntity { Text = "Acme", Type = NamedEntityType.Organization, Confidence = 0.9f }] });
        var service = new IterativeRetrievalService(FailsAfterTheFirstSearch(), null, entities, NullLogger<IterativeRetrievalService>.Instance);

        var result = await service.MultiHopRetrieveAsync("q", cancellationToken: Ct);

        Assert.Equal("first", Assert.Single(result.FinalDocuments).ChunkId);
        Assert.Contains("the search for 'Acme' failed", result.ReasoningPath);
    }
}
