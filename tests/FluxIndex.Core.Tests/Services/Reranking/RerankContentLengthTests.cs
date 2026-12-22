using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Base;
using Xunit;

namespace FluxIndex.Core.Tests.Services.Reranking;

/// <summary>A candidate reaches the model whole unless the caller asks for a cut: an answer near its end counts.</summary>
public class RerankContentLengthTests
{
    [Fact]
    public async Task The_whole_candidate_reaches_the_model_unless_a_length_is_set()
    {
        var reranker = new RecordingReranker();
        RetrievalCandidate[] candidates = [new() { Id = "1", Content = new string('a', 3_000) }];

        await reranker.RerankAsync("q", candidates, cancellationToken: TestContext.Current.CancellationToken);
        await reranker.RerankAsync("q", candidates, new RerankOptions { MaxContentLength = 100 }, TestContext.Current.CancellationToken);

        Assert.Equal([3_000, 100], reranker.Lengths);
    }

    private sealed class RecordingReranker : RerankerBase
    {
        public List<int> Lengths { get; } = [];

        protected override Task<IEnumerable<(int Index, float Score)>> RerankCoreAsync(
            string query, IReadOnlyList<string> documents, int topN, CancellationToken cancellationToken)
        {
            Lengths.AddRange(documents.Select(d => d.Length));
            return Task.FromResult<IEnumerable<(int, float)>>([(0, 1f)]);
        }

        public override RerankModelInfo GetModelInfo() => new();
    }
}
