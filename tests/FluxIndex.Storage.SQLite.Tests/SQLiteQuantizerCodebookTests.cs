using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Tests.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

public sealed class SQLiteQuantizerCodebookTests : QuantizerCodebookContractSuite, IAsyncDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"codebook-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];

    protected override Task<IQuantizedVectorStore> OpenAsync(IVectorQuantizer quantizer)
    {
        var provider = new ServiceCollection().AddLogging().AddSingleton(quantizer).AddSQLiteQuantizedVectorStore(_path).BuildServiceProvider();
        _providers.Add(provider);
        return Task.FromResult(provider.CreateScope().ServiceProvider.GetRequiredService<IQuantizedVectorStore>());
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in _providers)
            await provider.DisposeAsync();
        FluxIndex.Tests.Shared.SqliteTestPools.Release(_path);
        File.Delete(_path);
    }
}
