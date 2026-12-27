using System.Text;
using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Storage.SQLite.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

/// <summary>
/// What a delete leaves in the database file. SQLite only marks the space of a deleted row as free, and a full-text index
/// only notes that a row is gone, so without the settings under test the words of a deleted document stay readable in the
/// file for as long as nothing overwrites them.
/// </summary>
[Collection("SQLite Tests")]
public sealed class DeletedTextTests : IDisposable
{
    // One word per document that appears nowhere else, long enough that a match in the raw bytes is no accident.
    private static readonly string[] RareWords =
        ["zorquimbalt", "plennivarsk", "quoxtrelbin", "wuzzfandrel", "krimblotzen", "yaffletoruk", "drovinquaze", "smeltharbix"];

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"fluxindex_deleted_{Guid.NewGuid():N}.db");

    [Fact]
    public async Task ADeletedDocument_LeavesNoWordInTheFile()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync(async (store, keyword, ct) =>
        {
            await IndexAsync(store, keyword, ct);
            Checkpoint();
            WordsInFile().Should().BeEquivalentTo(RareWords, "the words are readable while the documents exist");
            var vector = FirstStoredVector();
            ReadFile().AsSpan().IndexOf(vector).Should().BePositive();

            await store.DeleteByDocumentIdAsync("doc-0", ct);
            await keyword.DeleteByDocumentIdAsync("doc-0", ct);
            Checkpoint();

            WhereIs(RareWords[0]).Should().BeEmpty();
            WordsInFile().Should().BeEquivalentTo(RareWords[1..]);
            ReadFile().AsSpan().IndexOf(vector).Should().Be(-1, "text can be guessed back from its embedding");
        });
    }

    [Fact]
    public async Task ADeleteByFilter_LeavesNoWordInTheFile()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync(async (store, keyword, ct) =>
        {
            await IndexAsync(store, keyword, ct);

            await store.DeleteByFilterAsync(new Dictionary<string, object> { ["scope"] = "s" }, ct);
            await keyword.DeleteByFilterAsync(new Dictionary<string, object> { ["scope"] = "s" }, ct);
            Checkpoint();

            RareWords.SelectMany(WhereIs).Should().BeEmpty();
            WordsInFile().Should().BeEmpty();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplacedText_LeavesNoWordInTheFile(bool sameIds)
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync(async (store, keyword, ct) =>
        {
            await IndexAsync(store, keyword, ct);
            var next = new DocumentChunk { Id = sameIds ? "doc-0-3" : "next", DocumentId = "doc-0", ChunkIndex = 3, Content = "Nothing to see.", Embedding = [0f, 1f, 0f, 0f] };

            if (sameIds)
            {
                // Eleven of the twelve go first, so one text is left to replace in place.
                foreach (var c in Enumerable.Range(0, 12).Where(c => c != 3))
                    await store.DeleteAsync($"doc-0-{c}", ct);
                await store.StoreBatchAsync([next], ct);
            }
            else
            {
                await store.ReplaceDocumentsAsync(["doc-0"], [next], ct);
            }

            await keyword.DeleteByDocumentIdAsync("doc-0", ct);
            Checkpoint();

            WhereIs(RareWords[0]).Should().BeEmpty();
            WordsInFile().Should().BeEquivalentTo(RareWords[1..]);
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task TheFullTextIndex_StaysCorrectAndSecureAfterEitherWayOfDeleting(int documents)
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync(async (store, keyword, ct) =>
        {
            await IndexAsync(store, keyword, ct);

            // One chunk is less than the share that makes merging cheaper; whole documents are more.
            if (documents == 1)
                await store.DeleteAsync("doc-3-3", ct);
            else
                await store.DeleteByFilterAsync(new Dictionary<string, object> { ["scope"] = "s" }, ct);

            Scalar("SELECT v FROM chunk_fts_config WHERE k = 'secure-delete'").Should().Be(1);
            Scalar("SELECT count(*) FROM chunk_fts WHERE chunk_fts MATCH 'krimblotzen'").Should().Be(documents == 1 ? 12 : 0);
            Scalar("SELECT count(*) FROM chunk_fts WHERE chunk_fts MATCH 'wuzzfandrel'").Should().Be(documents == 1 ? 11 : 0);
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO chunk_fts(chunk_fts, rank) VALUES('integrity-check', 1)";
            command.Invoking(c => c.ExecuteNonQuery()).Should().NotThrow("the index matches the stored texts");
        });
    }

    [Fact]
    public async Task AStoreWithTheUpdateTriggerOfAnEarlierVersion_GetsTheNewOne()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync((store, keyword, ct) => IndexAsync(store, keyword, ct));
        using (var connection = Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER chunk_fts_update; CREATE TRIGGER chunk_fts_update AFTER UPDATE ON vector_chunks BEGIN SELECT 1; END";
            command.ExecuteNonQuery();
        }

        await WithStoreAsync(async (store, _, ct) =>
        {
            var chunk = (await store.GetAsync("doc-1-1", ct))!;
            chunk.Content = "replacedtext";
            chunk.Embedding = [0f, 1f, 0f, 0f];
            await store.StoreBatchAsync([chunk], ct);
            Scalar("SELECT count(*) FROM chunk_fts WHERE chunk_fts MATCH 'replacedtext'").Should().Be(1);
            Scalar("SELECT count(*) FROM chunk_fts WHERE chunk_fts MATCH 'plennivarsk'").Should().Be(11);
        });
    }

    [Fact]
    public async Task AClear_LeavesNoWordOrVectorInTheFile()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync(async (store, keyword, ct) =>
        {
            await IndexAsync(store, keyword, ct);
            var vector = FirstStoredVector();

            await store.ClearAsync(ct);
            await keyword.ClearIndexAsync(ct);
            Checkpoint();

            WordsInFile().Should().BeEmpty();
            ReadFile().AsSpan().IndexOf(vector).Should().Be(-1);
        });
    }

    [Fact]
    public async Task ADeleteInAStoreThatKeptDeletedText_IsPurgedOnRequest()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        // What an earlier version left: every delete ran without overwriting.
        byte[] vector = [];
        await WithStoreAsync(async (store, keyword, ct) =>
        {
            await IndexAsync(store, keyword, ct);
            vector = FirstStoredVector();
            await store.DeleteByDocumentIdAsync("doc-0", ct);
            await keyword.DeleteByDocumentIdAsync("doc-0", ct);
        }, secureDelete: false);
        Checkpoint();
        WordsInFile().Should().Contain(RareWords[0], "this is what the setting is for");
        ReadFile().AsSpan().IndexOf(vector).Should().BePositive();

        await WithStoreAsync(async (store, _, ct) =>
        {
            (await SQLiteMaintenance.PurgeDeletedContentAsync($"Data Source={_path}", ct)).Should().BeTrue();

            WhereIs(RareWords[0]).Should().BeEmpty();
            WordsInFile().Should().BeEquivalentTo(RareWords[1..]);
            ReadFile().AsSpan().IndexOf(vector).Should().Be(-1);
            new FileInfo(_path + "-wal").Length.Should().Be(0);
            (await store.GetByDocumentIdAsync("doc-1", ct)).Should().HaveCount(12);
            var nearest = await store.SearchAsync([1f, 0.73f * 3, 5f, 0.41f * 3], topK: 1, cancellationToken: ct);
            nearest.Single().Id.Should().Be("doc-2-5", "the vectors in use are untouched");
        });
    }

    [Fact]
    public async Task ACheckpoint_EmptiesTheLog_AndSaysWhenAReaderPreventsIt()
    {
        if (CITestHelper.ShouldSkipSqliteVec())
            return;

        await WithStoreAsync(async (store, keyword, ct) =>
        {
            await IndexAsync(store, keyword, ct);
            new FileInfo(_path + "-wal").Length.Should().BePositive();

            using (var reader = Open())
            {
                using var command = reader.CreateCommand();
                command.CommandText = "BEGIN; SELECT count(*) FROM vector_chunks";
                command.ExecuteScalar();
                await store.DeleteByDocumentIdAsync("doc-0", ct);
                (await SQLiteMaintenance.CheckpointAsync($"Data Source={_path};Default Timeout=1", ct)).Should().BeFalse();
            }

            (await SQLiteMaintenance.CheckpointAsync($"Data Source={_path}", ct)).Should().BeTrue();
            new FileInfo(_path + "-wal").Length.Should().Be(0);
        });
    }

    private static async Task IndexAsync(IVectorStore store, IKeywordSearchService keyword, CancellationToken ct)
    {
        for (var i = 0; i < RareWords.Length; i++)
        {
            var chunks = Enumerable.Range(0, 12).Select(c => new DocumentChunk
            {
                Id = $"doc-{i}-{c}",
                DocumentId = $"doc-{i}",
                ChunkIndex = c,
                Content = $"The visitor asked about {RareWords[i]} in the {c} hall and the guide answered at length. "
                    + string.Join(' ', Enumerable.Range(0, 60).Select(n => $"word{(char)('a' + (n % 26))}{(char)('a' + c)}")),
                Embedding = [1f, 0.73f * (i + 1), c, 0.41f * (i + 1)],
                Metadata = new Dictionary<string, object> { ["scope"] = "s", ["title"] = $"About {RareWords[i]}" },
            }).ToList();
            await store.StoreBatchAsync(chunks, ct);
            await keyword.IndexChunksAsync(chunks, ct);
        }
    }

    /// <summary>The stored bytes of the first vector of the vec0 table, which belongs to <c>doc-0</c>.</summary>
    private byte[] FirstStoredVector()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT substr(vectors, 1, 16) FROM chunk_embeddings_testmodel4_vector_chunks00 ORDER BY rowid LIMIT 1";
        return (byte[])command.ExecuteScalar()!;
    }

    private byte[] ReadFile()
    {
        using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        file.CopyTo(copy);
        return copy.ToArray();
    }

    private List<string> WordsInFile()
    {
        var bytes = ReadFile().AsSpan();
        var found = new List<string>();
        foreach (var word in RareWords)
        {
            if (bytes.IndexOf(Encoding.UTF8.GetBytes(word)) >= 0)
                found.Add(word);
        }

        return found;
    }

    /// <summary>Tables with a row that still holds the word - what a leftover in the bytes comes from when it is not free space.</summary>
    private List<string> WhereIs(string word)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT m.name, c.name FROM sqlite_master m, pragma_table_info(m.name) c WHERE m.type = 'table' AND m.sql NOT LIKE 'CREATE VIRTUAL%'";
        var columns = new List<(string Table, string Column)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                columns.Add((reader.GetString(0), reader.GetString(1)));
        }

        var found = new List<string>();
        command.Parameters.AddWithValue("@word", word);
        foreach (var (table, column) in columns)
        {
            command.CommandText = $"SELECT count(*) FROM \"{table}\" WHERE instr(CAST(\"{column}\" AS BLOB), CAST(@word AS BLOB)) > 0";
            if ((long)command.ExecuteScalar()! > 0)
                found.Add($"{table}.{column}: {word}");
        }

        return found;
    }

    private long Scalar(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private void Checkpoint()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        using var reader = command.ExecuteReader();
        reader.Read();
        reader.GetInt64(0).Should().Be(0, "nothing else reads the database");
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        connection.Open();
        return connection;
    }

    private async Task WithStoreAsync(Func<IVectorStore, IKeywordSearchService, CancellationToken, Task> use, bool secureDelete = true)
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
            options.SecureDelete = secureDelete;
        });
        services.AddSQLiteKeywordSearch();

        await using var provider = services.BuildServiceProvider();
        foreach (var service in provider.GetServices<IHostedService>())
            await service.StartAsync(ct);
        await use(provider.GetRequiredService<IVectorStore>(), provider.GetRequiredService<IKeywordSearchService>(), ct);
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
