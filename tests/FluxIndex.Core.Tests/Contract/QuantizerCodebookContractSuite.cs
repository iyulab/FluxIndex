using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Quantization;
using FluxIndex.Core.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace FluxIndex.Core.Tests.Contract;

/// <summary>What a quantized store keeps of a product quantizer, so an app can restart without training again.</summary>
public abstract class QuantizerCodebookContractSuite
{
    protected const int Dimension = 16;

    /// <summary>The store over one database, as another process would open it: with <paramref name="quantizer"/> as its own.</summary>
    protected abstract Task<IQuantizedVectorStore> OpenAsync(IVectorQuantizer quantizer);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProductQuantizer NewQuantizer(int codebookSize = 8) => new(
        Options.Create(new QuantizationOptions { Type = QuantizationType.ProductQuantization, CodebookSize = codebookSize, KMeansIterations = 5 }),
        NullLogger<ProductQuantizer>.Instance);

    private static async Task<List<string>> SearchAsync(IQuantizedVectorStore store, float[] query)
    {
        var code = await store.Quantizer!.QuantizeAsync(query, Token);
        return [.. (await store.SearchQuantizedAsync(code, 5, cancellationToken: Token)).Select(r => $"{r.Chunk.Id} {r.Score:F4}")];
    }

    [Fact]
    public async Task ARestartedApp_SearchesWithTheCodebookItsCopiesWereMadeWith()
    {
        var chunks = Chunks("a", 30, seed: 1);
        var first = await OpenAsync(NewQuantizer());
        (await first.LoadQuantizerAsync(Token)).Should().BeFalse("nothing was trained yet");
        await first.Quantizer!.TrainAsync(chunks.Select(c => c.Embedding!), Token);
        await first.StoreBatchAsync(chunks, Token);
        var expected = await SearchAsync(first, chunks[7].Embedding!);
        expected.Should().HaveCount(5);

        var restarted = await OpenAsync(NewQuantizer());
        (await restarted.LoadQuantizerAsync(Token)).Should().BeTrue();

        (await SearchAsync(restarted, chunks[7].Embedding!)).Should().Equal(expected);
    }

    [Fact]
    public async Task ARestartedApp_QuantizesNewChunksWithTheStoredCodebook()
    {
        var chunks = Chunks("a", 30, seed: 1);
        var first = await OpenAsync(NewQuantizer());
        await first.Quantizer!.TrainAsync(chunks.Select(c => c.Embedding!), Token);
        await first.StoreBatchAsync(chunks, Token);

        var restarted = await OpenAsync(NewQuantizer());
        var added = Chunks("b", 1, seed: 2)[0];
        await restarted.StoreAsync(added, Token);

        (await restarted.GetQuantizedStatsAsync(Token)).QuantizedChunkCount.Should().Be(31);
        var code = await restarted.Quantizer!.QuantizeAsync(added.Embedding!, Token);
        (await restarted.SearchQuantizedAsync(code, 31, cancellationToken: Token)).Should().Contain(r => r.Chunk.Id == added.Id);
    }

    [Fact]
    public async Task AfterTrainingAgain_CopiesOfTheFormerCodebookAreNotSearched()
    {
        var old = Chunks("a", 30, seed: 1);
        var store = await OpenAsync(NewQuantizer());
        await store.Quantizer!.TrainAsync(old.Select(c => c.Embedding!), Token);
        await store.StoreBatchAsync(old, Token);

        await Task.Delay(5, Token); // the last saved codebook is told by its millisecond
        var fresh = Chunks("b", 30, seed: 2);
        await store.Quantizer!.TrainAsync(fresh.Select(c => c.Embedding!), Token);
        await store.StoreWithQuantizedAsync(fresh[0], await store.Quantizer!.QuantizeAsync(fresh[0].Embedding!, Token), Token);

        var restarted = await OpenAsync(NewQuantizer());
        await restarted.LoadQuantizerAsync(Token);
        foreach (var each in new[] { store, restarted })
            (await SearchAsync(each, old[0].Embedding!)).Should().ContainSingle().Which.Should().StartWith(fresh[0].Id);
    }

    [Fact]
    public async Task AQuantizerWithOtherOptions_DoesNotTakeTheStoredCodebook()
    {
        var chunks = Chunks("a", 30, seed: 1);
        var first = await OpenAsync(NewQuantizer());
        await first.Quantizer!.TrainAsync(chunks.Select(c => c.Embedding!), Token);
        await first.StoreBatchAsync(chunks, Token);

        var reconfigured = await OpenAsync(NewQuantizer(codebookSize: 4));

        (await reconfigured.LoadQuantizerAsync(Token)).Should().BeFalse();
    }

    [Fact]
    public async Task ClearingTheStore_ForgetsTheCodebook()
    {
        var chunks = Chunks("a", 30, seed: 1);
        var first = await OpenAsync(NewQuantizer());
        await first.Quantizer!.TrainAsync(chunks.Select(c => c.Embedding!), Token);
        await first.StoreBatchAsync(chunks, Token);

        await first.ClearAsync(Token);

        (await (await OpenAsync(NewQuantizer())).LoadQuantizerAsync(Token)).Should().BeFalse();
    }

    [Fact]
    public async Task AScalarQuantizer_NeedsNoCodebook()
    {
        var chunks = Chunks("a", 3, seed: 1);
        IVectorQuantizer Scalar() => new ScalarQuantizer(Options.Create(new QuantizationOptions()), NullLogger<ScalarQuantizer>.Instance);
        await (await OpenAsync(Scalar())).StoreBatchAsync(chunks, Token);

        var restarted = await OpenAsync(Scalar());

        (await restarted.LoadQuantizerAsync(Token)).Should().BeTrue();
        (await SearchAsync(restarted, chunks[1].Embedding!))[0].Should().StartWith(chunks[1].Id);
    }

    private static List<DocumentChunk> Chunks(string document, int count, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(i => new DocumentChunk
        {
            Id = $"{document}{i}", DocumentId = document, Content = $"text {i}", ChunkIndex = i, Embedding = Unit(random)
        })];
    }

    private static float[] Unit(Random random)
    {
        var vector = Enumerable.Range(0, Dimension).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
        var length = MathF.Sqrt(vector.Sum(v => v * v));
        return [.. vector.Select(v => v / length)];
    }
}
