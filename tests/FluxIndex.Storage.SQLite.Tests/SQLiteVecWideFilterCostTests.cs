using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Storage.SQLite.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

/// <summary>
/// What a scope costs on the vector leg, for a consumer that keeps many vaults or tenants in one store. A filter allowing
/// every document fills the KNN's window and costs what no filter costs; one allowing a small part of the store is resolved
/// to its chunks first, so its cost follows the scope whether it names documents or a metadata value. Before the metadata
/// index a narrow metadata scope measured every vector: 65 ms over 6,000 chunks, 1.4 s over 60,000.
/// </summary>
[Collection("SQLite Tests")]
[Trait("Category", "Performance")]
public class SQLiteVecWideFilterCostTests : IAsyncLifetime
{
    private const int Dimension = 384;
    private const int Entries = 6000;

    private readonly ServiceProvider _serviceProvider;
    private readonly CapturingLoggerProvider _logs = new();
    private readonly string _testDatabasePath;

    public SQLiteVecWideFilterCostTests()
    {
        _testDatabasePath = Path.Combine(Path.GetTempPath(), $"fluxindex_vecwide_{Guid.NewGuid()}.db");

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(_logs);
        });
        services.AddSQLiteVecVectorStore(options =>
        {
            options.DatabasePath = _testDatabasePath;
            options.VectorDimension = Dimension;
            options.EmbeddingFingerprint = "testmodel384";
            options.UseSQLiteVec = true;
            options.FallbackToInMemoryOnError = false;
            options.AutoMigrate = true;
        });

        _serviceProvider = services.BuildServiceProvider();
    }

    public async ValueTask InitializeAsync()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        foreach (var service in _serviceProvider.GetServices<IHostedService>())
            await service.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in _serviceProvider.GetServices<IHostedService>().Reverse())
            await service.StopAsync(CancellationToken.None);

        await _serviceProvider.DisposeAsync();

        try
        {
            if (File.Exists(_testDatabasePath))
                File.Delete(_testDatabasePath);
        }
        catch (IOException)
        {
            // A leftover test database is not a test failure.
        }
    }

    [Fact]
    public async Task ScopingASearchToEveryDocument_CostsAboutWhatTheUnscopedSearchCosts()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        var ct = TestContext.Current.CancellationToken;
        var store = _serviceProvider.GetRequiredService<IVectorStore>();
        var random = new Random(11);

        for (var i = 0; i < Entries; i++)
            await store.StoreAsync(Chunk($"doc{i}", RandomVector(random)), ct);

        var query = RandomVector(random);
        var everyDocument = Filter(Enumerable.Range(0, Entries).Select(i => $"doc{i}"));
        var narrowScope = Filter(Enumerable.Range(0, 100).Select(i => $"doc{i}"));

        async Task<(TimeSpan Elapsed, int Count, bool Resolved)> MeasureAsync(Dictionary<string, object>? filters)
        {
            await store.SearchAsync(query, 10, -1f, filters, ct);      // warm the page cache
            var before = _logs.Debugs.Count(m => m.Contains("resolved its filter", StringComparison.Ordinal));

            // The fastest of several runs: other work on the machine only ever adds time, so the minimum is what the
            // search itself costs, where one sample of a few milliseconds compared the load instead.
            var elapsed = TimeSpan.MaxValue;
            IEnumerable<DocumentChunk> results = [];
            for (var run = 0; run < 9; run++)
            {
                var started = Stopwatch.GetTimestamp();
                results = await store.SearchAsync(query, 10, -1f, filters, ct);
                var took = Stopwatch.GetElapsedTime(started);
                if (took < elapsed)
                    elapsed = took;
            }

            var after = _logs.Debugs.Count(m => m.Contains("resolved its filter", StringComparison.Ordinal));
            return (elapsed, results.Count(), after > before);
        }

        var unscoped = await MeasureAsync(null);
        var everyDoc = await MeasureAsync(everyDocument);
        var narrow = await MeasureAsync(narrowScope);
        var narrowById = await MeasureAsync(DocumentScope(Enumerable.Range(0, 100).Select(i => $"doc{i}")));
        TestContext.Current.TestOutputHelper?.WriteLine($"[cost] unscoped {unscoped.Elapsed.TotalMilliseconds:F1} ms, every doc {everyDoc.Elapsed.TotalMilliseconds:F1} ms, narrow metadata {narrow.Elapsed.TotalMilliseconds:F1} ms, narrow document_id {narrowById.Elapsed.TotalMilliseconds:F1} ms");

        unscoped.Count.Should().Be(10);
        everyDoc.Count.Should().Be(10, "a filter that allows every document must not change the answer");
        narrow.Count.Should().Be(10, "100 of 6,000 documents still hold more than topK matches");

        everyDoc.Resolved.Should().BeFalse("every document passes, so the topK*3 window already fills topK");
        narrow.Resolved.Should().BeTrue("100 of 6,000 documents are resolved to their chunks first");
        narrowById.Resolved.Should().BeTrue();

        var report =
            $"unscoped {unscoped.Elapsed.TotalMilliseconds:F0} ms, scoped to every document "
            + $"{everyDoc.Elapsed.TotalMilliseconds:F0} ms, scoped to 100 documents "
            + $"{narrow.Elapsed.TotalMilliseconds:F0} ms";

        everyDoc.Elapsed.Should().BeLessThan(unscoped.Elapsed * 25, report);

        // Measuring every vector, as a narrow metadata scope did, costs about ten times the unscoped search.
        narrow.Elapsed.Should().BeLessThan(unscoped.Elapsed * 5, report);
        narrowById.Count.Should().Be(10);
        narrowById.Elapsed.Should().BeLessThan(unscoped.Elapsed * 5, report + $", scoped by document id {narrowById.Elapsed.TotalMilliseconds:F0} ms");
    }

    private static Dictionary<string, object> DocumentScope(IEnumerable<string> documentIds) =>
        new() { [FilterKeys.DocumentId] = documentIds.ToArray() };

    private static Dictionary<string, object> Filter(IEnumerable<string> documentIds) =>
        new() { ["documentId"] = documentIds.ToArray() };

    private static DocumentChunk Chunk(string documentId, float[] embedding) => new()
    {
        DocumentId = documentId,
        ChunkIndex = 0,
        Content = $"content for {documentId}",
        Embedding = embedding,
        Metadata = new Dictionary<string, object> { ["documentId"] = documentId }
    };

    private static float[] RandomVector(Random random)
    {
        var v = new float[Dimension];
        for (var i = 0; i < Dimension; i++)
            v[i] = (float)(random.NextDouble() * 2 - 1);
        return v;
    }
}
