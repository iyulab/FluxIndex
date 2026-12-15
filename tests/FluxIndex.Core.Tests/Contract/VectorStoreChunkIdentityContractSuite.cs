using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using Xunit;

namespace FluxIndex.Core.Tests.Contract;

/// <summary>
/// Shared chunk-identity contract suite for IVectorStore implementations (docs/REFERENCE.md,
/// "Chunk identity"): <c>DocumentChunk.Id</c> is a free string the store keys on — what you store
/// under is what you read back and delete by — and re-storing the same id is an update, not a
/// second row. Derive a concrete class per store and implement <see cref="CreateStoreAsync"/>.
///
/// <para>
/// This suite exists because three implementations disagreed on the same call: one upserted, one
/// added a duplicate row (and threw on the second write), one discarded the caller's id and minted
/// its own. Each was green in its own tests. Container-backed stores (PostgreSQL, Qdrant) cover the
/// same cases in their own integration suites; this suite targets stores constructible in-process.
/// </para>
/// </summary>
public abstract class VectorStoreChunkIdentityContractSuite
{
    /// <summary>Creates a fresh, empty store instance.</summary>
    protected abstract Task<IVectorStore> CreateStoreAsync();

    /// <summary>Embedding dimension the store under test expects.</summary>
    protected virtual int Dimensions => 4;

    private DocumentChunk CreateChunk(string id, string content, int axis, int chunkIndex = 0, int totalChunks = 3)
    {
        var embedding = new float[Dimensions];
        embedding[axis % Dimensions] = 1f;
        return new DocumentChunk
        {
            Id = id,
            DocumentId = "doc-1",
            ChunkIndex = chunkIndex,
            TotalChunks = totalChunks,
            Content = content,
            TokenCount = 2,
            Embedding = embedding,
            Metadata = new Dictionary<string, object> { ["origin"] = "contract" }
        };
    }

    private float[] Axis(int axis)
    {
        var v = new float[Dimensions];
        v[axis % Dimensions] = 1f;
        return v;
    }

    [Fact]
    public async Task StoreAsync_KeepsTheCallerId_AndReadsBackUnderIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();

        var returned = await store.StoreAsync(CreateChunk("chunk-1", "the quick brown fox", 0), ct);

        Assert.Equal("chunk-1", returned);
        var fetched = await store.GetAsync("chunk-1", ct);
        Assert.NotNull(fetched);
        Assert.Equal("chunk-1", fetched.Id);
        Assert.Equal("the quick brown fox", fetched.Content);
        Assert.True(await store.ExistsAsync("chunk-1", ct));
        Assert.True(await store.DeleteAsync("chunk-1", ct));
        Assert.Null(await store.GetAsync("chunk-1", ct));
    }

    [Fact]
    public async Task ReplaceDocumentsAsync_ReplacesTheDocumentsChunks_AndLeavesOthers()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        var other = CreateChunk("d2-a", "another document", 3);
        other.DocumentId = "doc-2";
        await store.StoreBatchAsync(
        [
            CreateChunk("d1-a", "alpha", 0, chunkIndex: 0),
            CreateChunk("d1-b", "bravo", 1, chunkIndex: 1),
            other,
        ], ct);

        var ids = await store.ReplaceDocumentsAsync(["doc-1"], [CreateChunk("d1-new", "charlie", 2, chunkIndex: 0, totalChunks: 1)], ct);

        Assert.Equal(["d1-new"], ids);
        Assert.Equal(["d1-new"], (await store.GetByDocumentIdAsync("doc-1", ct)).Select(c => c.Id));
        Assert.Equal(["d2-a"], (await store.GetByDocumentIdAsync("doc-2", ct)).Select(c => c.Id));
        Assert.Null(await store.GetAsync("d1-a", ct));
        Assert.Equal("charlie", (await store.GetAsync("d1-new", ct))!.Content);
    }

    [Fact]
    public async Task ReplaceDocumentsAsync_WithNoChunks_RemovesTheDocument()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        await store.StoreBatchAsync([CreateChunk("d1-a", "alpha", 0, chunkIndex: 0)], ct);

        var ids = await store.ReplaceDocumentsAsync(["doc-1"], [], ct);

        Assert.Empty(ids);
        Assert.Empty(await store.GetByDocumentIdAsync("doc-1", ct));
    }

    [Fact]
    public async Task StoreBatchAsync_KeepsEveryCallerId_InOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();

        var ids = (await store.StoreBatchAsync(
        [
            CreateChunk("batch-a", "alpha", 0, chunkIndex: 0),
            CreateChunk("batch-b", "bravo", 1, chunkIndex: 1),
        ], ct)).ToList();

        Assert.Equal(["batch-a", "batch-b"], ids);
        Assert.Equal("alpha", (await store.GetAsync("batch-a", ct))?.Content);
        Assert.Equal("bravo", (await store.GetAsync("batch-b", ct))?.Content);
    }

    [Fact]
    public async Task StoreAsync_SameIdTwice_UpdatesTheRow_NotADuplicate()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();

        await store.StoreAsync(CreateChunk("dup", "first wording", 0), ct);
        var returned = await store.StoreAsync(CreateChunk("dup", "second wording", 1), ct);

        Assert.Equal("dup", returned);
        var rows = (await store.GetByDocumentIdAsync("doc-1", ct)).ToList();
        var row = Assert.Single(rows);
        Assert.Equal("second wording", row.Content);

        // The vector follows the row: the second embedding finds it exactly once.
        var hits = (await store.SearchAsync(Axis(1), topK: 10, minScore: -1f, cancellationToken: ct)).ToList();
        Assert.Single(hits, c => c.Id == "dup");
    }

    [Fact]
    public async Task StoreBatchAsync_WithAnAlreadyStoredId_UpdatesInsteadOfDuplicating()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();

        await store.StoreAsync(CreateChunk("keep", "original", 0, chunkIndex: 0), ct);
        await store.StoreBatchAsync(
        [
            CreateChunk("keep", "rewritten", 2, chunkIndex: 0),
            CreateChunk("new", "added", 1, chunkIndex: 1),
        ], ct);

        var rows = (await store.GetByDocumentIdAsync("doc-1", ct)).ToList();
        Assert.Equal(["keep", "new"], rows.Select(r => r.Id).OrderBy(x => x).ToList());
        Assert.Equal("rewritten", rows.Single(r => r.Id == "keep").Content);
    }

    [Fact]
    public async Task StoreAsync_EmptyId_GetsOneFromTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();

        var returned = await store.StoreAsync(CreateChunk(string.Empty, "no id given", 0), ct);

        Assert.False(string.IsNullOrWhiteSpace(returned));
        Assert.NotNull(await store.GetAsync(returned, ct));
    }

    // An id the store generated is the chunk's identity from then on, so the instance the caller
    // handed over carries it too — not only the return value. A caller that keeps the object (to
    // roll back, to tie provenance to it) must not be left holding one with no id.
    [Fact]
    public async Task StoreAsync_EmptyId_FillsTheChunkItWasGiven()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        var chunk = CreateChunk(string.Empty, "no id given", 0);

        var returned = await store.StoreAsync(chunk, ct);

        Assert.Equal(returned, chunk.Id);
    }

    [Fact]
    public async Task StoreBatchAsync_EmptyIds_FillTheChunksTheyWereGiven()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        var chunks = new[]
        {
            CreateChunk(string.Empty, "first without id", 0, chunkIndex: 0),
            CreateChunk(string.Empty, "second without id", 1, chunkIndex: 1),
        };

        var returned = await store.StoreBatchAsync(chunks, ct);

        Assert.Equal(returned, chunks.Select(c => c.Id).ToList());
        Assert.NotEqual(chunks[0].Id, chunks[1].Id);
    }

    /// <summary>
    /// The position a chunk was stored with is the position it reads back with — on every read path,
    /// not only the metadata convenience keys some stores add. Four relational stores had no column for
    /// <c>TotalChunks</c> at all, so every "chunk i of N" citation read "of 0" while their own suites were
    /// green: nothing here ever set the field before this fact.
    /// </summary>
    [Fact]
    public async Task StoreAsync_RoundTripsEveryCallerSetField_OnGet()
    {
        // The fixture sets every field a caller can set on a DocumentChunk. A store that drops one
        // (TotalChunks was dropped by five stores for months) must fail here on every read path —
        // not only on the field a previous fact happened to look at. Embedding is a store's own
        // representation and is asserted by search, not here; Score is search-time; CreatedAt is
        // the store's.
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        var stored = CreateChunk("full-1", "every field set", 1, chunkIndex: 4, totalChunks: 9);
        stored.TokenCount = 7;
        stored.Metadata!["origin"] = "contract-full";
        stored.Metadata["page"] = 12;

        await store.StoreAsync(stored, ct);

        var byId = await store.GetAsync("full-1", ct);
        Assert.NotNull(byId);
        AssertCallerFields(stored, byId);

        var byDocument = Assert.Single(await store.GetByDocumentIdAsync("doc-1", ct), c => c.Id == "full-1");
        AssertCallerFields(stored, byDocument);
    }

    private static void AssertCallerFields(DocumentChunk expected, DocumentChunk actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.DocumentId, actual.DocumentId);
        Assert.Equal(expected.ChunkIndex, actual.ChunkIndex);
        Assert.Equal(expected.TotalChunks, actual.TotalChunks);
        Assert.Equal(expected.Content, actual.Content);
        Assert.Equal(expected.TokenCount, actual.TokenCount);
        Assert.NotNull(actual.Metadata);
        Assert.Equal("contract-full", actual.Metadata["origin"]?.ToString());
        Assert.Equal("12", actual.Metadata["page"]?.ToString());
    }

    /// <summary>
    /// Metadata values read back as plain values, never as <c>JsonElement</c>: a consumer reading <c>value is string</c>
    /// must not depend on which store — or which hybrid leg — returned the chunk. The fact above compares through
    /// <c>ToString()</c>, which is exactly what let stores with a JSON column hand back <c>JsonElement</c> unnoticed.
    /// </summary>
    [Fact]
    public async Task StoreAsync_MetadataValuesReadBack_AsPlainValues_NotJsonElements()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        var stored = CreateChunk("meta-1", "plain metadata values", 3);
        stored.Metadata!["file_name"] = "report.pdf";
        stored.Metadata["page"] = 12;
        stored.Metadata["draft"] = true;

        await store.StoreAsync(stored, ct);

        var reads = new[]
        {
            await store.GetAsync("meta-1", ct),
            Assert.Single(await store.GetByDocumentIdAsync("doc-1", ct), c => c.Id == "meta-1"),
            Assert.Single(await store.SearchAsync(Axis(3), topK: 1, minScore: -1f, cancellationToken: ct)),
        };

        Assert.All(reads, chunk =>
        {
            Assert.NotNull(chunk?.Metadata);
            Assert.Equal("report.pdf", Assert.IsType<string>(chunk.Metadata["file_name"]));
            Assert.All(chunk.Metadata, kv => Assert.False(kv.Value is System.Text.Json.JsonElement,
                $"metadata '{kv.Key}' read back as JsonElement"));
        });
    }

    /// <summary>
    /// The quality a caller sets is kept in a reserved metadata key and restored on read. Its restore accepted only a
    /// <c>string</c> value, so a store whose JSON column returns <c>JsonElement</c> dropped it without a word.
    /// </summary>
    [Fact]
    public async Task StoreAsync_RoundTripsChunkQuality()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        var stored = CreateChunk("quality-1", "a chunk with quality", 0);
        stored.SetQuality(new ChunkQuality { Coherence = 0.8, InformationDensity = 0.6 });

        await store.StoreAsync(stored, ct);

        var read = await store.GetAsync("quality-1", ct);
        Assert.NotNull(read);
        Assert.Equal((0.8, 0.6), (read.Quality.Coherence, read.Quality.InformationDensity));
    }

    [Fact]
    public async Task StoreAsync_RoundTripsChunkPosition_OnEveryReadPath()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();

        await store.StoreBatchAsync(
        [
            CreateChunk("pos-0", "first of three", 0, chunkIndex: 0, totalChunks: 3),
            CreateChunk("pos-1", "second of three", 1, chunkIndex: 1, totalChunks: 3),
            CreateChunk("pos-2", "third of three", 2, chunkIndex: 2, totalChunks: 3),
        ], ct);

        var byId = await store.GetAsync("pos-1", ct);
        Assert.NotNull(byId);
        Assert.Equal((1, 3), (byId.ChunkIndex, byId.TotalChunks));

        var byDocument = (await store.GetByDocumentIdAsync("doc-1", ct)).OrderBy(c => c.ChunkIndex).ToList();
        Assert.Equal([0, 1, 2], byDocument.Select(c => c.ChunkIndex).ToList());
        Assert.All(byDocument, c => Assert.Equal(3, c.TotalChunks));

        var hit = Assert.Single(await store.SearchAsync(Axis(2), topK: 1, minScore: -1f, cancellationToken: ct));
        Assert.Equal(("pos-2", 2, 3), (hit.Id, hit.ChunkIndex, hit.TotalChunks));

        // Re-storing the row with a new position updates it — the field follows the write like Content does.
        await store.StoreAsync(CreateChunk("pos-1", "second of four", 1, chunkIndex: 1, totalChunks: 4), ct);
        Assert.Equal(4, (await store.GetAsync("pos-1", ct))?.TotalChunks);
    }

    /// <summary>
    /// A chunk stored with an embedding reads back with it — the vector a caller needs to compare stored documents with each
    /// other («more like this»: the centroid of one document's chunk vectors searched against the rest). The sqlite-vec store
    /// kept the vectors in its vec0 table but returned <c>Embedding = null</c> on every read, so a similarity search over it
    /// silently had nothing to compare. A store may keep a lossy representation (quantization), so the fact asks for the
    /// same dimension and the same direction, not the same bytes.
    /// </summary>
    [Fact]
    public async Task StoredVectors_ReadBack_OnEveryReadPath()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        await store.StoreBatchAsync([CreateChunk("vec-0", "zero", 0), CreateChunk("vec-1", "one", 1)], ct);

        AssertSameDirection(Axis(1), (await store.GetAsync("vec-1", ct))?.Embedding);

        var byDocument = (await store.GetByDocumentIdAsync("doc-1", ct)).OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        Assert.Equal(["vec-0", "vec-1"], byDocument.Select(c => c.Id).ToList());
        AssertSameDirection(Axis(0), byDocument[0].Embedding);
        AssertSameDirection(Axis(1), byDocument[1].Embedding);

        var byIds = Assert.Single(await store.GetChunksByIdsAsync(["vec-0"], ct));
        AssertSameDirection(Axis(0), byIds.Embedding);
    }

    private void AssertSameDirection(float[] expected, float[]? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(Dimensions, actual.Length);
        double dot = 0, a2 = 0, b2 = 0;
        for (var i = 0; i < Dimensions; i++)
        {
            dot += expected[i] * actual[i];
            a2 += expected[i] * expected[i];
            b2 += actual[i] * actual[i];
        }
        Assert.True(dot / Math.Sqrt(a2 * b2) > 0.99, $"stored and read-back vectors point different ways (cosine {dot / Math.Sqrt(a2 * b2):F3})");
    }

    /// <summary>
    /// Retriever statistics report this as the document total and only fall back to the (restart-volatile)
    /// document repository on 0 — a store holding chunks must count the documents they belong to.
    /// </summary>
    [Fact]
    public async Task GetDistinctDocumentCountAsync_CountsTheDocumentsTheStoredChunksBelongTo()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();

        Assert.Equal(0, await store.GetDistinctDocumentCountAsync(ct));

        var a0 = CreateChunk("count-a0", "first of a", 0, chunkIndex: 0, totalChunks: 2);
        var a1 = CreateChunk("count-a1", "second of a", 1, chunkIndex: 1, totalChunks: 2);
        var b0 = CreateChunk("count-b0", "only of b", 2, chunkIndex: 0, totalChunks: 1);
        a0.DocumentId = a1.DocumentId = "doc-a";
        b0.DocumentId = "doc-b";
        await store.StoreBatchAsync([a0, a1, b0], ct);

        Assert.Equal(2, await store.GetDistinctDocumentCountAsync(ct));

        await store.DeleteByDocumentIdAsync("doc-b", ct);
        Assert.Equal(1, await store.GetDistinctDocumentCountAsync(ct));
    }

    [Fact]
    public async Task GetDocumentIdsAsync_ListsEachDocumentOnce_AndAllowsDeletingOnTheWay()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync();
        Assert.Empty(await store.GetDocumentIdsAsync(ct).ToListAsync(ct));

        // More documents than one page of a relational store (1,000), with ids a linguistic collation orders unlike bytes do.
        string[] prefixes = ["a-", "B_", "a/", "\uAC00 "];
        var documentIds = Enumerable.Range(0, 1_050).Select(i => prefixes[i % prefixes.Length] + i).ToList();
        var chunks = documentIds.Select((documentId, i) => ChunkOf(documentId, "list-" + i, i)).ToList();
        chunks.Add(ChunkOf(documentIds[0], "list-second", 1));
        await store.StoreBatchAsync(chunks, ct);

        var listed = new List<string>();
        await foreach (var documentId in store.GetDocumentIdsAsync(ct))
        {
            listed.Add(documentId);
            if (listed.Count % 100 == 0)
                Assert.True(await store.DeleteByDocumentIdAsync(documentId, ct));
        }

        Assert.Equal(documentIds.Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));
        Assert.Equal(1_040, await store.GetDocumentIdsAsync(ct).CountAsync(ct));

        DocumentChunk ChunkOf(string documentId, string id, int axis)
        {
            var chunk = CreateChunk(id, "text of " + id, axis);
            chunk.DocumentId = documentId;
            return chunk;
        }
    }
}
