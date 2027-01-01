using AwesomeAssertions;
using FluxImprover.ChunkFiltering;
using FluxImprover.Evaluation;
using FluxImprover.Models;
using FluxImprover.Options;
using FluxIndex.Integrations.FluxImprover.Services;
using NSubstitute;
using Xunit;
using IEnrichedChunk = Flux.Abstractions.IEnrichedChunk;

namespace FluxIndex.SDK.Tests;

/// <summary>
/// A score the model did not give is not a low score: the wrappers say where a chunk's rating comes from, and leave an
/// unjudged metric out of the average instead of counting it as 0.
/// </summary>
public class FluxImproverScoreTests
{
    private static MetricResult Metric(double? score) => new() { MetricName = "m", Score = score };

    private static RAGEvaluationResult Result(double? answerability, double? faithfulness, double? relevancy) => new()
    {
        Answerability = Metric(answerability),
        Faithfulness = Metric(faithfulness),
        Relevancy = Metric(relevancy)
    };

    [Fact]
    public void TheOverallScore_IsTheAverageOfTheThreeMetrics()
    {
        var result = Result(0.9, 0.6, 0.9);

        result.OverallScore.Should().BeApproximately(0.8, 1e-9);
        result.IsEvaluated.Should().BeTrue();
        result.PassesThreshold(0.6).Should().BeTrue();
        result.PassesThreshold(0.7).Should().BeFalse();
    }

    [Fact]
    public void AMetricThatWasNotJudged_IsLeftOutOfTheAverage_AndDoesNotPass()
    {
        var result = Result(0.9, null, 0.7);

        result.OverallScore.Should().BeApproximately(0.8, 1e-9);
        result.IsEvaluated.Should().BeFalse();
        result.PassesThreshold(0).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1, 0, false)]
    [InlineData(1, 1, true)]
    [InlineData(1, null, true)]
    [InlineData(null, 0, true)]
    public void AnUnsupportedClaim_DoesNotPass_UnlessTheEvaluationAllowsIt(int? unsupported, int? allowed, bool passes)
    {
        var result = new RAGEvaluationResult
        {
            Answerability = Metric(1),
            Faithfulness = Metric(0.75) with { UnsupportedClaims = unsupported, MaxUnsupportedClaims = allowed },
            Relevancy = Metric(1)
        };

        result.PassesThreshold(0.7).Should().Be(passes);
    }

    [Fact]
    public void WithNothingJudged_ThereIsNoOverallScore() => Result(null, null, null).OverallScore.Should().BeNull();

    [Fact]
    public async Task AnAssessment_SaysWhatRatedTheChunk_AndWhyTheModelDidNot()
    {
        var chunk = Substitute.For<IEnrichedChunk>();
        chunk.ChunkId.Returns("c1");
        chunk.Content.Returns("text");
        var assessment = new ChunkAssessment { Score = 0.4, ScoreSource = AssessmentSource.Rules, ModelFailure = "no rating in the reply" };
        var service = Substitute.For<IChunkFilteringService>();
        service.AssessAsync(Arg.Any<Chunk>(), Arg.Any<string?>(), Arg.Any<ChunkFilteringOptions?>(), Arg.Any<CancellationToken>())
            .Returns(assessment);
        service.FilterAsync(Arg.Any<IEnumerable<Chunk>>(), Arg.Any<string?>(), Arg.Any<ChunkFilteringOptions?>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<IEnumerable<Chunk>>().Select(c => new FilteredChunk { Chunk = c, Passed = true, Assessment = assessment }).ToList());
        var wrapper = new ChunkFilteringServiceWrapper(service);

        var single = await wrapper.AssessAsync(chunk, "query", cancellationToken: TestContext.Current.CancellationToken);
        var filtered = await wrapper.FilterAsync([chunk], "query", cancellationToken: TestContext.Current.CancellationToken);

        foreach (var result in new[] { single, filtered.Should().ContainSingle().Which.Assessment! })
        {
            result.ChunkId.Should().Be("c1");
            result.Score.Should().Be(0.4);
            result.ScoreSource.Should().Be(AssessmentSource.Rules);
            result.ModelFailure.Should().Be("no rating in the reply");
        }
    }
}
