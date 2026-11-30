using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pgvector;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// A metadata-filtered vector search returned far fewer than <c>topK</c> rows, including none, while thousands matched: once
/// the planner picks the HNSW index the filter is applied to the few candidates the scan returns (<c>hnsw.ef_search</c>, 40 by
/// default). pgvector 0.8.0 can keep scanning until the limit is met; the store turns that on.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class FilteredSearchRecallTests : IAsyncLifetime
{
    private const int Dimensions = 8;
    private const int Rows = 20_000;
    private const int TopK = 10;
    private const int Queries = 20;
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Fact]
    public async Task A_filtered_search_returns_topK_rows_when_more_than_topK_match()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await LoadedDatabaseAsync(ct);

        var returned = await SearchCountsAsync(connectionString, new PostgreSQLOptions { HnswIterativeScan = HnswIterativeScan.StrictOrder }, ct);

        returned.Should().OnlyContain(count => count == TopK, "2,000 rows match the filter, so every search can fill topK");
    }

    [Fact]
    public async Task Without_iterative_scans_the_same_searches_come_back_short_which_is_what_the_default_prevents()
    {
        // The positive control: pgvector's own behaviour, switched back on, loses rows on this table - so the fact above is not vacuous.
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await LoadedDatabaseAsync(ct);

        var returned = await SearchCountsAsync(connectionString, new PostgreSQLOptions { HnswIterativeScan = HnswIterativeScan.Off }, ct);

        returned.Should().Contain(count => count < TopK, "the HNSW scan holds 40 candidates and about one in ten matches the filter");
    }

    [Fact]
    public async Task Relaxed_order_fills_topK_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await LoadedDatabaseAsync(ct);

        var returned = await SearchCountsAsync(connectionString, new PostgreSQLOptions { HnswIterativeScan = HnswIterativeScan.RelaxedOrder }, ct);

        returned.Should().OnlyContain(count => count == TopK);
    }

    private async Task<int[]> SearchCountsAsync(string connectionString, PostgreSQLOptions tuning, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore(options =>
        {
            options.ConnectionString = connectionString;
            options.EmbeddingDimensions = Dimensions;
            options.AutoMigrate = false;
            options.HnswIterativeScan = tuning.HnswIterativeScan;
        });
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IVectorStore>();

        var random = new Random(7);
        var counts = new int[Queries];
        for (var i = 0; i < Queries; i++)
        {
            var results = (await store.SearchAsync(RandomVector(random), TopK, 0f, new Dictionary<string, object> { ["tenant"] = "t1" }, ct)).ToList();
            counts[i] = results.Count;
        }

        return counts;
    }

    /// <summary>A database with <see cref="Rows"/> rows, one in ten of them for tenant <c>t1</c>, an HNSW index and current statistics.</summary>
    private async Task<string> LoadedDatabaseAsync(CancellationToken ct)
    {
        var name = $"recall_{Guid.NewGuid():N}";
        await ExecuteAsync(_container.GetConnectionString(), $"CREATE DATABASE {name}", ct);
        var connectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore(connectionString, Dimensions);
        await using (var provider = services.BuildServiceProvider())
        {
            new PostgreSQLStorageInitializer().InitializeSync(provider);
            var factory = provider.GetRequiredService<IDbContextFactory<FluxIndexDbContext>>();
            var random = new Random(11);
            for (var start = 0; start < Rows; start += 2_000)
            {
                await using var context = await factory.CreateDbContextAsync(ct);
                for (var i = start; i < start + 2_000; i++)
                {
                    context.Vectors.Add(new VectorEntity
                    {
                        DocumentId = $"doc-{i}",
                        ChunkIndex = 0,
                        TotalChunks = 1,
                        Content = $"row {i}",
                        Embedding = new Vector(RandomVector(random)),
                        Metadata = new Dictionary<string, object> { ["tenant"] = i % 10 == 0 ? "t1" : "other" },
                    });
                }

                await context.SaveChangesAsync(ct);
            }
        }

        await ExecuteAsync(connectionString, "ANALYZE vectors", ct);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM pg_indexes WHERE tablename = 'vectors' AND indexdef ILIKE '%hnsw%'", ct))
            .Should().Be(1L, "the provisioned schema carries the HNSW index the planner is expected to choose");
        return connectionString;
    }

    private static float[] RandomVector(Random random)
    {
        var vector = new float[Dimensions];
        var norm = 0.0;
        for (var i = 0; i < Dimensions; i++)
        {
            vector[i] = (float)(random.NextDouble() - 0.5);
            norm += vector[i] * vector[i];
        }

        var length = (float)Math.Sqrt(norm);
        for (var i = 0; i < Dimensions; i++)
        {
            vector[i] /= length;
        }

        return vector;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(ct);
    }
}
