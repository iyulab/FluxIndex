using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.SDK;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class SearchPathAndReplaceTests : IAsyncLifetime
{
    private const int Dimensions = 4;
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    [Fact]
    public async Task A_store_in_another_schema_starts_again_and_gets_later_columns()
    {
        var ct = TestContext.Current.CancellationToken;
        await ExecuteAsync("CREATE SCHEMA ext; CREATE EXTENSION vector SCHEMA ext; CREATE SCHEMA tenant_a; CREATE SCHEMA \"Tenant B\"", ct);

        foreach (var (schema, path) in new[] { ("tenant_a", "tenant_a,ext"), ("Tenant B", "\"Tenant B\",ext") })
        {
            var connectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { SearchPath = path }.ConnectionString;
            await using (var first = Start(connectionString))
                await first.GetRequiredService<IVectorStore>().StoreAsync(Chunk("c1", "doc-1", schema), ct);

            // A database an earlier version created: a column the model has and the table lacks, and a narrower one.
            await ExecuteAsync($"ALTER TABLE \"{schema}\".vectors DROP COLUMN \"VectorSpaceRevision\"; ALTER TABLE \"{schema}\".vectors ALTER COLUMN \"DocumentId\" TYPE varchar(50)", ct);

            await using var second = Start(connectionString);
            var store = second.GetRequiredService<IVectorStore>();
            (await store.GetAsync("c1", ct))!.Content.Should().Be(schema);
            await store.StoreAsync(Chunk("c2", new string('d', 80), "long id"), ct);
            (await store.CountAsync(ct)).Should().Be(2, "the other schema's rows are not in this store");
        }
    }

    /// <summary>One schema per application, "public" still on the path: the store in "public" belongs to somebody else.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_creates_its_tables_leaves_one_further_down_the_search_path_alone(bool quantized)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var theirs = Start(_container.GetConnectionString(), quantized: quantized))
        await using (var scope = theirs.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IVectorStore>().StoreAsync(Chunk("theirs", "doc-1", "theirs"), ct);
        await ExecuteAsync("CREATE SCHEMA mine", ct);
        var path = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { SearchPath = "mine,public" }.ConnectionString;

        for (var start = 0; start < 2; start++)
        {
            await using var provider = Start(path, quantized: quantized);
            await using var scope = provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IVectorStore>();
            (await store.CountAsync(ct)).Should().Be(start);
            await store.StoreAsync(Chunk("mine", "doc-1", "mine"), ct);
            (await store.GetByDocumentIdAsync("doc-1", ct)).Select(c => c.Content).Should().Equal("mine");
        }

        (await ScalarAsync("SELECT count(*) FROM public.vectors", ct)).Should().Be(1L);

        // A schema somebody else manages is used wherever the path finds it.
        await ExecuteAsync("CREATE SCHEMA empty", ct);
        var elsewhere = new NpgsqlConnectionStringBuilder(path) { SearchPath = "empty,public" }.ConnectionString;
        await using var external = Start(elsewhere, configure: o => o.AutoMigrate = false, quantized: quantized);
        await using var externalScope = external.CreateAsyncScope();
        (await externalScope.ServiceProvider.GetRequiredService<IVectorStore>().GetAsync("theirs", ct))!.Content.Should().Be("theirs");
    }

    /// <summary>Two stores that switch to one model give its table one name, so each has to look for, and drop, its own.</summary>
    [Fact]
    public async Task An_embedding_space_of_a_store_further_down_the_search_path_is_neither_read_nor_dropped()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new EmbeddingIdentity { Provider = "p", Model = "a", Dimension = Dimensions };
        var second = new EmbeddingIdentity { Provider = "p", Model = "b", Dimension = Dimensions };
        await ExecuteAsync("CREATE SCHEMA mine", ct);
        var path = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { SearchPath = "mine,public" }.ConnectionString;
        await using var theirProvider = Start(_container.GetConnectionString());
        await using var myProvider = Start(path);
        var theirs = theirProvider.GetRequiredService<IVectorStore>();
        var mine = myProvider.GetRequiredService<IVectorStore>();
        foreach (var store in new[] { theirs, mine })
        {
            store.BindIdentity(first);
            await store.StoreAsync(Chunk("c1", "doc-1", "text"), ct);
        }

        await theirs.StoreInSpaceAsync(second, [Chunk("c1", "doc-1", "text")], ct);
        (await mine.GetChunkIdsMissingFromSpaceAsync(second, 10, ct)).Should().Equal("c1");

        await mine.StoreInSpaceAsync(second, [], ct);
        var table = (string)(await ScalarAsync("SELECT tablename::text FROM pg_tables WHERE schemaname = 'mine' AND tablename LIKE 'vectors\\_%'", ct))!;
        await ExecuteAsync($"DROP TABLE mine.\"{table}\"", ct); // recorded, its creation interrupted
        (await mine.DropEmbeddingSpaceAsync(second, ct)).Should().BeTrue();

        (await ScalarAsync($"SELECT count(*) FROM public.\"{table}\"", ct)).Should().Be(1L);
    }

    [Fact]
    public async Task Overlapping_deletes_do_not_fail()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = Start(_container.GetConnectionString());
        var store = provider.GetRequiredService<IVectorStore>();

        for (var round = 0; round < 10; round++)
        {
            await store.StoreBatchAsync(Enumerable.Range(0, 20).Select(i => Chunk($"c{i}", "doc-1", "text")), ct);
            var deleted = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => i % 2 == 0
                ? store.DeleteByDocumentIdAsync("doc-1", ct)
                : store.DeleteAsync("c3", ct)));
            deleted.Should().Contain(true);
            (await store.CountAsync(ct)).Should().Be(0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overlapping_replacements_leave_one_version_and_a_reader_never_sees_two_or_none(bool quantized)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = Start(_container.GetConnectionString(), quantized: quantized);
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IVectorStore>();
        const int chunksPerVersion = 5;
        await store.ReplaceDocumentsAsync(["doc-1"], Version(0), ct);

        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reads = 0;
        var reader = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                var seen = (await store.GetByDocumentIdAsync("doc-1", ct)).Select(c => c.Content).ToList();
                seen.Should().HaveCount(chunksPerVersion);
                seen.Distinct().Should().ContainSingle("a read sees one whole version");
                reads++;
            }
        }, ct);

        await Task.WhenAll(Enumerable.Range(1, 40).Select(v => store.ReplaceDocumentsAsync(["doc-1"], Version(v), ct)));
        await done.CancelAsync();
        await reader;

        reads.Should().BePositive();
        (await store.CountAsync(ct)).Should().Be(chunksPerVersion);
        if (store is IQuantizedVectorStore quantizedStore)
            (await quantizedStore.GetQuantizedStatsAsync(ct)).QuantizedChunkCount.Should().Be(chunksPerVersion);

        static List<DocumentChunk> Version(int v) =>
            [.. Enumerable.Range(0, chunksPerVersion).Select(i => Chunk($"v{v}-{i}", "doc-1", $"version {v}"))];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replacement_that_fails_changes_nothing_and_one_that_reuses_ids_updates_them(bool quantized)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = Start(_container.GetConnectionString(), quantized: quantized);
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IVectorStore>();
        await store.StoreBatchAsync([Chunk("a", "doc-1", "old"), Chunk("b", "doc-2", "other")], ct);

        var wrongSize = Chunk("c", "doc-1", "new");
        wrongSize.Embedding = [1f, 0f];
        await FluentActions.Awaiting(() => store.ReplaceDocumentsAsync(["doc-1"], [Chunk("a", "doc-1", "new"), wrongSize], ct)).Should().ThrowAsync<Exception>();
        (await store.GetAsync("a", ct))!.Content.Should().Be("old");

        var ids = await store.ReplaceDocumentsAsync(["doc-1"], [Chunk("a", "doc-1", "first"), Chunk("b", "doc-1", "moved"), Chunk("a", "doc-1", "last")], ct);
        ids.Should().Equal("a", "b", "a");
        (await store.GetByDocumentIdAsync("doc-1", ct)).Select(c => c.Content).Should().BeEquivalentTo("last", "moved");
        (await store.GetByDocumentIdAsync("doc-2", ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_default_finds_more_of_the_nearest_rows_than_strict_order_when_topK_is_large()
    {
        // topK 50 asks the index for 150 rows, past the 40 candidates of one scan round, so the scan has to continue.
        const int dimensions = 64, rows = 3_000, questions = 20, topK = 50;
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(11);
        var vectors = Enumerable.Range(0, rows).Select(_ => Random(random)).ToList();
        await using (var provider = Start(_container.GetConnectionString(), dimensions))
        {
            await provider.GetRequiredService<IVectorStore>().ReplaceDocumentsAsync([], [.. vectors.Select((v, i) => new DocumentChunk
            {
                Id = $"r{i}", DocumentId = $"d{i}", Content = "row", Embedding = v, Metadata = [],
            })], ct);
        }

        await ExecuteAsync("ANALYZE vectors", ct);
        var queries = Enumerable.Range(0, questions).Select(_ => Random(random)).ToList();

        var strict = await FoundAsync(o => o.HnswIterativeScan = HnswIterativeScan.StrictOrder);
        var byDefault = await FoundAsync(_ => { });

        TestContext.Current.SendDiagnosticMessage($"strict {strict}, default {byDefault} of {questions * topK}");
        byDefault.Should().BeGreaterThan(strict).And.BeGreaterThan(900);

        async Task<int> FoundAsync(Action<PostgreSQLOptions> tune)
        {
            await using var provider = Start(_container.GetConnectionString(), dimensions, tune);
            var store = provider.GetRequiredService<IVectorStore>();
            var found = 0;
            foreach (var query in queries)
            {
                var nearest = vectors.Select((v, i) => (Id: $"r{i}", Score: v.Zip(query, (a, b) => a * b).Sum()))
                    .OrderByDescending(x => x.Score).Take(topK).Select(x => x.Id).ToHashSet();
                var results = (await store.SearchAsync(query, topK, -1f, cancellationToken: ct)).ToList();
                results.Should().HaveCount(topK);
                found += results.Count(r => nearest.Contains(r.Id));
            }

            return found;
        }

        static float[] Random(Random random)
        {
            var vector = Enumerable.Range(0, dimensions).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray();
            var length = MathF.Sqrt(vector.Sum(x => x * x));
            return [.. vector.Select(x => x / length)];
        }
    }

    private static DocumentChunk Chunk(string id, string documentId, string content) => new()
    {
        Id = id,
        DocumentId = documentId,
        Content = content,
        Embedding = [1f, 0f, 0f, 0f],
        Metadata = [],
    };

    private static ServiceProvider Start(string connectionString, int dimensions = Dimensions, Action<PostgreSQLOptions>? configure = null, bool quantized = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (quantized)
            services.AddPostgreSQLQuantizedVectorStore(Configure);
        else
            services.AddPostgreSQLVectorStore(Configure);
        var provider = services.BuildServiceProvider();
        foreach (var initializer in provider.GetServices<IStorageInitializer>())
            initializer.InitializeSync(provider);
        return provider;

        void Configure(PostgreSQLOptions options)
        {
            options.ConnectionString = connectionString;
            options.EmbeddingDimensions = dimensions;
            configure?.Invoke(options);
        }
    }

    private async Task<object?> ScalarAsync(string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(ct);
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
