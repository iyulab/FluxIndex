using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace FluxIndex.Core.Tests.Services;

/// <summary>
/// How many results a search returns and how many candidates it ranks are two numbers
/// (<see cref="HybridSearchOptions.CandidateCount"/>): asking for more results must not reorder the ones above.
/// </summary>
public class HybridSearchCandidateCountTests
{
    private readonly IVectorStore _vectorStore = Substitute.For<IVectorStore>();
    private readonly IKeywordSearchService _keyword = Substitute.For<IKeywordSearchService>();
    private readonly IEmbeddingService _embedding = Substitute.For<IEmbeddingService>();

    // Two hundred chunks. The vector leg ranks them 0, 1, 2, ...; the keyword leg in another order, so a chunk that one leg
    // ranks high sits deeper in the other.
    public HybridSearchCandidateCountTests()
    {
        _embedding.GenerateQueryEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([1f, 0f]);
        _vectorStore.SearchAsync(Arg.Any<float[]>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<Dictionary<string, object>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Enumerable.Range(0, 200).Take(call.Arg<int>()).Select(i => Chunk(i, 0.9f - 0.004f * i)).ToList());
        _keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => Enumerable.Range(0, 200).Take(call.Arg<KeywordSearchOptions>().MaxResults)
                .Select(rank => new KeywordSearchResult { Chunk = Chunk(rank * 37 % 200), Score = 20.0 / (1 + 0.1 * rank) }).ToArray());
    }

    private static DocumentChunk Chunk(int i, float? score = null) => new() { Id = $"c{i}", DocumentId = $"d{i}", Content = $"c{i}", Score = score };

    private async Task<HybridSearchResponse> SearchAsync(int maxResults, int? candidates = null)
    {
        var options = new HybridSearchOptions { MaxResults = maxResults };
        if (candidates is { } count)
            options.CandidateCount = count;
        return await new HybridSearchService(_vectorStore, _keyword, _embedding, NullLogger<HybridSearchService>.Instance)
            .SearchAsync("a question of more than five words", options, TestContext.Current.CancellationToken);
    }

    private static IEnumerable<(string, double)> Ten(HybridSearchResponse response) => response.Results.Take(10).Select(r => (r.Chunk.Id, r.FusedScore));

    [Theory]
    [InlineData(20)]
    [InlineData(50)]
    [InlineData(100)]
    public async Task Asking_for_more_results_keeps_the_order_and_the_scores_of_the_first_ten(int more)
        => Assert.Equal(Ten(await SearchAsync(10)), Ten(await SearchAsync(more)));

    [Fact]
    public async Task The_candidates_decide_the_order()
        => Assert.NotEqual(Ten(await SearchAsync(10)), Ten(await SearchAsync(10, candidates: 10)));

    [Theory]
    [InlineData(10, null, 100)]
    [InlineData(10, 30, 30)]
    [InlineData(150, null, 150)]
    public async Task Each_leg_brings_the_candidates_or_the_results_asked_for(int maxResults, int? candidates, int expected)
    {
        var response = await SearchAsync(maxResults, candidates);

        Assert.All(response.Legs, leg => Assert.Equal(expected, leg.Count));
        Assert.Equal(maxResults, response.Results.Count);
    }
}
