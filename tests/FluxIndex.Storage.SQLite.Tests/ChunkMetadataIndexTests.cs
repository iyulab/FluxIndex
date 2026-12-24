using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Storage.SQLite.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

/// <summary>
/// The triggers behind <c>vector_chunk_metadata</c>: deleting a chunk finds its rows through the primary key. 0.117.0 read
/// the whole table for every chunk, so clearing a store of 20,000 chunks took a minute, and its triggers are stored in the
/// databases it opened.
/// </summary>
[Collection("SQLite Tests")]
public sealed class ChunkMetadataIndexTests : IDisposable
{
    private const string Rows = "SELECT count(*) FROM vector_chunk_metadata";

    // The shape 0.117.0 stored in both triggers: scalars and array elements in one subquery.
    private const string DeleteOf0117 = """
        DELETE FROM vector_chunk_metadata WHERE (meta_key, meta_value, chunk_id) IN (
            SELECT e.key, e.value, OLD.Id FROM json_each(CASE WHEN json_valid(OLD.Metadata) THEN OLD.Metadata ELSE '[]' END) e
            WHERE e.key IS NOT NULL AND e.type NOT IN ('array','null')
            UNION
            SELECT e.key, a.value, OLD.Id FROM json_each(CASE WHEN json_valid(OLD.Metadata) THEN OLD.Metadata ELSE '[]' END) e,
                json_each(CASE WHEN e.type = 'array' THEN e.value ELSE '[]' END) a WHERE e.key IS NOT NULL);
        """;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"fluxindex_metadata_{Guid.NewGuid():N}.db");

    [Fact]
    public async Task DeletingAChunk_FindsItsMetadataThroughThePrimaryKey()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync(async (store, ct) =>
        {
            await store.StoreBatchAsync(Chunks(3), ct);
            Scalar(Rows).Should().Be(12);

            ShouldFindByTheWholeKey();
            Execute("ANALYZE"); // statistics must not turn it into a read of every chunk that shares a value
            ShouldFindByTheWholeKey();

            await store.DeleteByDocumentIdAsync("doc-1", ct);
            Scalar(Rows).Should().Be(8);
        });
    }

    [Fact]
    public async Task AStoreWithTheTriggersOf0117_GetsTheNewOnesWhenItIsOpened()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync((store, ct) => store.StoreBatchAsync(Chunks(3), ct));
        Execute($"""
            DROP TRIGGER vector_chunk_metadata_delete;
            CREATE TRIGGER vector_chunk_metadata_delete AFTER DELETE ON vector_chunks BEGIN {DeleteOf0117} END;
            """);
        PlanOfDelete("delete").Should().Contain("SCAN vector_chunk_metadata", "this is what the old trigger costs");

        await WithStoreAsync(async (store, ct) =>
        {
            ShouldFindByTheWholeKey();
            Scalar(Rows).Should().Be(12, "the index itself is kept");
            await store.DeleteByDocumentIdAsync("doc-1", ct);
            Scalar(Rows).Should().Be(8);
        });
    }

    [Fact]
    public async Task AStoreThatIsUpToDate_IsNotWrittenWhenItIsOpened()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync((store, ct) => store.StoreBatchAsync(Chunks(1), ct));
        var schema = Scalar("PRAGMA schema_version");

        await WithStoreAsync((_, _) => Task.CompletedTask);

        Scalar("PRAGMA schema_version").Should().Be(schema);
    }

    // Inside a savepoint SQLite walks its in-memory journal for every statement that fires these triggers, so the delete of a
    // large scope took the square of its size even with the right plan.
    [Fact]
    public async Task ASave_OpensNoSavepointInsideTheTransaction()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSQLiteVecVectorStore(options => options.DatabasePath = _path);
        await using var provider = services.BuildServiceProvider();
        await using var context = await provider.GetRequiredService<IDbContextFactory<SQLiteVecDbContext>>()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);

        context.Database.AutoSavepointsEnabled.Should().BeFalse();
    }

    private void ShouldFindByTheWholeKey()
    {
        foreach (var trigger in new[] { "delete", "update" })
        {
            var plan = PlanOfDelete(trigger).Split('\n').Where(step => step.Contains("vector_chunk_metadata", StringComparison.Ordinal));
            plan.Should().NotBeEmpty().And.OnlyContain(step => step.Contains("PRIMARY KEY (meta_key=? AND meta_value=? AND chunk_id=?)"));
        }
    }

    // The plan of every DELETE inside a trigger, with parameters in place of OLD.
    private string PlanOfDelete(string trigger)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT sql FROM sqlite_master WHERE name = 'vector_chunk_metadata_{trigger}'";
        var statements = ((string)command.ExecuteScalar()!).Split(';')
            .Select(part => part.IndexOf("DELETE FROM", StringComparison.Ordinal) is >= 0 and var start ? part[start..] : null)
            .OfType<string>();

        command.Parameters.AddWithValue("@metadata", """{"tenant":"t"}""");
        command.Parameters.AddWithValue("@id", "x");
        var plan = new List<string>();
        foreach (var statement in statements)
        {
            command.CommandText = "EXPLAIN QUERY PLAN " + statement
                .Replace("OLD.Metadata", "@metadata", StringComparison.Ordinal)
                .Replace("OLD.Id", "@id", StringComparison.Ordinal);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                plan.Add(reader.GetString(3));
        }

        return string.Join('\n', plan);
    }

    private long Scalar(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private void Execute(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static List<DocumentChunk> Chunks(int count) => Enumerable.Range(0, count)
        .Select(i => new DocumentChunk
        {
            DocumentId = $"doc-{i}",
            Content = $"content {i}",
            Embedding = [1f, i, 0f, 0f],
            Metadata = new Dictionary<string, object> { ["tenant"] = "t", ["page"] = i, ["tags"] = new[] { "a", "b" } },
        })
        .ToList();

    private async Task WithStoreAsync(Func<IVectorStore, CancellationToken, Task> use)
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSQLiteVecVectorStore(options =>
        {
            options.DatabasePath = _path;
            options.VectorDimension = 4;
            options.EmbeddingFingerprint = "testmodel4";
            options.UseSQLiteVec = true;
            options.FallbackToInMemoryOnError = false;
            options.AutoMigrate = true;
        });

        await using var provider = services.BuildServiceProvider();
        foreach (var service in provider.GetServices<IHostedService>())
            await service.StartAsync(ct);
        await use(provider.GetRequiredService<IVectorStore>(), ct);
        foreach (var service in provider.GetServices<IHostedService>().Reverse())
            await service.StopAsync(ct);
    }

    public void Dispose()
    {
        // This file's pool only: the other tests run in parallel.
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={_path}"));
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
            // A leftover test database is not a test failure.
        }
    }
}
