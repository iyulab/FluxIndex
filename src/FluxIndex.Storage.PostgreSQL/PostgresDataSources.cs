using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// One data source, and so one connection pool, per connection string for every store a service provider holds.
/// </summary>
/// <remarks>
/// Each store used to build its own, so <c>Maximum Pool Size=N</c> let one context open N connections per store. Every
/// data source has the plugins any store needs; a store that uses none of them is not affected.
/// </remarks>
internal sealed class PostgresDataSources : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<NpgsqlDataSource>> _sources = new(StringComparer.Ordinal);

    public NpgsqlDataSource Get(string connectionString) =>
        _sources.GetOrAdd(connectionString, static key => new Lazy<NpgsqlDataSource>(() => Create(key), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    private static NpgsqlDataSource Create(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        // Dictionary<string, object> columns are written as jsonb.
        builder.EnableDynamicJson();
        // On the data source too: EF's UseVector() only adds the type mappings, and writing a Pgvector.Vector parameter
        // without the plugin fails with InvalidCastException.
        builder.UseVector();
        return builder.Build();
    }

    public void Dispose()
    {
        foreach (var source in _sources.Values.Where(source => source.IsValueCreated))
            source.Value.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var source in _sources.Values.Where(source => source.IsValueCreated))
            await source.Value.DisposeAsync().ConfigureAwait(false);
    }
}
