using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace FluxIndex.Storage.SQLite.Tests;

/// <summary>
/// The space members of the plain SQLite store that an embedding switch drives: a space is only activated when it holds
/// every chunk of the active one, and a context maps to the table of the space it was opened for.
/// </summary>
[Collection("SQLite Tests")]
public sealed class EmbeddingSpaceStoreTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"fluxindex-spaces-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly EmbeddingIdentity A = new() { Provider = "test", Model = "model-a", Dimension = 2 };
    private static readonly EmbeddingIdentity B = new() { Provider = "test", Model = "model-b", Dimension = 3 };

    public void Dispose()
    {
        foreach (var provider in _providers)
            provider.Dispose();
        try
        {
            File.Delete(_db);
        }
        catch (IOException)
        {
        }
    }

    private ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSQLiteVectorStore(new SQLiteOptions { DatabasePath = _db, AutoMigrate = false });
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    private IVectorStore Store(EmbeddingIdentity identity)
    {
        var store = Provider().CreateScope().ServiceProvider.GetRequiredService<IVectorStore>();
        store.BindIdentity(identity);
        return store;
    }

    private static DocumentChunk Chunk(string id, string content, float[] embedding) => new()
    {
        Id = id, DocumentId = "doc", Content = content, ChunkIndex = 0, TotalChunks = 1, TokenCount = 1, Embedding = embedding,
    };

    [Fact]
    public async Task ASpaceIsActivatedOnlyWhenItHoldsEveryChunkOfTheActiveOne_AndDeletesFollow()
    {
        var storeA = Store(A);
        await storeA.StoreBatchAsync([Chunk("c1", "one", [1f, 0f]), Chunk("c2", "two", [0f, 1f])], Ct);
        storeA.SupportsEmbeddingSpaces.Should().BeTrue();

        (await storeA.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().Equal("c1", "c2");
        await storeA.StoreInSpaceAsync(B, [Chunk("c1", "one", [1f, 0f, 0f]), Chunk("c2", "two", [0f, 1f, 0f])], Ct);
        (await storeA.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().BeEmpty();

        // A write lands in the active space after the build: the space is not complete any more.
        await storeA.StoreAsync(Chunk("c3", "three", [1f, 1f]), Ct);
        (await storeA.TryActivateSpaceAsync(B, Ct)).Should().BeFalse();
        (await storeA.GetRecordedIdentityAsync(Ct)).Should().Be(A);
        (await storeA.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().Equal("c3");

        await storeA.StoreInSpaceAsync(B, [Chunk("c3", "three", [1f, 1f, 0f])], Ct);
        (await storeA.DeleteAsync("c1", Ct)).Should().BeTrue();
        (await storeA.TryActivateSpaceAsync(B, Ct)).Should().BeTrue();

        var storeB = Store(B);
        (await storeB.GetRecordedIdentityAsync(Ct)).Should().Be(B);
        (await storeB.CountAsync(Ct)).Should().Be(2, "c1 was deleted from the active space during the build");
        (await storeB.GetAsync("c1", Ct)).Should().BeNull();
        (await storeB.SearchAsync([0f, 1f, 0f], 1, cancellationToken: Ct)).Single().Id.Should().Be("c2");
    }

    [Fact]
    public async Task AWriteThatReadThePointerBeforeASwitch_IsNotLostInTheOldSpace()
    {
        var storeA = Store(A);
        await storeA.StoreBatchAsync([Chunk("c1", "one", [1f, 0f]), Chunk("c2", "two", [0f, 1f])], Ct);
        var switcher = Store(A);
        var stale = (SQLiteVectorStore)Store(A);
        (await stale.SearchAsync([1f, 0f], 1, cancellationToken: Ct)).Should().NotBeEmpty("it has checked its binding once");

        // The switch completes after the writer has read the pointer and before it takes the write lock.
        var flips = 0;
        stale.BeforeWriteLock = async ct =>
        {
            if (flips++ > 0)
                return;
            await switcher.StoreInSpaceAsync(B, [Chunk("c1", "one", [1f, 0f, 0f]), Chunk("c2", "two", [0f, 1f, 0f])], ct);
            (await switcher.TryActivateSpaceAsync(B, ct)).Should().BeTrue();
        };

        await stale.Awaiting(s => s.StoreAsync(Chunk("c3", "three", [1f, 1f]), Ct)).Should().ThrowAsync<EmbeddingModelMismatchException>();
        (await Store(B).GetAsync("c3", Ct)).Should().BeNull();
        RowsInVectors().Should().Be(2, "the refused write did not land in the previous space either");

        // A delete in the same gap applies to the space that is active when it commits.
        var C = new EmbeddingIdentity { Provider = "test", Model = "model-c", Dimension = 2 };
        var deleter = (SQLiteVectorStore)Store(B);
        var switchedToC = false;
        deleter.BeforeWriteLock = async ct =>
        {
            if (switchedToC)
                return;
            switchedToC = true;
            await switcher.StoreInSpaceAsync(C, [Chunk("c1", "one", [1f, 0f]), Chunk("c2", "two", [0f, 1f])], ct);
            (await switcher.TryActivateSpaceAsync(C, ct)).Should().BeTrue();
        };
        (await deleter.DeleteAsync("c1", Ct)).Should().BeTrue();
        (await Store(C).GetAsync("c1", Ct)).Should().BeNull("the delete reached the space that became active before it committed");
    }

    private long RowsInVectors()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM \"vectors\"";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public async Task ASpaceCannotBeBuiltOrDroppedWhileItIsTheActiveOne()
    {
        var storeA = Store(A);
        await storeA.StoreAsync(Chunk("c1", "one", [1f, 0f]), Ct);

        await storeA.Awaiting(s => s.GetChunkIdsMissingFromSpaceAsync(A, 10, Ct)).Should().ThrowAsync<InvalidOperationException>();
        await storeA.Awaiting(s => s.DropEmbeddingSpaceAsync(A, Ct)).Should().ThrowAsync<InvalidOperationException>();
        await storeA.Awaiting(s => s.StoreInSpaceAsync(B, [Chunk("c1", "one", [1f, 0f])], Ct))
            .Should().ThrowAsync<ArgumentException>("a 2-dimensional vector does not belong in a 3-dimensional space");
    }

    [Fact]
    public void ContextsForDifferentTablesInOneProcess_EachMapToTheirOwnTable()
    {
        var factory = Provider().GetRequiredService<IDbContextFactory<SQLiteDbContext>>();

        using var first = factory.CreateDbContext();
        first.VectorTableName = "vectors";
        first.Model.FindEntityType(typeof(VectorEntity))!.GetTableName().Should().Be("vectors");

        using var second = factory.CreateDbContext();
        second.VectorTableName = "vectors_space2";
        second.Model.FindEntityType(typeof(VectorEntity))!.GetTableName().Should().Be(
            "vectors_space2", "the model is cached per table name, not once per context type");

        using var third = factory.CreateDbContext();
        third.Model.FindEntityType(typeof(VectorEntity))!.GetTableName().Should().Be("vectors");
    }
}
