using AwesomeAssertions;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Qdrant.Client;
using Testcontainers.Qdrant;
using Xunit;

namespace FluxIndex.Storage.Qdrant.Tests;

/// <summary>
/// Embedding spaces of the Qdrant store with ModelFingerprint naming: the next model's collection is built beside the active
/// one and the alias <c>{base}_active</c> is pointed at it once it holds every chunk with the same text; from then on a store
/// bound to the previous model is refused. A deployment that never switched keeps one collection per model, unrefused.
/// </summary>
[Collection("Qdrant")]
[Trait("Category", "Integration")]
public class EmbeddingSpaceTests : IAsyncLifetime
{
    private readonly QdrantContainer _container = new QdrantBuilder("qdrant/qdrant:latest").Build();
    private QdrantClient? _client;
    private readonly List<QdrantVectorStore> _stores = [];
    private readonly string _base = $"spaces_{Guid.NewGuid():N}";

    private static readonly EmbeddingIdentity A = new() { Provider = "test", Model = "model-a", Dimension = 4 };
    private static readonly EmbeddingIdentity B = new() { Provider = "test", Model = "model-b", Dimension = 6 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        try
        {
            await _container.StartAsync();
            _client = new QdrantClient(_container.Hostname, _container.GetMappedPublicPort(6334));
        }
        catch (Exception)
        {
            // Docker not available - tests are skipped.
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
            await store.DisposeAsync();
        _client?.Dispose();
        await _container.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private bool IsDockerAvailable => _client is not null;

    private QdrantVectorStore Store(EmbeddingIdentity? identity, CollectionNamingStrategy naming = CollectionNamingStrategy.ModelFingerprint)
    {
        var store = new QdrantVectorStore(
            Options.Create(new QdrantOptions
            {
                Host = _container.Hostname,
                GrpcPort = _container.GetMappedPublicPort(6334),
                BaseCollectionName = _base,
                NamingStrategy = naming,
                VectorSize = identity?.Dimension ?? 4,
                CreateCollectionOnStartup = true,
            }),
            NullLogger<QdrantVectorStore>.Instance);
        _stores.Add(store);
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

    private static DocumentChunk Chunk(EmbeddingIdentity space, string id, string text) => new()
    {
        Id = id,
        DocumentId = "doc-" + id,
        Content = text,
        ChunkIndex = 0,
        TotalChunks = 1,
        TokenCount = 1,
        CreatedAt = DateTime.UtcNow,
        Embedding = Vector(space, text),
    };

    private async Task<List<DocumentChunk>> SeedAsync(int count)
    {
        var chunks = Enumerable.Range(0, count).Select(i => Chunk(A, $"c{i:00}", $"text number {i} about printers")).ToList();
        await Store(A).StoreBatchAsync(chunks, Ct);
        return chunks;
    }

    private static List<DocumentChunk> InSpace(EmbeddingIdentity space, IEnumerable<DocumentChunk> chunks) =>
        chunks.Select(c => Chunk(space, c.Id, c.Content)).ToList();

    private async Task<IReadOnlyList<string>> CollectionsAsync() =>
        (await _client!.ListCollectionsAsync(Ct)).Where(c => c.StartsWith(_base, StringComparison.Ordinal)).Order().ToList();

    [Fact]
    public async Task ASpaceIsActivatedOnlyWhenItHoldsEveryChunk_ThenTheOldModelIsRefusedAndTheNewOneSearches()
    {
        Assert.SkipUnless(IsDockerAvailable, "Docker is not available");
        var chunks = await SeedAsync(5);
        var switcher = Store(A);
        switcher.SupportsEmbeddingSpaces.Should().BeTrue();

        (await switcher.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().HaveCount(5);
        await switcher.StoreInSpaceAsync(B, InSpace(B, chunks.Take(3)), Ct);
        (await switcher.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().Equal("c03", "c04");
        (await switcher.TryActivateSpaceAsync(B, Ct)).Should().BeFalse();

        await switcher.StoreInSpaceAsync(B, InSpace(B, chunks.Skip(3)), Ct);
        (await switcher.TryActivateSpaceAsync(B, Ct)).Should().BeTrue();

        (await Store(identity: null).GetRecordedIdentityAsync(Ct)).Should().Be(B);
        var stale = Store(A);
        await stale.Awaiting(s => s.SearchAsync(Vector(A, chunks[0].Content), topK: 1, cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();
        await stale.Awaiting(s => s.StoreAsync(Chunk(A, "late", "late text"), Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();
        await stale.Awaiting(s => s.DeleteAsync("c00", Ct)).Should().ThrowAsync<EmbeddingModelMismatchException>();

        var hits = (await Store(B).SearchAsync(Vector(B, chunks[2].Content), topK: 1, cancellationToken: Ct)).ToList();
        hits.Should().ContainSingle().Which.Id.Should().Be("c02");
    }

    [Fact]
    public async Task AChunkRewrittenAfterItsPointWasBuilt_IsMissingAgain_AndADeletedOneIsLeftOut()
    {
        Assert.SkipUnless(IsDockerAvailable, "Docker is not available");
        var chunks = await SeedAsync(3);
        var switcher = Store(A);
        await switcher.StoreInSpaceAsync(B, InSpace(B, chunks), Ct);

        var writer = Store(A);
        await writer.StoreAsync(Chunk(A, "c01", "rewritten text about staplers"), Ct);
        (await writer.DeleteAsync("c02", Ct)).Should().BeTrue();

        (await switcher.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().Equal("c01");
        (await switcher.TryActivateSpaceAsync(B, Ct)).Should().BeFalse("c01 holds the previous text in the space");

        var rewritten = (await switcher.GetChunksByIdsAsync(["c01"], Ct)).Single();
        await switcher.StoreInSpaceAsync(B, InSpace(B, [rewritten]), Ct);
        (await switcher.TryActivateSpaceAsync(B, Ct)).Should().BeTrue();

        var storeB = Store(B);
        (await storeB.CountAsync(Ct)).Should().Be(2, "the chunk deleted during the build is not in the new space");
        (await storeB.SearchAsync(Vector(B, "rewritten text about staplers"), topK: 1, cancellationToken: Ct))
            .Single().Content.Should().Be("rewritten text about staplers");
    }

    [Fact]
    public async Task ADeploymentThatNeverSwitched_StillGivesAnotherModelItsOwnCollection()
    {
        Assert.SkipUnless(IsDockerAvailable, "Docker is not available");
        await SeedAsync(2);

        await Store(B).StoreAsync(Chunk(B, "b0", "text"), Ct);

        (await CollectionsAsync()).Should().HaveCount(2);
        (await Store(A).CountAsync(Ct)).Should().Be(2, "the first model is not refused before a switch");
    }

    [Fact]
    public async Task DroppingASpace_RefusesTheActiveOne_AndClearRemovesEverySpaceAndTheAlias()
    {
        Assert.SkipUnless(IsDockerAvailable, "Docker is not available");
        var chunks = await SeedAsync(2);
        var switcher = Store(A);
        await switcher.StoreInSpaceAsync(B, InSpace(B, chunks), Ct);
        (await switcher.TryActivateSpaceAsync(B, Ct)).Should().BeTrue();

        var storeB = Store(B);
        await storeB.Awaiting(s => s.DropEmbeddingSpaceAsync(B, Ct)).Should().ThrowAsync<InvalidOperationException>();
        (await storeB.DropEmbeddingSpaceAsync(A, Ct)).Should().BeTrue();
        (await CollectionsAsync()).Should().Equal($"{_base}_{B.Fingerprint}");

        await switcher.Awaiting(s => s.ClearAsync(Ct)).Should().NotThrowAsync("clearing is not a write in the previous space");
        (await CollectionsAsync()).Should().BeEmpty();
        (await _client!.ListAliasesAsync(Ct)).Should().NotContain(a => a.AliasName == $"{_base}_active");
        await Store(A).StoreAsync(Chunk(A, "fresh", "fresh text"), Ct);
        (await Store(A).CountAsync(Ct)).Should().Be(1, "a cleared deployment is not switch-managed any more");
    }

    [Fact]
    public async Task AFixedCollection_KeepsNoSpaces_AndASpaceWithTheActiveFingerprintIsRefused()
    {
        Assert.SkipUnless(IsDockerAvailable, "Docker is not available");
        var fixedStore = Store(A, CollectionNamingStrategy.Fixed);
        fixedStore.SupportsEmbeddingSpaces.Should().BeFalse();
        await fixedStore.Awaiting(s => s.GetChunkIdsMissingFromSpaceAsync(B, 10, Ct)).Should().ThrowAsync<NotSupportedException>();

        await SeedAsync(1);
        var wider = A with { Dimension = 6 };
        await Store(A).Awaiting(s => s.GetChunkIdsMissingFromSpaceAsync(wider, 10, Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*fingerprint*");
    }
}
