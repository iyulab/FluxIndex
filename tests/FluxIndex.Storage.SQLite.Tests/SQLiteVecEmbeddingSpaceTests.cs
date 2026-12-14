using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.Storage.SQLite.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

/// <summary>
/// Embedding spaces of the sqlite-vec store: the next model's space is built in its own fingerprinted vec0 table beside the
/// active one and made active once it holds every chunk; from then on a store bound to the previous model is refused.
/// </summary>
[Collection("SQLite Tests")]
public sealed class SQLiteVecEmbeddingSpaceTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"fluxindex-vec-spaces-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly EmbeddingIdentity A = new() { Provider = "test", Model = "model-a", Dimension = 4 };
    private static readonly EmbeddingIdentity B = new() { Provider = "test", Model = "model-b", Dimension = 6 };

    private SQLiteVecVectorStore Store(EmbeddingIdentity? identity)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSQLiteVecVectorStore(o =>
        {
            o.DatabasePath = _db;
            o.UseSQLiteVec = true;
            o.VectorDimension = identity?.Dimension ?? 4;
            o.FallbackToInMemoryOnError = false;
        });
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        var store = provider.CreateScope().ServiceProvider.GetRequiredService<SQLiteVecVectorStore>();
        if (identity is not null)
            store.BindIdentity(identity);
        return store;
    }

    private static float[] Vector(EmbeddingIdentity space, string text)
    {
        var vector = new float[space.Dimension];
        var seed = 0;
        foreach (var c in space.Model + "\n" + text)
            seed = unchecked(seed * 31 + c);
        for (var i = 0; i < vector.Length; i++)
        {
            seed = unchecked(seed * 1103515245 + 12345);
            vector[i] = ((seed >> 8) & 0xFF) / 255f - 0.5f;
        }
        return vector;
    }

    private static DocumentChunk Chunk(string id, string text) => new()
    {
        Id = id,
        DocumentId = "doc-" + id,
        Content = text,
        ChunkIndex = 0,
        TotalChunks = 1,
        TokenCount = 1,
        Embedding = Vector(A, text),
    };

    private static List<DocumentChunk> InSpace(EmbeddingIdentity space, IEnumerable<DocumentChunk> chunks) =>
        chunks.Select(c => new DocumentChunk
        {
            Id = c.Id,
            DocumentId = c.DocumentId,
            Content = c.Content,
            ChunkIndex = c.ChunkIndex,
            TotalChunks = c.TotalChunks,
            TokenCount = c.TokenCount,
            Embedding = Vector(space, c.Content),
        }).ToList();

    private async Task<List<DocumentChunk>> SeedAsync(int count)
    {
        var chunks = Enumerable.Range(0, count).Select(i => Chunk($"c{i:00}", $"text number {i} about printers")).ToList();
        await Store(A).StoreBatchAsync(chunks, Ct);
        return chunks;
    }

    /// <summary>Builds the whole space of <paramref name="space"/> the way the indexer does and activates it.</summary>
    private static async Task BuildAndActivateAsync(IVectorStore store, EmbeddingIdentity space)
    {
        while (true)
        {
            var missing = await store.GetChunkIdsMissingFromSpaceAsync(space, 3, Ct);
            if (missing.Count == 0)
                break;
            var chunks = await store.GetChunksByIdsAsync(missing, Ct);
            await store.StoreInSpaceAsync(space, InSpace(space, chunks), Ct);
        }
        (await store.TryActivateSpaceAsync(space, Ct)).Should().BeTrue();
    }

    private List<string> VecTables()
    {
        using var connection = new SqliteConnection($"Data Source={_db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name GLOB 'chunk_embeddings_*' AND length(name) = 25";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    [Fact]
    public async Task AWriteRacingTheFirstSwitch_IsRefused_AndLandsInNoSpace()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        await SeedAsync(3);
        var switcher = Store(identity: null);
        var stale = Store(A);
        (await stale.SearchAsync(Vector(A, "text number 0 about printers"), 1, cancellationToken: Ct)).Should().NotBeEmpty();

        // The first switch completes after the writer opened its connection and before it begins its write transaction —
        // the database is not switch-managed yet when the write starts, and is when it would commit.
        var switched = false;
        stale.BeforeWriteTransaction = async ct =>
        {
            if (switched)
                return;
            switched = true;
            await BuildAndActivateAsync(switcher, B);
        };

        await stale.Awaiting(s => s.StoreAsync(Chunk("c99", "a racing write"), Ct)).Should().ThrowAsync<EmbeddingModelMismatchException>();
        switched.Should().BeTrue();
        (await Store(B).GetAsync("c99", Ct)).Should().BeNull("the refused write is not in the active space");
        ChunkRows().Should().Be(3, "the refused write did not land in the previous space either");

        // A delete through the stale store in the same gap is refused too, and removes nothing.
        var C = new EmbeddingIdentity { Provider = "test", Model = "model-c", Dimension = 5 };
        var staleB = Store(B);
        var switchedToC = false;
        staleB.BeforeWriteTransaction = async ct =>
        {
            if (switchedToC)
                return;
            switchedToC = true;
            await BuildAndActivateAsync(switcher, C);
        };
        await staleB.Awaiting(s => s.DeleteAsync("c00", Ct)).Should().ThrowAsync<EmbeddingModelMismatchException>();
        (await Store(C).GetAsync("c00", Ct)).Should().NotBeNull();
    }

    private long ChunkRows()
    {
        using var connection = new SqliteConnection($"Data Source={_db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM \"vector_chunks\"";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task ASpaceIsActivatedOnlyWhenItHoldsEveryChunk_ThenTheOldModelIsRefusedAndTheNewOneSearches()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        var chunks = await SeedAsync(5);
        var store = Store(identity: null);
        store.SupportsEmbeddingSpaces.Should().BeTrue();

        (await store.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().HaveCount(5, "the space does not exist yet");
        await store.StoreInSpaceAsync(B, InSpace(B, chunks.Take(3)), Ct);
        (await store.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().Equal("c03", "c04");
        (await store.TryActivateSpaceAsync(B, Ct)).Should().BeFalse("two chunks are still missing from the space");
        (await store.GetRecordedIdentityAsync(Ct)).Should().Be(A);

        await store.StoreInSpaceAsync(B, InSpace(B, chunks.Skip(3)), Ct);
        (await store.TryActivateSpaceAsync(B, Ct)).Should().BeTrue();
        (await store.TryActivateSpaceAsync(B, Ct)).Should().BeTrue("activating the active space is a no-op");

        (await Store(identity: null).GetRecordedIdentityAsync(Ct)).Should().Be(B);
        var stale = Store(A);
        await stale.Awaiting(s => s.SearchAsync(Vector(A, chunks[0].Content), topK: 1, cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();
        await stale.Awaiting(s => s.StoreAsync(Chunk("late", "late text"), Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();
        await stale.Awaiting(s => s.DeleteAsync("c00", Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();

        var current = Store(B);
        var hits = (await current.SearchAsync(Vector(B, chunks[2].Content), topK: 1, cancellationToken: Ct)).ToList();
        hits.Should().ContainSingle().Which.Id.Should().Be("c02");
        (await current.CountAsync(Ct)).Should().Be(5);
    }

    [Fact]
    public async Task AChunkRewrittenAfterItsVectorWasBuilt_IsMissingAgain_AndAStaleVectorIsNotStored()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        var chunks = await SeedAsync(3);
        var store = Store(identity: null);
        await store.StoreInSpaceAsync(B, InSpace(B, chunks), Ct);
        (await store.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().BeEmpty();

        var writer = Store(A);
        var rewritten = Chunk("c01", "rewritten text about staplers");
        (await writer.UpdateAsync(rewritten, Ct)).Should().BeTrue();
        await writer.StoreAsync(Chunk("c02", "re-stored text about toner"), Ct);

        (await store.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().Equal("c01", "c02");

        // A vector of the text read before the rewrite describes text the chunk no longer has.
        await store.StoreInSpaceAsync(B, InSpace(B, chunks.Skip(1).Take(1)), Ct);
        (await store.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().Contain("c01");
        (await store.TryActivateSpaceAsync(B, Ct)).Should().BeFalse();

        await BuildAndActivateAsync(store, B);
        var hit = (await Store(B).SearchAsync(Vector(B, rewritten.Content), topK: 1, cancellationToken: Ct)).Single();
        hit.Id.Should().Be("c01");
        hit.Content.Should().Be(rewritten.Content);
    }

    [Fact]
    public async Task AWriteOnADatabaseThatNeverSwitched_StillMovesToTheBoundModelsOwnTable()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        await SeedAsync(2);

        await Store(B).StoreAsync(new DocumentChunk
        {
            Id = "b0", DocumentId = "doc-b", Content = "text", ChunkIndex = 0, TotalChunks = 1, TokenCount = 1,
            Embedding = Vector(B, "text"),
        }, Ct);

        VecTables().Should().HaveCount(2);
        (await Store(identity: null).GetRecordedIdentityAsync(Ct)).Should().Be(B, "rebinding is not refused before a switch");
    }

    [Fact]
    public async Task DroppingASpace_RefusesTheActiveOne_AndRemovesTheOneLeftBehind()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        await SeedAsync(3);
        var store = Store(identity: null);
        await BuildAndActivateAsync(store, B);
        VecTables().Should().HaveCount(2);

        await store.Awaiting(s => s.DropEmbeddingSpaceAsync(B, Ct)).Should().ThrowAsync<InvalidOperationException>();
        await store.Awaiting(s => s.DeleteCollectionAsync($"chunk_embeddings_{B.Fingerprint}", Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*active embedding space*");
        (await store.DropEmbeddingSpaceAsync(new EmbeddingIdentity { Provider = "test", Model = "never", Dimension = 4 }, Ct))
            .Should().BeFalse();

        (await store.DropEmbeddingSpaceAsync(A, Ct)).Should().BeTrue();
        VecTables().Should().Equal($"chunk_embeddings_{B.Fingerprint}");
        (await Store(B).CountAsync(Ct)).Should().Be(3);
    }

    [Fact]
    public async Task ClearingAfterASwitch_RemovesEverySpace_AndAnotherModelStartsFresh()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        await SeedAsync(3);
        var store = Store(identity: null);
        await BuildAndActivateAsync(store, B);

        var storeB = Store(B);
        await storeB.ClearAsync(Ct);

        VecTables().Should().Equal([$"chunk_embeddings_{B.Fingerprint}"], "the clearing store's own table is emptied, every other space dropped");
        (await storeB.CountAsync(Ct)).Should().Be(0);
        (await Store(identity: null).GetRecordedIdentityAsync(Ct)).Should().BeNull();
        await Store(A).StoreAsync(Chunk("fresh", "fresh text"), Ct);
        (await Store(identity: null).GetRecordedIdentityAsync(Ct)).Should().Be(A, "the cleared database is not switch-managed any more");
    }

    [Fact]
    public async Task ClearingThroughTheBoundStore_KeepsItsOwnTable_SoTheSameInstanceWritesOn()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        await SeedAsync(2);
        await BuildAndActivateAsync(Store(identity: null), B);
        var storeB = Store(B);
        (await storeB.CountAsync(Ct)).Should().Be(2);

        await storeB.ClearAsync(Ct);
        await storeB.StoreAsync(new DocumentChunk
        {
            Id = "after", DocumentId = "doc-after", Content = "after the clear", ChunkIndex = 0, TotalChunks = 1, TokenCount = 1,
            Embedding = Vector(B, "after the clear"),
        }, Ct);

        VecTables().Should().Equal($"chunk_embeddings_{B.Fingerprint}");
        (await storeB.SearchAsync(Vector(B, "after the clear"), topK: 1, cancellationToken: Ct)).Single().Id.Should().Be("after");
    }

    [Fact]
    public async Task AnActiveSpaceWithNoVectors_SwitchesAtOnce()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        await SeedAsync(2);
        var writer = Store(A);
        (await writer.DeleteAsync("c00", Ct)).Should().BeTrue();
        (await writer.DeleteAsync("c01", Ct)).Should().BeTrue();
        var store = Store(identity: null);

        (await store.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().BeEmpty();
        (await store.TryActivateSpaceAsync(B, Ct)).Should().BeTrue("an empty space holds every chunk of an empty one");

        (await Store(identity: null).GetRecordedIdentityAsync(Ct)).Should().Be(B);
        VecTables().Should().Contain($"chunk_embeddings_{B.Fingerprint}");
    }

    [Fact]
    public async Task AStoreWithoutTheExtension_KeepsNoSpaces()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSQLiteVecVectorStore(o =>
        {
            o.DatabasePath = _db;
            o.UseSQLiteVec = false;
            o.VectorDimension = 4;
            o.FallbackToInMemoryOnError = true;
        });
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        var store = provider.CreateScope().ServiceProvider.GetRequiredService<SQLiteVecVectorStore>();
        store.BindIdentity(A);

        store.SupportsEmbeddingSpaces.Should().BeFalse();
        await store.Awaiting(s => s.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().ThrowAsync<NotSupportedException>();
        await store.Awaiting(s => s.TryActivateSpaceAsync(B, Ct)).Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task ASpaceWithTheActiveFingerprint_IsRefused()
    {
        CITestHelper.SkipIfSqliteVecNotAvailable();
        var chunks = await SeedAsync(2);
        var store = Store(identity: null);
        var wider = A with { Dimension = 6 };

        await store.Awaiting(s => s.GetChunkIdsMissingFromSpaceAsync(wider, 10, Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*fingerprint*");
        await store.Awaiting(s => s.StoreInSpaceAsync(wider, InSpace(wider, chunks), Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*fingerprint*");
        await store.Awaiting(s => s.GetChunkIdsMissingFromSpaceAsync(A, 10, Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*active space*");
    }

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
        FluxIndex.Tests.Shared.SqliteTestPools.Release(_db);
        foreach (var path in new[] { _db, _db + "-wal", _db + "-shm" })
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }
}
