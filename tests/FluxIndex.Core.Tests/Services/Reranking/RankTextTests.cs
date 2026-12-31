using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Base;
using FluxIndex.Core.Application.Services.Reranking;
using Xunit;

namespace FluxIndex.Core.Tests.Services.Reranking;

/// <summary>The model reads a chunk with the headings it sits under; the results keep the chunk as it is.</summary>
public class RankTextTests
{
    private static Dictionary<string, object> Under(object headingPath) => new() { ["heading_path"] = headingPath };

    [Theory]
    [InlineData("Week 47 > Open items", "- pump", "Week 47 > Open items\n\n- pump")]
    [InlineData("Week 47 > Open items", "## Open Items\n- pump", "Week 47\n\n## Open Items\n- pump")]
    [InlineData("Open items", "## Open items\n- pump", "## Open items\n- pump")]
    [InlineData("", "- pump", "- pump")]
    public void Compose_AddsTheHeadingsTheChunkDoesNotHold(string path, string content, string expected) =>
        Assert.Equal(expected, RankText.Compose(content, Under(path)));

    [Fact]
    public void Compose_WithoutHeadings_IsTheContent()
    {
        Assert.Equal("- pump", RankText.Compose("- pump", null));
        Assert.Equal("- pump", RankText.Compose("- pump", new Dictionary<string, object> { ["title"] = "Week 47" }));
    }

    [Fact]
    public async Task TheModelReadsTheHeadings_AndTheResultKeepsItsContent()
    {
        var reranker = new RecordingReranker();
        RetrievalCandidate[] candidates = [new() { Id = "1", Content = "- pump", Metadata = Under("Week 47") }];
        var ct = TestContext.Current.CancellationToken;

        var results = await reranker.RerankAsync("q", candidates, cancellationToken: ct);
        await reranker.RerankAsync("q", candidates, new RerankOptions { MaxContentLength = 10 }, ct);
        await reranker.RerankAsync("q", candidates, new RerankOptions { IncludeHeadings = false }, ct);

        Assert.Equal(["Week 47\n\n- pump", "Week 47\n\n-", "- pump"], reranker.Documents);
        Assert.Equal("- pump", Assert.Single(results).Content);
    }

    private sealed class RecordingReranker : RerankerBase
    {
        public List<string> Documents { get; } = [];

        protected override Task<IEnumerable<(int Index, float Score)>> RerankCoreAsync(
            string query, IReadOnlyList<string> documents, int topN, CancellationToken cancellationToken)
        {
            Documents.AddRange(documents);
            return Task.FromResult<IEnumerable<(int, float)>>([(0, 1f)]);
        }

        public override RerankModelInfo GetModelInfo() => new();
    }
}
