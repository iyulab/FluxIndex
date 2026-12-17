using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.SDK;
using FluxIndex.Storage.PostgreSQL.KeywordSearch;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// An operation that holds a pooled connection while it waits for a second one deadlocks as soon as as many operations
/// overlap as the pool has connections. No operation does, so a pool of any size serves any number of callers: they
/// only wait their turn. A pool of one connection shows a second rental without needing the overlap.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class SmallConnectionPoolTests : IAsyncLifetime
{
    private const string ApplicationName = "small-pool";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 16)]
    [InlineData(2, 30)]
    [InlineData(4, 16)]
    public async Task Overlapping_deletes_writes_and_searches_complete_on_a_new_database(int maxPoolSize, int callers)
    {
        using var context = (FluxIndexContext)Build(maxPoolSize);

        await Task.WhenAll(Enumerable.Range(0, callers).Select(i => Task.Run(async () =>
        {
            await context.Indexer.DeleteByDocumentIdAsync($"doc-{i}", Ct);
            await context.Indexer.IndexDocumentAsync($"shared words and fresh{i} only{i} here", $"doc-{i}", cancellationToken: Ct);
            (await context.HybridSearchAsync($"fresh{i}", $"fresh{i}", cancellationToken: Ct)).Should().NotBeEmpty();
        }, Ct)));

        (await CountAsync("SELECT count(*) FROM bm25_chunks")).Should().Be(callers, "every document has its keyword entry");
        (await CountAsync("SELECT count(*) FROM vectors")).Should().Be(callers);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 16)]
    public async Task Overlapping_deletes_and_replacements_of_stored_documents_complete(int maxPoolSize, int callers)
    {
        using var context = (FluxIndexContext)Build(maxPoolSize);
        for (var i = 0; i < callers * 2; i++)
            await context.Indexer.IndexDocumentAsync($"shared words and old{i}", $"doc-{i}", cancellationToken: Ct);

        await Task.WhenAll(Enumerable.Range(0, callers * 2).Select(i => Task.Run(async () =>
        {
            if (i % 2 == 0)
                await context.Indexer.DeleteByDocumentIdAsync($"doc-{i}", Ct);
            else
                await context.Indexer.IndexDocumentAsync($"shared words and new{i}", $"doc-{i}", cancellationToken: Ct);
        }, Ct)));

        (await CountAsync("SELECT count(*) FROM vectors")).Should().Be(callers);
        (await CountAsync("SELECT count(*) FROM bm25_chunks WHERE content LIKE '%new%'")).Should().Be(callers);
        (await CountAsync("SELECT count(*) FROM bm25_chunks")).Should().Be(callers);
    }

    [Fact]
    public async Task Deleting_by_filter_needs_one_connection()
    {
        using var service = Service(ConnectionString(1), new PrefixAnalyzer("a"));
        var chunk = Chunk("one", "doc-one");
        chunk.Metadata = new Dictionary<string, object> { ["tenant"] = "t1" };
        await service.IndexChunksAsync([chunk, Chunk("two", "doc-two")], Ct);

        (await service.DeleteByFilterAsync(new Dictionary<string, object> { ["tenant"] = "t1" }, Ct)).Should().Be(1);

        (await CountAsync("SELECT count(*) FROM bm25_chunks")).Should().Be(1);
    }

    /// <summary>The stores of one context draw from one pool, so the size in the connection string is the context's ceiling.</summary>
    [Fact]
    public async Task Maximum_pool_size_bounds_the_connections_of_the_whole_context()
    {
        const int maxPoolSize = 3;
        using var context = (FluxIndexContext)Build(maxPoolSize);
        using var done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var highest = 0L;
        var watch = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
                highest = Math.Max(highest, await CountAsync($"SELECT count(*) FROM pg_stat_activity WHERE application_name = '{ApplicationName}'"));
        }, Ct);

        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
        {
            await context.Indexer.IndexDocumentAsync($"shared words and fresh{i} here", $"doc-{i}", cancellationToken: Ct);
            await context.HybridSearchAsync("shared", "shared", cancellationToken: Ct);
        }, Ct)));
        await done.CancelAsync();
        await watch;

        highest.Should().BeInRange(1, maxPoolSize);
    }

    /// <summary>A reassignment and a rebuild learn their terms inside the transaction, after the chunks are locked.</summary>
    [Fact]
    public async Task A_rebuild_and_a_reassignment_that_register_new_terms_need_one_connection()
    {
        var connectionString = ConnectionString(1);
        using (var before = Service(connectionString, new PrefixAnalyzer("a")))
        {
            await before.IndexChunksAsync([Chunk("one", "doc-one"), Chunk("two", "doc-two")], Ct);
        }

        using var after = Service(connectionString, new PrefixAnalyzer("b"));
        await after.EnsureSchemaAsync(Ct);
        await after.ReassignDocumentAsync("doc-one", "doc-moved", new Dictionary<string, string> { ["one"] = "moved" }, cancellationToken: Ct);
        await after.WaitForMaintenanceAsync(Ct);

        (await CountAsync("SELECT count(*) FROM bm25_terms WHERE term LIKE 'a%'")).Should().Be(0);
        (await CountAsync("SELECT count(*) FROM bm25_terms WHERE term LIKE 'b%' AND document_frequency = 2")).Should().Be(2);
        (await CountAsync("SELECT count(*) FROM bm25_chunks WHERE document_id = 'doc-moved'")).Should().Be(1);
    }

    private static PostgresKeywordSearchService Service(string connectionString, ITextAnalyzer analyzer) =>
        new(connectionString, NullLogger<PostgresKeywordSearchService>.Instance, analyzer);

    private static DocumentChunk Chunk(string id, string documentId)
    {
        var chunk = DocumentChunk.Create(documentId, "hello world", 0, 1);
        chunk.Id = id;
        return chunk;
    }

    private string ConnectionString(int maxPoolSize) => new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
    {
        MaxPoolSize = maxPoolSize,
        ApplicationName = ApplicationName,
    }.ConnectionString;

    private IFluxIndexContext Build(int maxPoolSize) => FluxIndexContext.CreateBuilder()
        .UsePostgreSQL(ConnectionString(maxPoolSize))
        .AddPostgreSQLStorage()
        .UseEmbeddingService(new ConstantEmbeddingService())
        .WithSearchOptions(defaultMaxResults: 10, defaultMinScore: 0f)
        .SuppressStartupMessages()
        .Build();

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed class PrefixAnalyzer(string prefix) : ITextAnalyzer
    {
        public string Identity => $"test-prefix-{prefix}";

        public IEnumerable<string> Tokenize(string text) =>
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => prefix + word).ToList();
    }

    private sealed class ConstantEmbeddingService : IEmbeddingService
    {
        private static readonly float[] Vector = [1f, 0f, 0f, 0f];

        public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult(Vector.ToArray());
        public Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
            => Task.FromResult(texts.Select(_ => Vector.ToArray()));
        public int GetEmbeddingDimension() => Vector.Length;
        public string GetModelName() => "test-constant";
        public EmbeddingIdentity GetIdentity() => new() { Provider = "Test", Model = "test-constant", Dimension = Vector.Length };
    }
}
