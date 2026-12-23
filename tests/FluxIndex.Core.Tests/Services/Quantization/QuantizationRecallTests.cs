using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Quantization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace FluxIndex.Core.Tests.Services.Quantization;

/// <summary>
/// What quantization costs, and nothing else: the vectors have unit length, so the exact cosine order and the L2 order a
/// quantized distance approximates are the same, and the queries are not vectors of the data set. Recall on real embeddings
/// is in docs/REFERENCE.md; these hold a floor under each quantizer.
/// </summary>
public class QuantizationRecallTests
{
    private const int Dimension = 128;
    private const int TopK = 10;

    [Theory]
    [InlineData(QuantizationType.ScalarInt8, 0.97)]
    [InlineData(QuantizationType.ScalarInt4, 0.80)]
    [InlineData(QuantizationType.Binary, 0.30)]
    public async Task Recall_AgainstTheExactOrder(QuantizationType type, double floor)
    {
        var options = Options.Create(new QuantizationOptions { Type = type, Dimension = Dimension });
        IVectorQuantizer quantizer = type == QuantizationType.Binary
            ? new BinaryQuantizer(options, NullLogger<BinaryQuantizer>.Instance)
            : new ScalarQuantizer(options, NullLogger<ScalarQuantizer>.Instance);
        var data = UnitVectors(1000, seed: 42);
        var queries = UnitVectors(50, seed: 7);
        var ct = TestContext.Current.CancellationToken;
        var codes = (await quantizer.QuantizeBatchAsync(data, ct)).ToList();

        var recall = 0.0;
        foreach (var query in queries)
        {
            var code = await quantizer.QuantizeAsync(query, ct);
            var exact = Nearest(i => -Dot(query, data[i]), data.Count);
            var quantized = Nearest(i => quantizer.ComputeDistance(code, codes[i]), data.Count);
            recall += exact.Intersect(quantized).Count() / (double)TopK / queries.Count;
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{type}: recall@{TopK} {recall:F3}");
        recall.Should().BeGreaterThanOrEqualTo(floor);
    }

    private static List<int> Nearest(Func<int, float> distance, int count) =>
        Enumerable.Range(0, count).OrderBy(distance).Take(TopK).ToList();

    private static float Dot(float[] a, float[] b) => a.Zip(b, (x, y) => x * y).Sum();

    private static List<float[]> UnitVectors(int count, int seed)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(_ =>
        {
            var vector = Enumerable.Range(0, Dimension).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
            var norm = MathF.Sqrt(Dot(vector, vector));
            return vector.Select(v => v / norm).ToArray();
        }).ToList();
    }
}
