using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using Xunit;

namespace FluxIndex.Core.Tests;

/// <summary>
/// <see cref="HybridSearchOptions.KeepLegHitsWithin"/>: a hit that one leg ranks high does not sink because the other leg
/// missed it.
/// </summary>
public class HybridFusionLegHitsTests
{
    private const int Depth = 100;

    // Rows that read alike: the vector leg brings 100 of them with scores close together, not the one asked for. The keyword
    // leg finds that one first, and the same alike rows after it.
    private static readonly VectorSearchResult[] Vector = Enumerable.Range(0, Depth)
        .Select(i => new VectorSearchResult { DocumentChunk = Chunk($"alike{i}"), Score = 0.80 - 0.001 * i, Rank = i + 1 }).ToArray();

    private static readonly SparseSearchResult[] Keyword =
    [
        new() { Chunk = Chunk("asked"), Score = 9.0 },
        .. Enumerable.Range(0, Depth - 1).Select(i => new SparseSearchResult { Chunk = Chunk($"alike{i}"), Score = 7.0 - 0.03 * i }),
    ];

    private static DocumentChunk Chunk(string id) => new() { Id = id, DocumentId = "doc-" + id };

    private static AppliedFusion Fusion(FusionMethod method, double vector = 0.6, double keyword = 0.4)
        => new(method, vector, keyword, 60, FusionSelection.Caller);

    private static IReadOnlyList<HybridSearchResult> Fuse(
        AppliedFusion fusion, int max = 10, int within = HybridFusion.DefaultKeepLegHitsWithin, double min = 0, Dictionary<string, double>? priors = null)
        => HybridFusion.Fuse(Vector, Keyword, [], fusion, max, min, priors, 1.0, within);

    private static int Position(IReadOnlyList<HybridSearchResult> rows, string id)
        => rows.FirstOrDefault(r => r.Chunk.Id == id)?.FusedRank ?? 0;

    [Theory]
    [InlineData(FusionMethod.RelativeScoreFusion)]
    [InlineData(FusionMethod.RRF)]
    [InlineData(FusionMethod.WeightedSum)]
    public void The_keyword_legs_first_hit_stands_among_the_first_five(FusionMethod method)
    {
        Assert.Equal(0, Position(Fuse(Fusion(method), max: 20, within: 0), "asked"));
        Assert.Equal(5, Position(Fuse(Fusion(method)), "asked"));
    }

    [Fact]
    public void Every_hit_of_both_legs_stands_within_its_bound()
    {
        // Two legs that share nothing, and weights that alone would put one after the other.
        var keyword = Enumerable.Range(0, Depth).Select(i => new SparseSearchResult { Chunk = Chunk($"word{i}"), Score = 9.0 - 0.05 * i }).ToArray();

        var rows = HybridFusion.Fuse(Vector, keyword, Fusion(FusionMethod.RRF, 0.95, 0.05), 2 * Depth, 0);

        Assert.All(rows, r => Assert.InRange(r.FusedRank, 1, 5 * Math.Min(r.VectorRank, r.SparseRank)));
    }

    [Fact]
    public void Scores_still_fall_down_the_list_and_only_a_moved_row_reports_another_score()
    {
        var kept = Fuse(Fusion(FusionMethod.RelativeScoreFusion), max: 200);
        var own = Fuse(Fusion(FusionMethod.RelativeScoreFusion), max: 200, within: 0).ToDictionary(r => r.Chunk.Id, r => r.FusedScore);

        Assert.Equal(kept.Select(r => r.FusedScore).OrderDescending(), kept.Select(r => r.FusedScore));
        Assert.Equal(["asked"], kept.Where(r => r.FusedScore != own[r.Chunk.Id]).Select(r => r.Chunk.Id));
        Assert.Equal(own.Count, kept.Select(r => r.Chunk.Id).Distinct().Count());
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(20)]
    public void The_order_does_not_depend_on_how_many_are_asked_for(int fewer)
        => Assert.Equal(
            Fuse(Fusion(FusionMethod.RelativeScoreFusion), max: 100).Take(fewer).Select(r => (r.Chunk.Id, r.FusedScore)),
            Fuse(Fusion(FusionMethod.RelativeScoreFusion), max: fewer).Select(r => (r.Chunk.Id, r.FusedScore)));

    [Theory]
    [InlineData(4, 5, 0)] // the bound lies past the end of the list
    [InlineData(3, 5, 0)]
    [InlineData(4, 4, 4)]
    [InlineData(3, 3, 3)]
    [InlineData(2, 2, 2)]
    [InlineData(1, 1, 0)] // one place, and the vector leg's first hit has the same claim with a higher score
    public void A_list_shorter_than_the_bound_holds_the_first_hit_only_when_the_bound_is_lowered(int max, int within, int position)
        => Assert.Equal(position, Position(Fuse(Fusion(FusionMethod.RelativeScoreFusion), max: max, within: within), "asked"));

    [Fact]
    public void A_leg_without_weight_a_row_pushed_down_and_a_row_under_the_floor_have_no_claim()
    {
        Assert.Equal(0, Position(Fuse(Fusion(FusionMethod.RelativeScoreFusion, 1.0, 0.0)), "asked"));
        Assert.Equal(0, Position(Fuse(Fusion(FusionMethod.RelativeScoreFusion), priors: new() { ["doc-asked"] = -0.1 }), "asked"));
        Assert.Equal(0, Position(Fuse(Fusion(FusionMethod.RelativeScoreFusion), min: 0.5), "asked"));
    }

    [Theory]
    [InlineData(FusionMethod.Product)]
    [InlineData(FusionMethod.HarmonicMean)]
    public void Methods_that_ask_both_legs_to_agree_keep_their_order(FusionMethod method)
        => Assert.Equal(Fuse(Fusion(method), within: 0).Select(r => r.Chunk.Id), Fuse(Fusion(method)).Select(r => r.Chunk.Id));

    [Fact]
    public void A_negative_bound_is_refused()
        => Assert.Throws<ArgumentOutOfRangeException>(() => Fuse(Fusion(FusionMethod.RRF), within: -1));
}
