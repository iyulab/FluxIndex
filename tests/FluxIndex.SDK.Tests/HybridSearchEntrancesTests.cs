using AwesomeAssertions;
using FluxIndex.Core.Domain.Models;
using Xunit;

namespace FluxIndex.SDK.Tests;

/// <summary>
/// The two hybrid entrances of the retriever, over the real in-memory stack: they rank alike, and an empty keyword index is
/// told apart from words no document has.
/// </summary>
public class HybridSearchEntrancesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] s_texts =
    [
        "Transactions commit atomically or roll back.",
        "A rollback restores the previous state of the table.",
        "Indexes speed up reads and slow down writes.",
        "The vacuum process reclaims space from dead rows.",
        "Replication copies committed transactions to a standby.",
    ];

    private static async Task<IFluxIndexContext> IndexedAsync(bool indexKeyword = true)
    {
        var context = FluxIndexContext.CreateBuilder()
            .UseInMemoryEmbedding()
            .SuppressStartupMessages()
            .WithIndexerOptions(o => o.IndexKeyword = indexKeyword)
            .Build();
        for (var i = 0; i < s_texts.Length; i++)
            await context.Indexer.IndexDocumentAsync(s_texts[i], $"d{i}", cancellationToken: Ct);
        return context;
    }

    [Theory]
    [InlineData(0.3)]
    [InlineData(0.5)]
    [InlineData(0.52)]
    [InlineData(0.7)]
    public async Task Both_entrances_rank_and_score_alike(double vectorWeight)
    {
        var context = await IndexedAsync();
        const string query = "committed transactions";

        var twoTexts = (await context.Retriever.HybridSearchAsync(query, query, maxResults: 5, vectorWeight, cancellationToken: Ct)).ToList();
        var oneText = await context.Retriever.SearchAsync(query, new SearchOptions
        {
            TopK = 5, UseHybridSearch = true, VectorWeight = (float)vectorWeight, KeywordWeight = (float)(1 - vectorWeight),
        }, Ct);

        twoTexts.Should().NotBeEmpty();
        twoTexts.Select(r => r.DocumentChunk.Id).Should().Equal(oneText.Results.Select(r => r.Id));
        twoTexts.Zip(oneText.Results).Should().OnlyContain(pair => Math.Abs(pair.First.Score - pair.Second.Score) < 1e-4);
    }

    [Fact]
    public async Task Each_leg_searches_its_own_text()
    {
        var context = await IndexedAsync();

        var rows = (await context.Retriever.HybridSearchAsync("vacuum", "anything else", maxResults: 5, vectorWeight: 0, cancellationToken: Ct)).ToList();

        rows[0].DocumentChunk.DocumentId.Should().Be("d3");
    }

    [Fact]
    public async Task An_index_nothing_was_added_to_is_reported_as_empty()
    {
        var context = await IndexedAsync(indexKeyword: false);

        var response = await context.Retriever.SearchAsync("transactions", new SearchOptions { UseHybridSearch = true }, Ct);

        response.Results.Should().NotBeEmpty();
        response.Legs.Single(l => l.Leg == HybridLeg.Keyword).Status.Should().Be(HybridLegStatus.IndexEmpty);
    }

    [Fact]
    public async Task Words_no_document_has_are_a_completed_search()
    {
        var context = await IndexedAsync();

        var response = await context.Retriever.SearchAsync("zebra", new SearchOptions { UseHybridSearch = true }, Ct);

        response.Legs.Single(l => l.Leg == HybridLeg.Keyword).Should().Be(new HybridLegReport(HybridLeg.Keyword, HybridLegStatus.Completed, 0));
    }
}
