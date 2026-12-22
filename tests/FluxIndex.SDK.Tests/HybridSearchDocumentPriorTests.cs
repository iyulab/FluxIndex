using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Models;
using FluxIndex.SDK.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace FluxIndex.SDK.Tests;

/// <summary>
/// Per-document priors on a hybrid search (<see cref="HybridSearchOptions.DocumentPriors"/>), against a real in-memory vector
/// store so the scope filter that bounds the pull-in is the store's own. Twelve documents sit at falling similarity to the
/// query; the vector leg holds three of them, so a document from the bottom is outside the window.
/// </summary>
public class HybridSearchDocumentPriorTests
{
    private const int Documents = 12;

    private static async Task<HybridSearchService> CreateServiceAsync(CancellationToken ct)
    {
        var store = new InMemoryVectorStore();
        for (var i = 0; i < Documents; i++)
        {
            // doc-00 points at the query; each next one turns further away.
            var angle = i * 0.12;
            await store.StoreAsync(new DocumentChunk
            {
                Id = $"chunk-{i:00}",
                DocumentId = $"doc-{i:00}",
                Content = $"content {i}",
                Embedding = [(float)Math.Cos(angle), (float)Math.Sin(angle)],
                Metadata = new Dictionary<string, object> { ["tenant"] = i == 11 ? "beta" : "alpha" },
            }, ct);
        }

        var embedder = Substitute.For<IEmbeddingService>();
        embedder.GenerateEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new[] { 1f, 0f }));
        embedder.GenerateQueryEmbeddingAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new[] { 1f, 0f }));

        var keyword = Substitute.For<IKeywordSearchService>();
        keyword.SearchAsync(Arg.Any<string>(), Arg.Any<KeywordSearchOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<KeywordSearchResult>>([]));

        return new HybridSearchService(store, keyword, embedder, NullLogger<HybridSearchService>.Instance);
    }

    private static HybridSearchOptions Options(FusionMethod method, IReadOnlyDictionary<string, double>? priors) => new()
    {
        MaxResults = 3,
        FusionMethod = method,
        VectorWeight = 1,
        SparseWeight = 0,
        VectorOptions = new VectorSearchOptions { MaxResults = 3 },
        DocumentPriors = priors,
    };

    private static IEnumerable<string> DocumentIds(IReadOnlyList<HybridSearchResult> results) =>
        results.Select(r => r.Chunk.DocumentId);

    [Theory]
    [InlineData(FusionMethod.RRF)]
    [InlineData(FusionMethod.RelativeScoreFusion)]
    public async Task A_positive_prior_brings_in_a_document_from_outside_the_window(FusionMethod method)
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync(ct);

        var without = (await service.SearchAsync("q", Options(method, null), ct)).Results;
        var with = (await service.SearchAsync("q", Options(method, new Dictionary<string, double> { ["doc-09"] = 1.0 }), ct)).Results;

        DocumentIds(without).Should().NotContain("doc-09");
        DocumentIds(with).Should().Contain("doc-09");
        with.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(FusionMethod.RRF)]
    [InlineData(FusionMethod.RelativeScoreFusion)]
    public async Task A_negative_prior_frees_its_slot_for_the_next_candidate(FusionMethod method)
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync(ct);

        // -1 is worth one leg's top hit; under min-max normalisation that only ties the top document with the bottom
        // candidate (score 0), so the weight takes it past that.
        var options = Options(method, new Dictionary<string, double> { ["doc-00"] = -1.0 });
        options.PriorWeight = 1.5;
        options.VectorOptions.MaxResults = 4;
        var results = (await service.SearchAsync("q", options, ct)).Results;

        DocumentIds(results).Should().Equal("doc-01", "doc-02", "doc-03");
    }

    [Fact]
    public async Task The_scope_holds_a_prior_on_a_document_the_filter_excludes_is_not_pulled_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync(ct);

        var options = Options(FusionMethod.RRF, new Dictionary<string, double> { ["doc-11"] = 1.0 });
        options.Filters = new Dictionary<string, object> { ["tenant"] = "alpha" };
        var results = (await service.SearchAsync("q", options, ct)).Results;

        DocumentIds(results).Should().NotContain("doc-11");
    }

    [Fact]
    public async Task A_document_id_scope_set_by_the_caller_bounds_what_is_pulled_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync(ct);

        var options = Options(FusionMethod.RRF, new Dictionary<string, double> { ["doc-08"] = 1.0, ["doc-09"] = 1.0 });
        options.Filters = new Dictionary<string, object>
        {
            [FilterKeys.DocumentId] = new[] { "doc-00", "doc-01", "doc-02", "doc-03", "doc-09" },
        };
        var results = (await service.SearchAsync("q", options, ct)).Results;

        DocumentIds(results).Should().Contain("doc-09").And.NotContain("doc-08");
    }

    [Fact]
    public async Task Each_hit_reports_the_prior_it_received_and_the_order_includes_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync(ct);

        var options = Options(FusionMethod.RRF, new Dictionary<string, double> { ["doc-02"] = 0.5 });
        options.PriorWeight = 2.0;
        var results = (await service.SearchAsync("q", options, ct)).Results;

        var unit = 1.0 / (results[0].Fusion.RrfK + 1);
        var boosted = results.Single(r => r.Chunk.DocumentId == "doc-02");
        boosted.PriorContribution.Should().BeApproximately(2.0 * 0.5 * unit, 1e-12);
        results.Where(r => r.Chunk.DocumentId != "doc-02").Should().OnlyContain(r => r.PriorContribution == 0);
        results.Select(r => r.FusedScore).Should().BeInDescendingOrder();
        boosted.FusedRank.Should().Be(1);
    }

    [Fact]
    public async Task No_priors_and_an_empty_map_give_the_same_results()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync(ct);

        var none = (await service.SearchAsync("q", Options(FusionMethod.RRF, null), ct)).Results;
        var empty = (await service.SearchAsync("q", Options(FusionMethod.RRF, new Dictionary<string, double>()), ct)).Results;

        empty.Select(r => (r.Chunk.Id, r.FusedScore)).Should().Equal(none.Select(r => (r.Chunk.Id, r.FusedScore)));
        none.Should().OnlyContain(r => r.PriorContribution == 0);
    }

    [Theory]
    [InlineData(1.5, 1.0)]
    [InlineData(-1.01, 1.0)]
    [InlineData(double.NaN, 1.0)]
    [InlineData(0.5, -1.0)]
    [InlineData(0.5, double.PositiveInfinity)]
    public async Task A_prior_or_weight_out_of_range_is_rejected(double prior, double weight)
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync(ct);

        var options = Options(FusionMethod.RRF, new Dictionary<string, double> { ["doc-01"] = prior });
        options.PriorWeight = weight;

        await FluentActions.Awaiting(() => service.SearchAsync("q", options, ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }
}
