using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.KeywordSearch;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Storage.PostgreSQL.KeywordSearch;
using FluxIndex.Storage.SQLite.KeywordSearch;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests.KeywordSearch;

/// <summary>
/// PostgreSQL picks the best chunks itself and sends only those. Which chunks come back, with which scores, has to be what the
/// implementation that reads every posting (SQLite) returns — for a condition applied before the ranking, one tested after it,
/// and none.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class PostgresKeywordRankingInDatabaseTests : IAsyncLifetime
{
    private static readonly string[] Words =
        ["pump", "valve", "press", "motor", "sensor", "relay", "gasket", "filter", "bearing", "coupling", "점검", "교체"];

    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();
    private readonly string _sqlitePath = Path.Combine(Path.GetTempPath(), $"fluxindex-rank-{Guid.NewGuid():N}.db");

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await _container.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearPool(new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_sqlitePath}"));
        try { File.Delete(_sqlitePath); } catch (IOException) { }
    }

    /// <summary>
    /// 600 chunks. Every sixth is long, holds "pump" once and belongs to the site "last", so for "pump" that whole site ranks
    /// behind the 500 others.
    /// </summary>
    private static DocumentChunk[] Corpus()
    {
        var random = new Random(7);
        return [.. Enumerable.Range(0, 600).Select(i =>
        {
            var last = i % 6 == 0;
            var words = Enumerable.Range(0, last ? 200 + (i / 6) : random.Next(8, 60))
                .Select(_ => last ? $"w{random.Next(4000)}" : Words[(int)(Words.Length * random.NextDouble() * random.NextDouble())]);
            var chunk = DocumentChunk.Create($"doc-{i / 4}", $"pump {string.Join(' ', words)}", i % 4, 4);
            chunk.Metadata = new Dictionary<string, object>
            {
                ["site"] = last ? "last" : "main",
                ["line"] = i % 40,
                ["title"] = random.Next(5) == 0 ? "motor manual" : $"note {i}",
            };
            return chunk;
        })];
    }

    public static TheoryData<string, string, int> Searches()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var query in (string[])["pump", "motor sensor", "relay 점검 교체", "motor motor manual gasket", "absentword"])
        {
            foreach (var condition in (string[])["none", "wide", "last", "narrow", "wide+narrow", "document", "documents", "long list", "nothing"])
                data.Add(query, condition, condition is "last" ? 7 : 15);
        }

        data.Add("pump", "last", 250);
        return data;
    }

    private static KeywordSearchOptions Options(string condition, int count) => condition switch
    {
        "none" => new() { MaxResults = count },
        "wide" => new() { MaxResults = count, MetadataFilter = Of("site", "main") },
        "last" => new() { MaxResults = count, MetadataFilter = Of("site", "last") },
        "narrow" => new() { MaxResults = count, MetadataFilter = Of("line", 7) },
        "wide+narrow" => new() { MaxResults = count, MetadataFilter = new Dictionary<string, object> { ["site"] = "main", ["line"] = 7 } },
        "document" => new() { MaxResults = count, DocumentIdFilter = "doc-9" },
        "documents" => new() { MaxResults = count, MetadataFilter = Of("document_id", new[] { "doc-9", "doc-10" }) },
        "long list" => new() { MaxResults = count, MetadataFilter = Of("line", Enumerable.Range(1, 3000).ToArray()) },
        _ => new() { MaxResults = count, MetadataFilter = Of("site", "elsewhere") },
    };

    private static Dictionary<string, object> Of(string key, object value) => new() { [key] = value };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDatabaseRanking_ReturnsWhatReadingEveryPostingReturns(bool withFields)
    {
        var ct = TestContext.Current.CancellationToken;
        var fields = withFields ? null : KeywordFieldOptions.None;
        using var sqlite = new SQLiteKeywordSearchService(
            $"Data Source={_sqlitePath}", NullLogger<SQLiteKeywordSearchService>.Instance, analyzer: null, fields);
        // The least is lowered so that 5 % of 600 chunks decides which conditions are tested after the ranking.
        using var postgres = new PostgresKeywordSearchService(
            _container.GetConnectionString(), NullLogger<PostgresKeywordSearchService>.Instance, analyzer: null, fields) { NarrowLeast = 1 };
        var corpus = Corpus();
        await sqlite.IndexChunksAsync(corpus, ct);
        await postgres.IndexChunksAsync(corpus, ct);

        var found = 0;
        foreach (var row in Searches())
        {
            var (query, condition, count) = row.Data;
            var because = $"of «{query}» with the condition {condition}";
            var expected = await sqlite.SearchAsync(query, Options(condition, count), ct);
            var actual = await postgres.SearchAsync(query, Options(condition, count), ct);
            // Chunks with one score may stand in either order, and either may be the last that fits: the scores by rank have to
            // agree, and each chunk's own score has to be the one every posting gives it.
            actual.Select(r => Math.Round(r.Score, 9)).Should().Equal(expected.Select(r => Math.Round(r.Score, 9)), because);
            var all = (await sqlite.SearchAsync(query, Options(condition, corpus.Length), ct)).ToDictionary(r => r.Chunk.Id, StringComparer.Ordinal);
            foreach (var result in actual)
            {
                all.Should().ContainKey(result.Chunk.Id, because);
                result.Score.Should().BeApproximately(all[result.Chunk.Id].Score, 1e-9, because);
                result.TermFrequencies.Should().BeEquivalentTo(all[result.Chunk.Id].TermFrequencies, because);
            }

            found += actual.Count;
        }

        found.Should().BeGreaterThan(300, "searches that all find nothing would agree too");
        (await postgres.SearchAsync("pump", Options("last", 7), ct)).Should().HaveCount(7).And.OnlyContain(r => (string)r.Chunk.Metadata!["site"] == "last");
    }

    [Fact]
    public async Task MoreResultsThanTheDatabaseRanksFor_AreStillAllReturned()
    {
        var ct = TestContext.Current.CancellationToken;
        using var postgres = new PostgresKeywordSearchService(
            _container.GetConnectionString(), NullLogger<PostgresKeywordSearchService>.Instance);
        await postgres.IndexChunksAsync(Corpus(), ct);

        (await postgres.SearchAsync("pump", Options("none", int.MaxValue), ct)).Should().HaveCount(600);
        (await postgres.SearchAsync("pump", Options("wide", 5_000), ct)).Should().HaveCount(500);
    }
}
