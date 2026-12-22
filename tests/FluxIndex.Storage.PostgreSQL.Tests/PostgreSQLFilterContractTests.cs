using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Tests.Contract;
using FluxIndex.SDK;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>The shared metadata-filter contract against the PostgreSQL vector store, whose filters run as jsonb containment.</summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class PostgreSQLFilterContractTests : VectorStoreFilterContractSuite, IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();
    private ServiceProvider _provider = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore(_container.GetConnectionString(), Dimensions);
        _provider = services.BuildServiceProvider();
        foreach (var initializer in _provider.GetServices<IStorageInitializer>())
            initializer.InitializeSync(_provider);
    }

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        var store = _provider.GetRequiredService<IVectorStore>();
        await store.ClearAsync();
        return store;
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _container.DisposeAsync();
    }
}
