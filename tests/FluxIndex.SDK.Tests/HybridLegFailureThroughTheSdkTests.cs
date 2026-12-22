using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using CoreOptions = FluxIndex.Core.Domain.Models.HybridSearchOptions;

namespace FluxIndex.SDK.Tests;

/// <summary>
/// The SDK's response carries what each leg did, passes <see cref="SearchOptions.LegFailure"/> on, and does not cache an
/// answer a failed leg shortened - a short outage would outlive itself by the cache duration.
/// </summary>
public class HybridLegFailureThroughTheSdkTests
{
    private static readonly HybridSearchResult s_row = new()
    {
        Chunk = new DocumentChunk { Id = "c1", DocumentId = "d1", Content = "text" }, FusedScore = 0.5,
    };

    private static HybridSearchResponse Answer(HybridLegStatus keyword) => new()
    {
        Results = [s_row],
        Legs = [new(HybridLeg.Vector, HybridLegStatus.Completed, 1), new(HybridLeg.Keyword, keyword, 0)],
    };

    private static (IFluxIndexContext Context, IHybridSearchService Hybrid) Build(params HybridSearchResponse[] answers)
    {
        var hybrid = Substitute.For<IHybridSearchService>();
        hybrid.SearchAsync(Arg.Any<string>(), Arg.Any<CoreOptions?>(), Arg.Any<CancellationToken>())
            .Returns(answers[0], answers[1..]);
        var context = FluxIndexContext.CreateBuilder()
            .UseInMemoryEmbedding()
            .SuppressStartupMessages()
            .ConfigureServices(services => services.AddSingleton(hybrid))
            .Build();
        return (context, hybrid);
    }

    [Fact]
    public async Task A_degraded_answer_says_so_and_is_not_cached()
    {
        var ct = TestContext.Current.CancellationToken;
        var (context, _) = Build(Answer(HybridLegStatus.Failed), Answer(HybridLegStatus.Completed));

        var during = await context.Retriever.SearchAsync("q", new SearchOptions(), ct);
        var after = await context.Retriever.SearchAsync("q", new SearchOptions(), ct);

        during.IsDegraded.Should().BeTrue();
        during.Results.Should().ContainSingle();
        after.IsDegraded.Should().BeFalse("the next search asks again instead of repeating the short answer");
    }

    [Fact]
    public async Task A_whole_answer_is_cached_with_its_legs()
    {
        var ct = TestContext.Current.CancellationToken;
        var (context, hybrid) = Build(Answer(HybridLegStatus.Completed));

        await context.Retriever.SearchAsync("q", new SearchOptions(), ct);
        var cached = await context.Retriever.SearchAsync("q", new SearchOptions { LegFailure = LegFailureMode.Throw }, ct);

        cached.Legs.Should().HaveCount(2);
        await hybrid.Received(1).SearchAsync("q", Arg.Any<CoreOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LegFailure_reaches_the_hybrid_service()
    {
        var (context, hybrid) = Build(Answer(HybridLegStatus.Completed));

        await context.Retriever.SearchAsync("q", new SearchOptions { LegFailure = LegFailureMode.Throw }, TestContext.Current.CancellationToken);

        await hybrid.Received(1).SearchAsync("q", Arg.Is<CoreOptions?>(o => o!.LegFailure == LegFailureMode.Throw), Arg.Any<CancellationToken>());
    }
}
