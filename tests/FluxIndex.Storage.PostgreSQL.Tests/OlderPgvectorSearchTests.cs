using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// pgvector before 0.8.0 does not know the iterative-scan settings, and setting an unknown one is an error. The store asks the
/// database which pgvector it has: an older one is searched as before, with one warning, instead of failing every search.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class OlderPgvectorSearchTests : IAsyncLifetime
{
    private const string OlderImage = "pgvector/pgvector:0.7.4-pg16";
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(OlderImage).Build();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Fact]
    public async Task A_search_on_pgvector_before_0_8_still_works_and_warns_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var warnings = new List<string>();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new Collecting(warnings)));
        services.AddPostgreSQLVectorStore(_container.GetConnectionString(), embeddingDimensions: 4);
        await using var provider = services.BuildServiceProvider();
        new PostgreSQLStorageInitializer().InitializeSync(provider);
        var store = provider.GetRequiredService<IVectorStore>();
        await store.StoreAsync(new DocumentChunk { Id = "a", DocumentId = "doc", Content = "x", ChunkIndex = 0, TotalChunks = 1, Embedding = [1f, 0f, 0f, 0f] }, ct);

        for (var i = 0; i < 3; i++)
        {
            var found = (await store.SearchAsync([1f, 0f, 0f, 0f], 5, 0f, null, ct)).ToList();
            found.Should().ContainSingle().Which.Id.Should().Be("a");
        }

        warnings.Should().ContainSingle(m => m.Contains("0.7.4") && m.Contains("0.8.0"), "one warning for the database, not one per search");
    }

    private sealed class Collecting(List<string> warnings) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink(warnings);

        public void Dispose()
        {
        }

        private sealed class Sink(List<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    lock (warnings)
                    {
                        warnings.Add(formatter(state, exception));
                    }
                }
            }
        }
    }
}
