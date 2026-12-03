using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using Xunit;

namespace FluxIndex.Core.Tests.Contract;

/// <summary>
/// Shared chunk-identity contract suite for <see cref="IKeywordSearchService"/> implementations, the
/// keyword-index counterpart of <see cref="VectorStoreChunkIdentityContractSuite"/>: a chunk id is the
/// row key, and indexing an id that is already indexed replaces its postings rather than adding a
/// second set. Derive a concrete class per implementation and implement <see cref="CreateServiceAsync"/>.
///
/// <para>
/// This suite exists because the relational implementations replaced (delete postings, upsert row,
/// re-post) while the in-memory BM25 index appended a second posting per term and counted the chunk
/// twice — the same call, two meanings, each green in its own tests.
/// </para>
/// </summary>
public abstract class KeywordSearchChunkIdentityContractSuite
{
    /// <summary>Creates a fresh, empty keyword index.</summary>
    protected abstract Task<IKeywordSearchService> CreateServiceAsync();

    private static DocumentChunk CreateChunk(string id, string content, int chunkIndex = 0, string documentId = "doc-1") => new()
    {
        Id = id,
        DocumentId = documentId,
        ChunkIndex = chunkIndex,
        Content = content,
        TokenCount = 3
    };

    [Fact]
    public async Task IndexChunksAsync_SameIdTwice_ReplacesThePostings()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();

        await service.IndexChunksAsync([CreateChunk("dup", "alpha beta gamma")], ct);
        await service.IndexChunksAsync([CreateChunk("dup", "delta epsilon zeta")], ct);

        var newWording = await service.SearchAsync("delta", cancellationToken: ct);
        var hit = Assert.Single(newWording);
        Assert.Equal("dup", hit.Chunk.Id);
        Assert.Equal("delta epsilon zeta", hit.Chunk.Content);

        var oldWording = await service.SearchAsync("alpha", cancellationToken: ct);
        Assert.Empty(oldWording);

        var stats = await service.GetStatisticsAsync(ct);
        Assert.Equal(1, stats.TotalDocuments);
    }

    [Fact]
    public async Task AChunkWithNoTerms_IsHeldUnderItsId_ButNeverMatches()
    {
        // A caller that checks both legs of a document by id (an audit, a re-index that removes what it
        // did not write again) needs every chunk it indexed to come back from GetChunkIdsByDocumentIdAsync.
        // A chunk whose text analyzes to no terms is still a chunk of the document; it just has nothing to match.
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();

        await service.IndexChunksAsync([CreateChunk("words", "alpha beta", 0), CreateChunk("rule", "--- | --- !!!", 1)], ct);

        Assert.Equal(["rule", "words"], (await service.GetChunkIdsByDocumentIdAsync("doc-1", ct)).Order(StringComparer.Ordinal));
        Assert.Equal("words", Assert.Single(await service.SearchAsync("alpha", cancellationToken: ct)).Chunk.Id);

        // Re-indexed to text with terms, it matches; re-indexed back to none, it stays held and stops matching.
        await service.IndexChunkAsync(CreateChunk("rule", "gamma", 1), ct);
        Assert.Equal("rule", Assert.Single(await service.SearchAsync("gamma", cancellationToken: ct)).Chunk.Id);
        await service.IndexChunkAsync(CreateChunk("rule", "... ???", 1), ct);
        Assert.Empty(await service.SearchAsync("gamma", cancellationToken: ct));
        Assert.Contains("rule", await service.GetChunkIdsByDocumentIdAsync("doc-1", ct));

        // Removal takes it like any other chunk.
        await service.DeleteChunksAsync(["rule"], ct);
        Assert.Equal(["words"], await service.GetChunkIdsByDocumentIdAsync("doc-1", ct));
    }

    [Fact]
    public async Task ReplaceDocumentsAsync_ReplacesTheDocumentsChunks_AndLeavesOthers()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();
        await service.IndexChunksAsync(
        [
            CreateChunk("d1-a", "alpha bravo", 0),
            CreateChunk("d1-b", "charlie delta", 1),
            CreateChunk("d2-a", "alpha echo", 0, documentId: "doc-2"),
        ], ct);

        await service.ReplaceDocumentsAsync(["doc-1"], [CreateChunk("d1-new", "foxtrot golf", 0)], ct);

        Assert.Empty(await service.SearchAsync("charlie", cancellationToken: ct));
        Assert.Equal("d2-a", Assert.Single(await service.SearchAsync("alpha", cancellationToken: ct)).Chunk.Id);
        Assert.Equal("d1-new", Assert.Single(await service.SearchAsync("foxtrot", cancellationToken: ct)).Chunk.Id);
        Assert.Equal(["d1-new"], await service.GetChunkIdsByDocumentIdAsync("doc-1", ct));
        Assert.Equal(2, (await service.GetStatisticsAsync(ct)).TotalDocuments);
    }

    [Fact]
    public async Task ReplaceDocumentsAsync_WithNoChunks_RemovesTheDocument()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();
        await service.IndexChunksAsync([CreateChunk("d1-a", "alpha bravo", 0)], ct);

        await service.ReplaceDocumentsAsync(["doc-1"], [], ct);

        Assert.Empty(await service.SearchAsync("alpha", cancellationToken: ct));
        Assert.Equal(0, (await service.GetStatisticsAsync(ct)).TotalDocuments);
    }

    [Fact]
    public async Task IndexChunksAsync_SameIdTwiceWithTheSameContent_IsOneRow()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();

        await service.IndexChunksAsync([CreateChunk("same", "alpha beta gamma")], ct);
        await service.IndexChunksAsync([CreateChunk("same", "alpha beta gamma")], ct);

        var hits = await service.SearchAsync("alpha", cancellationToken: ct);
        Assert.Single(hits);
        Assert.Equal(1, (await service.GetStatisticsAsync(ct)).TotalDocuments);
    }

    [Fact]
    public async Task DeleteChunkAsync_RemovesTheChunkFromSearch()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();

        await service.IndexChunksAsync(
        [
            CreateChunk("keep", "alpha beta", 0),
            CreateChunk("drop", "alpha gamma", 1)
        ], ct);
        await service.DeleteChunkAsync("drop", ct);

        var hits = await service.SearchAsync("alpha", cancellationToken: ct);
        var hit = Assert.Single(hits);
        Assert.Equal("keep", hit.Chunk.Id);
        Assert.Equal(1, (await service.GetStatisticsAsync(ct)).TotalDocuments);
    }

    [Fact]
    public async Task DeleteChunksAsync_RemovesExactlyTheGivenChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();

        await service.IndexChunksAsync(
        [
            CreateChunk("a-0", "alpha beta", 0, "doc-a"),
            CreateChunk("a-1", "alpha gamma", 1, "doc-a"),
            CreateChunk("a-2", "alpha delta", 2, "doc-a"),
            CreateChunk("b-0", "gamma epsilon", 0, "doc-b")
        ], ct);

        // Unknown and blank ids are ignored, a repeated id is deleted once.
        await service.DeleteChunksAsync(["a-0", "a-1", "a-1", "never-indexed", " "], ct);

        Assert.Equal(["a-2"], await service.GetChunkIdsByDocumentIdAsync("doc-a", ct));
        Assert.Equal(["b-0"], await service.GetChunkIdsByDocumentIdAsync("doc-b", ct));
        Assert.Empty(await service.SearchAsync("beta", cancellationToken: ct));

        // A term the deleted chunks shared with a surviving chunk keeps its postings for that chunk only.
        var gamma = Assert.Single(await service.SearchAsync("gamma", cancellationToken: ct));
        Assert.Equal("b-0", gamma.Chunk.Id);
        Assert.Equal(2, (await service.GetStatisticsAsync(ct)).TotalDocuments);
    }

    [Fact]
    public async Task DeleteChunksAsync_WithNoIds_IsANoOp()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();
        await service.IndexChunksAsync([CreateChunk("keep", "alpha beta")], ct);

        await service.DeleteChunksAsync([], ct);

        Assert.Single(await service.SearchAsync("alpha", cancellationToken: ct));
    }

    [Fact]
    public async Task GetChunkIdsByDocumentIdAsync_ReturnsThisIndexesOwnIdsForTheDocumentOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();

        await service.IndexChunksAsync(
        [
            CreateChunk("a-0", "alpha beta", 0, "doc-a"),
            CreateChunk("a-1", "alpha gamma", 1, "doc-a"),
            CreateChunk("b-0", "alpha delta", 0, "doc-b")
        ], ct);

        var ids = await service.GetChunkIdsByDocumentIdAsync("doc-a", ct);
        Assert.Equal(["a-0", "a-1"], ids.Order());

        Assert.Empty(await service.GetChunkIdsByDocumentIdAsync("doc-none", ct));
    }

    [Fact]
    public async Task GetChunkIdsByDocumentIdAsync_AfterReindexingAnIdAndDeletingAnother_ReflectsTheIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        var service = await CreateServiceAsync();

        await service.IndexChunksAsync(
        [
            CreateChunk("a-0", "alpha beta", 0, "doc-a"),
            CreateChunk("a-1", "alpha gamma", 1, "doc-a")
        ], ct);
        await service.IndexChunksAsync([CreateChunk("a-0", "alpha epsilon", 0, "doc-a")], ct);
        await service.DeleteChunkAsync("a-1", ct);

        // A generation swap deletes previous-minus-attempted by these ids: a duplicate would delete a
        // row that was just written, a stale id would delete nothing and leave the row behind.
        var ids = await service.GetChunkIdsByDocumentIdAsync("doc-a", ct);
        Assert.Equal(["a-0"], ids);
    }
}
