using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using FluxIndex.Storage.Qdrant;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;
using CoreOptions = FluxIndex.Core.Domain.Models.HybridSearchOptions;

namespace FluxIndex.SDK.Tests;

/// <summary>
/// The Qdrant hybrid service treats a failed leg like the default one: it answers from the rest and says so, and it fails
/// when nothing answered. The embedding call fails here, so no server is needed.
/// </summary>
public class QdrantHybridLegFailureTests
{
    private static QdrantHybridSearchService Build(bool keywordFails = false)
    {
        var embedding = Substitute.For<IEmbeddingService>();
        embedding.GenerateQueryEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("embedding endpoint is down"));

        var keyword = Substitute.For<IKeywordSearchService>();
        var call = keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions?>(), Arg.Any<CancellationToken>());
        if (keywordFails)
        {
            call.ThrowsAsync(new IOException("index is locked"));
        }
        else
        {
            call.Returns([new KeywordSearchResult { Chunk = new DocumentChunk { Id = "c1", DocumentId = "d1", Content = "text" }, Score = 1 }]);
        }

        var store = new QdrantVectorStore(Options.Create(new QdrantOptions()), NullLogger<QdrantVectorStore>.Instance);
        return new QdrantHybridSearchService(store, keyword, embedding, NullLogger<QdrantHybridSearchService>.Instance);
    }

    [Fact]
    public async Task One_failed_leg_degrades_the_answer_and_is_reported()
    {
        var response = await Build().SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        response.Results.Should().ContainSingle();
        response.IsDegraded.Should().BeTrue();
        response.Legs.Single(l => l.Leg == HybridLeg.Vector).Exception.Should().BeOfType<HttpRequestException>();
    }

    [Fact]
    public async Task Throw_makes_one_failed_leg_fail_the_search()
    {
        var act = () => Build().SearchAsync("q", new CoreOptions { LegFailure = LegFailureMode.Throw }, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<HybridSearchLegException>();
    }

    [Fact]
    public async Task No_leg_answering_always_fails_the_search()
    {
        var act = () => Build(keywordFails: true).SearchAsync("q", cancellationToken: TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<HybridSearchLegException>();
    }
}
