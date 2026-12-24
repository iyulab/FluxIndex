using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Base;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Storage.SQLite.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

/// <summary>
/// A metadata filter is resolved to its chunks before any vector is measured, so the answer has to be the one a comparison of
/// every chunk gives — for every kind of value, after every kind of write, and in a store an earlier version wrote.
/// </summary>
[Collection("SQLite Tests")]
public sealed class SQLiteVecMetadataScopeTests : IAsyncLifetime
{
    private const int Dimension = 16;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"fluxindex_scope_{Guid.NewGuid():N}.db");
    private readonly CapturingLoggerProvider _logs = new();
    private readonly Random _random = new(17);
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private IVectorStore Store => _services.GetRequiredService<IVectorStore>();

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(CITestHelper.ShouldSkipSqliteVec(), "sqlite-vec is not available here.");
        _services = Open();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
            await _services.DisposeAsync();
        FluxIndex.Tests.Shared.SqliteTestPools.Release(_path);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(_path + suffix);
    }

    private ServiceProvider Open(string options = "distance_metric=cosine")
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(_logs));
        services.AddSQLiteVecVectorStore(o =>
        {
            o.DatabasePath = _path;
            o.VectorDimension = Dimension;
            o.EmbeddingFingerprint = "scopemodel16";
            o.UseSQLiteVec = true;
            o.FallbackToInMemoryOnError = false;
            o.AutoMigrate = true;
            o.VecTableOptions = options;
        });
        return services.BuildServiceProvider();
    }

    private float[] Vector() => [.. Enumerable.Range(0, Dimension).Select(_ => (float)((_random.NextDouble() * 2) - 1))];

    private DocumentChunk Chunk(int i, Dictionary<string, object> metadata) => new()
    {
        Id = $"c{i}",
        DocumentId = $"doc{i / 10}",
        ChunkIndex = i % 10,
        Content = $"content {i}",
        Embedding = Vector(),
        Metadata = metadata,
    };

    private static Dictionary<string, object> MetadataOf(int i) => new()
    {
        ["tenant"] = i % 40 == 0 ? "small" : "large",
        ["지역 \"이름\".a"] = i % 25 == 0 ? "서울 '강남'" : "부산",
        ["page"] = i % 50,
        ["score"] = (i % 20) + 0.25,
        ["huge"] = 1e20 * (1 + (i % 20)),
        ["draft"] = i % 30 == 0,
        ["tags"] = new[] { $"t{i % 20}", "all", $"t{i % 7}" },
        ["mixed"] = new object[] { i % 20, i % 30 == 0, 0.5 + (i % 20) },
        ["long"] = new string('x', 300) + (i % 20),
        ["day"] = new DateTime(2026, 1, 1 + (i % 20), 0, 0, 0, DateTimeKind.Utc),
    };

    public static TheoryData<string, object> Filters => new()
    {
        { "tenant", "small" },
        { "tenant", "large" },
        { "tenant", "nobody" },
        { "tenant", new[] { "small", "nobody" } },
        { "지역 \"이름\".a", "서울 '강남'" },
        { "page", 7 },
        { "page", new[] { 7, 8L } },
        { "score", 3.25 },
        { "huge", 5e20 },
        { "draft", true },
        { "tags", "t3" },
        { "tags", new[] { "t3", "t4" } },
        { "mixed", 3 },
        { "mixed", 3.5 },
        { "mixed", true },
        { "long", new string('x', 300) + 3 },
        { "absent", "x" },
        { FilterKeys.DocumentId, new[] { "doc3", "doc9" } },
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task AScopedSearch_ReturnsWhatComparingEveryChunkReturns(string key, object value)
    {
        var chunks = Enumerable.Range(0, 800).Select(i => Chunk(i, MetadataOf(i))).ToList();
        await Store.StoreBatchAsync(chunks, Ct);

        await AssertExactAsync(chunks, new() { [key] = value });
        await AssertExactAsync(chunks, new() { [key] = value, ["page"] = Enumerable.Range(0, 25).ToArray() });
    }

    [Theory]
    [InlineData("distance_metric=cosine")]
    [InlineData("distance_metric=cosine, chunk_size=1024")]
    public async Task EveryScopeSize_IsExact_WithEitherBlockSize(string options)
    {
        await _services.DisposeAsync();
        _services = Open(options);
        var chunks = Enumerable.Range(0, 3000)
            .Select(i => Chunk(i, new() { ["size"] = i < 3 ? "s3" : i < 100 ? "s97" : i < 800 ? "s700" : "rest" }))
            .ToList();
        await Store.StoreBatchAsync(chunks, Ct);

        foreach (var size in new[] { "s3", "s97", "s700", "rest" })
        {
            await AssertExactAsync(chunks, new() { ["size"] = size });
            await AssertExactAsync(chunks, new() { ["size"] = size }, topK: 200);
        }
    }

    [Fact]
    public async Task ANarrowScope_IsMeasuredAlone()
    {
        await Store.StoreBatchAsync([.. Enumerable.Range(0, 2000).Select(i => Chunk(i, new() { ["tenant"] = i < 5 ? "small" : "large" }))], Ct);

        (await Store.SearchAsync(Vector(), 10, -1f, new() { ["tenant"] = "small" }, Ct)).Should().HaveCount(5);

        _logs.Debugs.Should().ContainSingle(m => m.Contains("resolved its filter to 5 chunks and measured them; 5 candidates"));
        _logs.Debugs.Should().NotContain(m => m.Contains("exact scan"));
    }

    [Fact]
    public async Task TheScopeFollowsEveryWrite()
    {
        var chunks = Enumerable.Range(0, 300).ToDictionary(i => $"c{i}", i => Chunk(i, MetadataOf(i)));
        await Store.StoreBatchAsync(chunks.Values, Ct);

        // A store of the same id, one by one and in a batch.
        chunks["c1"].Metadata = new() { ["tenant"] = "small" };
        await Store.StoreAsync(chunks["c1"], Ct);
        chunks["c40"].Metadata = new() { ["tenant"] = "large", ["tags"] = new[] { "t3" } };
        await Store.StoreBatchAsync([chunks["c40"]], Ct);
        // An update, a delete by id, by document and by filter.
        chunks["c80"].Metadata = new() { ["tenant"] = "moved" };
        (await Store.UpdateAsync(chunks["c80"], Ct)).Should().BeTrue();
        await Store.DeleteAsync("c120", Ct);
        chunks.Remove("c120");
        await Store.DeleteByDocumentIdAsync("doc16", Ct);
        foreach (var id in chunks.Values.Where(c => c.DocumentId == "doc16").Select(c => c.Id).ToList())
            chunks.Remove(id);
        await Store.DeleteByFilterAsync(new() { ["page"] = 49 }, Ct);
        foreach (var id in chunks.Values.Where(c => c.Metadata!.TryGetValue("page", out var p) && Equals(p, 49)).Select(c => c.Id).ToList())
            chunks.Remove(id);

        foreach (var filter in new Dictionary<string, object>[]
                 {
                     new() { ["tenant"] = "small" }, new() { ["tenant"] = "moved" }, new() { ["tags"] = "t3" }, new() { ["page"] = 49 },
                     new() { ["page"] = 0 },
                 })
        {
            await AssertExactAsync([.. chunks.Values], filter);
        }

        (await IndexRowsAsync()).Should().Equal(await RebuiltRowsAsync(), "the triggers leave exactly what a fresh index would hold");

        await Store.ClearAsync(Ct);
        (await IndexRowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AReassignedDocument_KeepsItsChunksInScope()
    {
        await Store.StoreBatchAsync([.. Enumerable.Range(0, 300).Select(i => Chunk(i, new() { ["tenant"] = i / 10 == 4 ? "small" : "large" }))], Ct);

        await Store.ReassignDocumentAsync(
            "doc4", "doc-new", Enumerable.Range(40, 10).ToDictionary(i => $"c{i}", i => $"new{i}"),
            new Dictionary<string, object?> { ["tenant"] = "moved" }, Ct);

        (await Store.SearchAsync(Vector(), 20, -1f, new() { ["tenant"] = "small" }, Ct)).Should().BeEmpty();
        (await Store.SearchAsync(Vector(), 20, -1f, new() { ["tenant"] = "moved" }, Ct)).Should().HaveCount(10)
            .And.OnlyContain(c => c.DocumentId == "doc-new");
        (await IndexRowsAsync()).Should().Equal(await RebuiltRowsAsync());
    }

    [Fact]
    public async Task AStoreWrittenBeforeTheIndexExisted_IsIndexedWhenItIsOpened()
    {
        var chunks = Enumerable.Range(0, 300).Select(i => Chunk(i, MetadataOf(i))).ToList();
        await Store.StoreBatchAsync(chunks, Ct);
        await _services.DisposeAsync();
        await ExecuteAsync("""
            DROP TRIGGER vector_chunk_metadata_insert; DROP TRIGGER vector_chunk_metadata_update; DROP TRIGGER vector_chunk_metadata_delete;
            DROP TABLE vector_chunk_metadata;
            UPDATE vector_chunks SET Metadata = '' WHERE Id = 'c1';
            """);
        chunks.Single(c => c.Id == "c1").Metadata = [];

        _services = Open();

        await AssertExactAsync(chunks, new() { ["tenant"] = "small" });
        await AssertExactAsync(chunks, new() { ["tags"] = "t3" });
    }

    private async Task AssertExactAsync(IReadOnlyList<DocumentChunk> chunks, Dictionary<string, object> filter, int topK = 10)
    {
        var query = Vector();
        var matcher = MetadataFilterMatcher.Compile(filter);
        var expected = chunks
            .Where(c => matcher.Matches(c.DocumentId, c.Metadata))
            .OrderBy(c => CosineDistance(query, c.Embedding!))
            .Take(topK)
            .Select(c => c.Id)
            .ToList();

        var found = (await Store.SearchAsync(query, topK, -1f, filter, Ct)).Select(c => c.Id).ToList();

        found.Should().Equal(expected, string.Join(", ", filter.Keys));
    }

    private static double CosineDistance(float[] a, float[] b)
    {
        double dot = 0, aa = 0, bb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * (double)b[i];
            aa += a[i] * (double)a[i];
            bb += b[i] * (double)b[i];
        }

        return 1 - (dot / Math.Sqrt(aa * bb));
    }

    private Task<List<string>> IndexRowsAsync() =>
        QueryAsync("SELECT meta_key || '=' || hex(meta_value) || '@' || chunk_id FROM vector_chunk_metadata ORDER BY 1");

    private async Task<List<string>> RebuiltRowsAsync()
    {
        await _services.DisposeAsync();
        await ExecuteAsync("""
            DROP TRIGGER vector_chunk_metadata_insert; DROP TRIGGER vector_chunk_metadata_update; DROP TRIGGER vector_chunk_metadata_delete;
            DROP TABLE vector_chunk_metadata;
            """);
        _services = Open();
        await Store.CountAsync(Ct);
        return await IndexRowsAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        FluxIndex.Tests.Shared.SqliteTestPools.Release(_path);
        await using var connection = new SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<List<string>> QueryAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
            rows.Add(reader.GetString(0));
        return rows;
    }
}
