using AwesomeAssertions;
using FluxIndex.Core.Application.Services.KeywordSearch;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Storage.SQLite.KeywordSearch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests.KeywordSearch;

/// <summary>
/// A keyword-index write must cost what it writes, not the size of the index. Two statements used to
/// read the whole posting tables on every write — the document-frequency update (a term filter the
/// planner did not push into a <c>UNION ALL</c>) and the statistics recount — so indexing a vault entry
/// by entry cost its square. The plan is asserted rather than a duration: a timing threshold tells a
/// slow machine from a slow query only by luck.
/// </summary>
[Collection("SQLite Tests")]
public sealed class SQLiteKeywordWriteCostTests : IDisposable
{
    private static readonly KeywordFieldOptions TitleField = new() { Fields = [new KeywordField("title")] };

    private readonly List<string> _paths = [];

    private string NewPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fluxindex-kw-cost-{Guid.NewGuid():N}.db");
        _paths.Add(path);
        return path;
    }

    private static SQLiteKeywordSearchService Create(string path, KeywordFieldOptions? fields) =>
        new($"Data Source={path}", NullLogger<SQLiteKeywordSearchService>.Instance, analyzer: null, fields);

    private static DocumentChunk Chunk(string id, string content, string? title = null)
    {
        var chunk = DocumentChunk.Create("doc-" + id, content, 0, 1);
        chunk.Id = id;
        if (title is not null)
            chunk.Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { ["title"] = title };
        return chunk;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DocumentFrequencyUpdate_ReadsPostingsByTermId_NeverTheWholeTable(bool withField)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = NewPath();
        using (var service = Create(path, withField ? TitleField : KeywordFieldOptions.None))
            await service.IndexChunksAsync([Chunk("1", "alpha beta", "gamma"), Chunk("2", "beta delta", "alpha")], ct);

        var fieldPredicate = withField ? "f.field IN ('title')" : null;
        var current = await PlanAsync(path, RelationalKeywordSearchService.BuildDocumentFrequencyUpdateSql(fieldPredicate, "bm25_terms.id IN (1, 2)"), ct);

        // The control: the statement this replaced, on the same database. It must show the scan, or a
        // clean plan above would only mean the check cannot see one.
        var replaced = await PlanAsync(path, """
            UPDATE bm25_terms
            SET document_frequency =
                (SELECT COUNT(DISTINCT u.chunk_id) FROM (
                    SELECT chunk_id, term_id FROM bm25_postings
                    UNION ALL SELECT chunk_id, term_id FROM bm25_field_postings WHERE field IN ('title')) u
                 WHERE u.term_id = bm25_terms.id)
            WHERE bm25_terms.id IN (1, 2);
            """, ct);
        replaced.Should().Contain(step => step.StartsWith("SCAN", StringComparison.Ordinal),
            "the control statement reads the posting tables in full; if this fails the plan check is blind");

        current.Should().NotBeEmpty();
        current.Where(step => step.StartsWith("SCAN", StringComparison.Ordinal)).Should().BeEmpty(
            $"every table the update touches is reached through an index; plan was: {string.Join(" | ", current)}");
    }

    [Fact]
    public async Task IncrementalStatistics_MatchARecountFromTheRows_AfterReplaceDeleteAndEmptying()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = NewPath();
        using var service = Create(path, TitleField);

        await service.IndexChunksAsync(
        [
            Chunk("1", "alpha beta gamma alpha", "first title"),
            Chunk("2", "beta gamma delta", "second"),
            Chunk("3", "alpha delta epsilon zeta eta"),
            Chunk("4", "theta iota", "a much longer title than the others"),
        ], ct);
        await service.IndexChunkAsync(Chunk("2", "beta", "second title now longer"), ct);            // replace, shorter body
        await service.IndexChunkAsync(Chunk("3", "alpha delta epsilon zeta eta kappa", "gains a title"), ct); // replace, gains a field
        await service.IndexChunkAsync(Chunk("4", "theta iota"), ct);                                    // replace, loses its field
        await service.DeleteChunkAsync("1", ct);
        await service.IndexChunkAsync(Chunk("5", "lambda mu nu", "fifth"), ct);

        var incremental = await ReadStatisticsAsync(path, ct);
        await service.OptimizeIndexAsync(ct); // recounts from the rows
        var recounted = await ReadStatisticsAsync(path, ct);

        incremental["total_documents"].Should().Be(4);
        incremental.Should().BeEquivalentTo(recounted, "statistics moved by deltas must equal statistics derived from the rows");
    }

    [Fact]
    public async Task AStoreWithoutTheTotals_IsRecountedOnTheNextWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = NewPath();
        using var service = Create(path, TitleField);
        await service.IndexChunksAsync([Chunk("1", "alpha beta", "one"), Chunk("2", "beta gamma delta", "two words")], ct);

        // What an index written by an earlier release holds: the averages, none of the totals.
        await ExecuteAsync(path, "DELETE FROM bm25_statistics WHERE key = 'total_doc_length' OR key LIKE 'field_%'", ct);

        await service.IndexChunkAsync(Chunk("3", "epsilon", "three"), ct);

        var statistics = await ReadStatisticsAsync(path, ct);
        statistics["total_documents"].Should().Be(3);
        statistics["total_doc_length"].Should().Be(6);
        statistics["avg_doc_length"].Should().Be(2);
        statistics["field_doc_count:title"].Should().Be(3);
        statistics["field_total_length:title"].Should().Be(4);
    }

    [Fact]
    public async Task ReindexingAChunkToContentWithNoTerms_RemovesItsOldPostings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var service = Create(NewPath(), KeywordFieldOptions.None);
        await service.IndexChunksAsync([Chunk("1", "alpha beta"), Chunk("2", "gamma")], ct);

        await service.IndexChunkAsync(Chunk("1", "--- ... !!!"), ct); // non-empty, but no terms

        (await service.SearchAsync("alpha", cancellationToken: ct)).Should().BeEmpty(
            "the chunk no longer holds that text, so its old postings must not keep matching");
        (await service.SearchAsync("gamma", cancellationToken: ct)).Should().ContainSingle();
    }

    /// <summary>
    /// Existing terms are looked up by their text, sent to SQLite as one JSON array. A term that came back different
    /// from that round trip would not be found, and the batch would fail as if a concurrent cleanup had removed it.
    /// </summary>
    [Fact]
    public async Task TermsOutsideAscii_AreFoundAgain_WhenALaterBatchWritesThem()
    {
        var ct = TestContext.Current.CancellationToken;
        using var service = new SQLiteKeywordSearchService(
            $"Data Source={NewPath()}", NullLogger<SQLiteKeywordSearchService>.Instance, CjkBigramTextAnalyzer.Instance, KeywordFieldOptions.None);
        const string text = "검색어 \U00020000\U00020001\U00020002 café naïve";

        await service.IndexChunksAsync([Chunk("1", text)], ct);
        await service.IndexChunksAsync([Chunk("2", text)], ct);

        (await service.SearchAsync("검색어", cancellationToken: ct)).Should().HaveCount(2);
        (await service.SearchAsync("\U00020000\U00020001", cancellationToken: ct)).Should().HaveCount(2);
        (await service.SearchAsync("café", cancellationToken: ct)).Should().HaveCount(2);
    }

    /// <summary>
    /// A batch exists to be cheaper than its chunks written one by one. The set writes used to bind thousands of named
    /// parameters per statement, which SQLite resolves by scanning the statement's names, so a 10,000-chunk batch took
    /// several times longer than writing the same chunks one transaction at a time. Compares the run against itself.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public async Task OneLargeBatch_IsNoSlowerThanTheSameChunksOneAtATime()
    {
        var ct = TestContext.Current.CancellationToken;
        const int count = 6_000;
        var random = new Random(5);
        var words = Enumerable.Range(0, 800)
            .Select(_ => new string(Enumerable.Range(0, 2 + random.Next(3)).Select(_ => (char)(0xAC00 + random.Next(2000))).ToArray()))
            .ToArray();
        var chunks = Enumerable.Range(0, count).Select(i =>
        {
            var body = string.Join(' ', Enumerable.Range(0, 3 + random.Next(7))
                .Select(_ => words[(int)(words.Length * random.NextDouble() * random.NextDouble())]));
            var chunk = DocumentChunk.Create("doc-" + i, body, 0, 1);
            chunk.Id = "c" + i;
            chunk.Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { ["kind"] = "row", ["column"] = "칸" + random.Next(20) };
            return chunk;
        }).ToList();

        SQLiteKeywordSearchService InMemory() => new(
            $"Data Source=kw-batch-{Guid.NewGuid():N};Mode=Memory;Cache=Shared",
            NullLogger<SQLiteKeywordSearchService>.Instance, CjkBigramTextAnalyzer.Instance, KeywordFieldOptions.None);

        using var batched = InMemory();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await batched.ReplaceDocumentsAsync([.. chunks.Select(c => c.DocumentId)], chunks, ct);
        var batch = System.Diagnostics.Stopwatch.GetElapsedTime(started);

        using var single = InMemory();
        started = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var chunk in chunks)
            await single.ReplaceDocumentsAsync([chunk.DocumentId], [chunk], ct);
        var oneByOne = System.Diagnostics.Stopwatch.GetElapsedTime(started);

        var report = $"{count} chunks: one batch {batch.TotalMilliseconds:F0} ms, one at a time {oneByOne.TotalMilliseconds:F0} ms";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        batch.Should().BeLessThan(oneByOne, report);
    }

    /// <summary>
    /// The shape the plan test protects, measured: entries written one at a time, the way a repair or a
    /// folder scan writes them.
    /// </summary>
    [Fact]
    [Trait("Category", "Performance")]
    public async Task WritingEntryByEntry_CostsTheSamePerEntry_AsTheIndexGrows()
    {
        var random = new Random(7);
        var vocabulary = Enumerable.Range(0, 4000).Select(i => "term" + i).ToArray();
        DocumentChunk Entry(string id) => Chunk(
            id,
            string.Join(' ', Enumerable.Range(0, 70).Select(_ => vocabulary[random.Next(vocabulary.Length)])),
            "title " + vocabulary[random.Next(vocabulary.Length)]);

        using var small = Create(NewPath(), TitleField);
        using var large = Create(NewPath(), TitleField);

        await AssertAWriteCostsTheSameAsync(small, 150, large, 1_350, Entry, maxGrowth: 3);
    }

    /// <summary>
    /// The same shape on a corpus whose vocabulary is dominated by common terms: CJK bigrams over a small,
    /// skewed syllable set, so the most frequent terms have postings in a large share of the chunks. A write
    /// that rederives document frequency by counting each touched term's postings costs the corpus size here,
    /// so committing one document at a time grows quadratically; a write that moves the count by what it
    /// changed costs about the same at 6,000 documents as at 500.
    /// </summary>
    /// <remarks>
    /// In memory the measurement is the index's own work, and the bound is tight. On a WAL file it also
    /// includes the checkpoints that copy committed pages back into the database, whose cost grows with the
    /// posting trees whatever the index does (1.4-2.5x from 500 to 6,000 documents over repeated runs), so the
    /// bound there only catches gross growth beyond that.
    /// </remarks>
    [Theory]
    [Trait("Category", "Performance")]
    [InlineData(false, 1.5)]
    [InlineData(true, 5.0)]
    public async Task CommittingOneDocumentAtATime_OverCommonCjkTerms_CostsTheSamePerDocument_AsTheIndexGrows(bool onFile, double maxGrowth)
    {
        var random = new Random(11);
        var syllables = Enumerable.Range(0, 60).Select(i => (char)(0xAC00 + i * 28)).ToArray();
        DocumentChunk Document(string id) => Chunk(id, string.Join(' ', Enumerable.Range(0, 40).Select(_ =>
            new string(Enumerable.Range(0, 2 + random.Next(4))
                .Select(_ => syllables[(int)(syllables.Length * Math.Pow(random.NextDouble(), 3))]).ToArray()))));

        async Task<SQLiteKeywordSearchService> OpenAsync()
        {
            var connectionString = $"Data Source=kw-cost-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            if (onFile)
            {
                var path = NewPath();
                await ExecuteAsync(path, "PRAGMA journal_mode=WAL", TestContext.Current.CancellationToken);
                connectionString = $"Data Source={path}";
            }

            return new(connectionString, NullLogger<SQLiteKeywordSearchService>.Instance, CjkBigramTextAnalyzer.Instance, KeywordFieldOptions.None);
        }

        using var small = await OpenAsync();
        using var large = await OpenAsync();

        await AssertAWriteCostsTheSameAsync(small, 500, large, 6_000, Document, maxGrowth);
    }

    /// <summary>
    /// Fills one index with a few entries and one with many, then writes the same entries to both in turn and compares what a
    /// write cost. In turn, because the two were once measured minutes apart in one growing index: another program starting in
    /// between made the later writes slow, and the test read that as growth. The median, because a single write that waits for
    /// the disk outweighs a whole window.
    /// </summary>
    private static async Task AssertAWriteCostsTheSameAsync(
        SQLiteKeywordSearchService small, int fewEntries, SQLiteKeywordSearchService large, int manyEntries,
        Func<string, DocumentChunk> entry, double maxGrowth)
    {
        const int writes = 150;
        var ct = TestContext.Current.CancellationToken;
        await small.IndexChunksAsync([.. Enumerable.Range(0, fewEntries).Select(i => entry("base" + i))], ct);
        await large.IndexChunksAsync([.. Enumerable.Range(0, manyEntries).Select(i => entry("base" + i))], ct);

        var smallCost = new List<double>(writes);
        var largeCost = new List<double>(writes);
        for (var i = 0; i < writes; i++)
        {
            var next = entry("c" + i);
            // Each goes first in every other round, so neither always pays for what the other left behind.
            if (i % 2 == 0)
            {
                smallCost.Add(await WriteAsync(small, next));
                largeCost.Add(await WriteAsync(large, next));
            }
            else
            {
                largeCost.Add(await WriteAsync(large, next));
                smallCost.Add(await WriteAsync(small, next));
            }
        }

        var few = Median(smallCost);
        var many = Median(largeCost);
        var report = $"{fewEntries} entries: {few:F2} ms/write, {manyEntries}: {many:F2} ms/write";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        many.Should().BeLessThan(few * maxGrowth, $"the cost of a write must not grow with the index ({report})");

        async Task<double> WriteAsync(SQLiteKeywordSearchService service, DocumentChunk chunk)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            await service.IndexChunkAsync(chunk, ct);
            return System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        static double Median(List<double> values)
        {
            values.Sort();
            return values[values.Count / 2];
        }
    }

    private static async Task<List<string>> PlanAsync(string path, string sql, CancellationToken ct)
    {
        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        var steps = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            steps.Add(reader.GetString(3));
        return steps;
    }

    private static async Task<Dictionary<string, double>> ReadStatisticsAsync(string path, CancellationToken ct)
    {
        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM bm25_statistics";
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            values[reader.GetString(0)] = reader.GetDouble(1);
        return values;
    }

    private static async Task ExecuteAsync(string path, string sql, CancellationToken ct)
    {
        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }

    public void Dispose()
    {
        FluxIndex.Tests.Shared.SqliteTestPools.Release(_paths);
        foreach (var path in _paths)
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
