using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Tests.Contract;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>Integration test (requires Docker), over the schema the package provisions.</summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class PostgreSQLQuantizerCodebookTests : QuantizerCodebookContractSuite, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();
    private readonly List<ServiceProvider> _providers = [];

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    protected override Task<IQuantizedVectorStore> OpenAsync(IVectorQuantizer quantizer) => Task.FromResult(Open(quantizer, provision: true));

    private IQuantizedVectorStore Open(IVectorQuantizer quantizer, bool provision)
    {
        var provider = new ServiceCollection().AddLogging().AddSingleton(quantizer)
            .AddPostgreSQLQuantizedVectorStore(_container.GetConnectionString(), embeddingDimensions: Dimension).BuildServiceProvider();
        _providers.Add(provider);
        if (provision)
            new PostgreSQLQuantizedStorageInitializer().InitializeSync(provider);
        return provider.CreateScope().ServiceProvider.GetRequiredService<IQuantizedVectorStore>();
    }

    [Fact]
    public async Task WithoutTheCodebookTable_TheStoreStillWorks()
    {
        await OpenAsync(new Core.Application.Services.Quantization.BinaryQuantizer(
            Microsoft.Extensions.Options.Options.Create(new QuantizationOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Application.Services.Quantization.BinaryQuantizer>.Instance));
        await using (var connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var drop = new NpgsqlCommand("DROP TABLE fluxindex_quantizer_codebooks", connection);
            await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var quantizer = new Core.Application.Services.Quantization.ProductQuantizer(
            Microsoft.Extensions.Options.Options.Create(new QuantizationOptions { CodebookSize = 2 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Core.Application.Services.Quantization.ProductQuantizer>.Instance);
        var store = Open(quantizer, provision: false);
        Assert.False(await store.LoadQuantizerAsync(TestContext.Current.CancellationToken));
        var vectors = Enumerable.Range(0, 4).Select(i => Enumerable.Range(0, Dimension).Select(d => d == i ? 1f : 0f).ToArray()).ToList();
        await quantizer.TrainAsync(vectors, TestContext.Current.CancellationToken);
        await store.StoreAsync(new() { Id = "c", DocumentId = "d", Content = "text", Embedding = vectors[0] }, TestContext.Current.CancellationToken);

        Assert.True(await store.HasQuantizedEmbeddingAsync("c", TestContext.Current.CancellationToken));
        await store.ClearAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in _providers)
            await provider.DisposeAsync();
        await _container.DisposeAsync();
    }
}
