using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Application.Services.Quantization;
using FluxIndex.Core.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

/// <summary>
/// The SQLite quantized store carries the same gap the PostgreSQL one did: it requires an
/// <see cref="IVectorQuantizer"/> but its registration extension never supplied one, so the store
/// could not be activated without the consumer knowing to register a quantizer itself.
/// </summary>
public class SQLiteQuantizerRegistrationTests
{
    private static ServiceCollection NewServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        return services;
    }

    [Fact]
    public void AddSQLiteQuantizedVectorStore_RegistersADefaultQuantizer()
    {
        var services = NewServices();

        services.AddSQLiteQuantizedVectorStore();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IVectorQuantizer>().Should().BeOfType<ScalarQuantizer>(
            "the library already declares ScalarInt8 as QuantizationOptions' default type");
    }

    [Fact]
    public void AddSQLiteQuantizedVectorStore_KeepsAQuantizerRegisteredBeforeIt()
    {
        var services = NewServices();
        services.AddVectorQuantization(options => options.Type = QuantizationType.Binary);

        services.AddSQLiteQuantizedVectorStore();

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IVectorQuantizer>().Should().BeOfType<BinaryQuantizer>();
    }

    [Fact]
    public void AddSQLiteQuantizedVectorStore_ActivatesTheStoreWithoutAnyExtraRegistration()
    {
        var services = NewServices();

        services.AddSQLiteQuantizedVectorStore();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IQuantizedVectorStore>().Should().NotBeNull();
    }

    [Fact]
    public async Task ADefaultQuantizedStore_AnswersAQuantizedSearch_AtAnyDimension()
    {
        await WithStoreAsync(NewServices(), autoQuantize: true, async provider =>
        {
            var store = provider.GetRequiredService<IQuantizedVectorStore>();
            await store.StoreBatchAsync(Chunks(), TestContext.Current.CancellationToken);

            var query = await store.Quantizer!.QuantizeAsync(Axis(3), TestContext.Current.CancellationToken);
            var hits = await store.SearchQuantizedAsync(query, 1, cancellationToken: TestContext.Current.CancellationToken);

            hits.Single().Chunk.Id.Should().Be("c3");
        });
    }

    [Fact]
    public async Task MigrateAll_QuantizesEveryStoredChunkOnce_AndEnds()
    {
        var services = NewServices();
        services.AddProductQuantization(codebookSize: 4);
        services.AddVectorQuantizationMigration();

        await WithStoreAsync(services, autoQuantize: false, async provider =>
        {
            var store = provider.GetRequiredService<IQuantizedVectorStore>();
            await store.StoreBatchAsync(Chunks(), TestContext.Current.CancellationToken);

            var result = await provider.GetRequiredService<VectorQuantizationMigrationService>()
                .MigrateAllAsync(new MigrationOptions { BatchSize = 2 }, cancellationToken: TestContext.Current.CancellationToken);

            result.SuccessCount.Should().Be(5);
            result.FailureCount.Should().Be(0);
            (await store.CountAsync(TestContext.Current.CancellationToken)).Should().Be(5);
            store.Quantizer!.OriginalDimension.Should().Be(1024);
            (await store.GetQuantizedStatsAsync(TestContext.Current.CancellationToken)).QuantizedChunkCount.Should().Be(5);
        });
    }

    [Fact]
    public async Task StoreBatchWithQuantized_ReplacesStoredChunks()
    {
        await WithStoreAsync(NewServices(), autoQuantize: true, async provider =>
        {
            var store = provider.GetRequiredService<IQuantizedVectorStore>();
            await store.StoreBatchAsync(Chunks(), TestContext.Current.CancellationToken);
            var code = await store.Quantizer!.QuantizeAsync(Axis(9), TestContext.Current.CancellationToken);

            await store.StoreBatchWithQuantizedAsync(Chunks().Select(c => (c, code)), TestContext.Current.CancellationToken);

            var stats = await store.GetQuantizedStatsAsync(TestContext.Current.CancellationToken);
            stats.QuantizedChunkCount.Should().Be(5);
            stats.UnquantizedChunkCount.Should().Be(0);
        });
    }

    private static List<DocumentChunk> Chunks() =>
        [.. Enumerable.Range(0, 5).Select(i => new DocumentChunk
        {
            Id = $"c{i}", DocumentId = $"doc{i % 3}", Content = $"text {i}", ChunkIndex = i, Embedding = Axis(i)
        })];

    private static float[] Axis(int index)
    {
        var vector = new float[1024];
        vector[index] = 1;
        return vector;
    }

    private static async Task WithStoreAsync(ServiceCollection services, bool autoQuantize, Func<IServiceProvider, Task> act)
    {
        var path = Path.Combine(Path.GetTempPath(), $"quantized-{Guid.NewGuid():N}.db");
        services.AddSQLiteQuantizedVectorStore(path, autoQuantize);
        try
        {
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            await act(scope.ServiceProvider);
        }
        finally
        {
            FluxIndex.Tests.Shared.SqliteTestPools.Release(path);
            File.Delete(path);
        }
    }
}
