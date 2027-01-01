using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.SDK;
using FluxIndex.Storage.SQLite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace FluxIndex.SDK.Tests;

/// <summary>
/// Switching the embedding model of a plain SQLite store (<see cref="Indexer.SwitchEmbeddingAsync"/>): the store keeps one
/// table per embedding space, builds the next model's space beside the active one, and makes it active once it holds every
/// chunk. A database written before spaces existed switches without migration — its <c>vectors</c> table is the first space.
/// </summary>
public sealed class EmbeddingSwitchTests : IAsyncDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"fluxindex-switch-{Guid.NewGuid():N}.db");
    private readonly List<FluxIndexContext> _contexts = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var context in _contexts)
            await context.DisposeAsync();
        foreach (var path in new[] { _db, _db + "-wal", _db + "-shm" })
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    private FluxIndexContext Context(FakeEmbedder embedder)
    {
        var context = (FluxIndexContext)FluxIndexContext.CreateBuilder()
            .UseSQLite(_db)
            .UseEmbeddingService(embedder)
            .SuppressStartupMessages()
            .AddSQLiteStorage()
            .Build();
        _contexts.Add(context);
        return context;
    }

    private static IVectorStore BoundStore(FluxIndexContext context, FakeEmbedder embedder)
    {
        var store = context.ServiceProvider.GetRequiredService<IVectorStore>();
        store.BindIdentity(embedder.GetIdentity());
        return store;
    }

    private static async Task IndexAsync(FluxIndexContext context, int documents, string prefix = "d")
    {
        for (var i = 0; i < documents; i++)
            await context.Indexer.IndexDocumentAsync($"document {prefix}{i} about printers, paper trays and toner number {i}", $"{prefix}{i:00}", cancellationToken: Ct);
    }

    private List<string> Tables()
    {
        using var connection = new SqliteConnection($"Data Source={_db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND (name = 'vectors' OR name LIKE 'vectors\\_%' ESCAPE '\\')";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    private List<string> Indexes(string table)
    {
        using var connection = new SqliteConnection($"Data Source={_db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = $t AND sql IS NOT NULL";
        command.Parameters.AddWithValue("$t", table);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    private long RowsIn(string table)
    {
        using var connection = new SqliteConnection($"Data Source={_db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return (long)command.ExecuteScalar()!;
    }

    [Fact(Timeout = 60_000)]
    public async Task ADatabaseWrittenByModelA_SwitchesToB_WithoutMigration_AndSearchAnswersFromBsSpace()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 8);
        var contextA = Context(a);
        await IndexAsync(contextA, 6);
        var chunks = RowsIn("vectors");
        Tables().Should().Equal("vectors");

        var result = await contextA.Indexer.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 4 }, Ct);

        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);
        result.Embedded.Should().Be((int)chunks);
        result.Skipped.Should().Be(0);
        Tables().Should().HaveCount(2).And.Contain("vectors", "the previous space stays until it is dropped");
        var newSpace = Tables().Single(t => t != "vectors");
        Indexes(newSpace).Should().HaveCount(Indexes("vectors").Count, "a new space gets the same indexes as the first one")
            .And.OnlyContain(i => i.Contains(newSpace, StringComparison.Ordinal));
        RowsIn("vectors").Should().Be(chunks);

        var storeB = BoundStore(Context(b), b);
        (await storeB.GetRecordedIdentityAsync(Ct)).Should().Be(b.GetIdentity());
        var target = (await storeB.GetByDocumentIdAsync("d03", Ct)).First();
        var hits = (await storeB.SearchAsync(b.Embed(target.Content), topK: 3, cancellationToken: Ct)).ToList();
        hits.Should().NotBeEmpty();
        hits.Should().OnlyContain(h => h.Embedding!.Length == 8, "every vector searched is the next model's");
        hits[0].Id.Should().Be(target.Id);
        hits[0].Embedding.Should().Equal(b.Embed(target.Content));
        (await storeB.CountAsync(Ct)).Should().Be((int)chunks);

        // Calling again is a no-op.
        (await contextA.Indexer.SwitchEmbeddingAsync(b, cancellationToken: Ct)).Outcome.Should().Be(EmbeddingSwitchOutcome.AlreadyCurrent);
    }

    [Fact(Timeout = 60_000)]
    public async Task AnInterruptedSwitch_LeavesAActive_AndTheNextCallEmbedsOnlyTheRest()
    {
        var a = new FakeEmbedder("model-a", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 10);
        var chunks = (int)RowsIn("vectors");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var b = new FakeEmbedder("model-b", 4) { OnBatch = n => { if (n == 3) cts.Cancel(); } };
        var cut = async () => await contextA.Indexer.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 2 }, cts.Token);
        await cut.Should().ThrowAsync<OperationCanceledException>();

        // A still answers: a fresh A-bound store searches A's vectors.
        var storeA = BoundStore(Context(a), a);
        (await storeA.GetRecordedIdentityAsync(Ct)).Should().Be(a.GetIdentity());
        var probe = (await storeA.GetByDocumentIdAsync("d05", Ct)).First();
        (await storeA.SearchAsync(a.Embed(probe.Content), topK: 1, cancellationToken: Ct)).Single().Id.Should().Be(probe.Id);

        b.OnBatch = null;
        var result = await contextA.Indexer.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 2 }, Ct);

        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);
        result.Embedded.Should().Be(chunks - 4, "the two batches written before the cancellation are not embedded again");
        result.Skipped.Should().Be(4);
    }

    [Fact(Timeout = 60_000)]
    public async Task AFailingBatch_LeavesAActive_AndTheBuiltSpaceCanBeDropped()
    {
        var a = new FakeEmbedder("model-a", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 6);

        var b = new FakeEmbedder("model-b", 4) { OnBatch = n => { if (n == 2) throw new HttpRequestException("embedding endpoint down"); } };
        var failing = async () => await contextA.Indexer.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 2 }, Ct);
        await failing.Should().ThrowAsync<HttpRequestException>();

        var storeA = BoundStore(Context(a), a);
        (await storeA.GetRecordedIdentityAsync(Ct)).Should().Be(a.GetIdentity());
        Tables().Should().HaveCount(2, "the first batch was written to the new space");

        (await contextA.Indexer.DropEmbeddingSpaceAsync(b.GetIdentity(), Ct)).Should().BeTrue();
        Tables().Should().Equal("vectors");
    }

    [Fact(Timeout = 60_000)]
    public async Task ChunksWrittenAndRewrittenDuringTheSwitch_EndUpInTheNewSpace()
    {
        var a = new FakeEmbedder("model-a", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 6);

        // A second process still on model A writes while the switch is building.
        var writerContext = Context(a);
        var writer = BoundStore(writerContext, a);
        string? rewrittenId = null;
        var b = new FakeEmbedder("model-b", 4);
        b.OnBatchAsync = async n =>
        {
            if (n != 2)
                return;
            // Batch 1 is already in the new space; rewrite one of its chunks and add a whole new document.
            var first = (await writer.GetChunksByIdsAsync((await AllIdsAsync(writer)).Take(1), Ct)).Single();
            rewrittenId = first.Id;
            first.Content = "rewritten text about laser printers";
            first.Embedding = a.Embed(first.Content);
            (await writer.UpdateAsync(first, Ct)).Should().BeTrue();
            await writerContext.Indexer.IndexDocumentAsync("a document written during the switch about staplers", "late", cancellationToken: Ct);
        };

        var result = await contextA.Indexer.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 2 }, Ct);
        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);

        var storeB = BoundStore(Context(b), b);
        var late = (await storeB.GetByDocumentIdAsync("late", Ct)).ToList();
        late.Should().NotBeEmpty();
        late.Should().OnlyContain(c => c.Embedding!.SequenceEqual(b.Embed(c.Content)));
        var rewritten = await storeB.GetAsync(rewrittenId!, Ct);
        rewritten!.Content.Should().Be("rewritten text about laser printers");
        rewritten.Embedding.Should().Equal(b.Embed(rewritten.Content), "the rewrite is embedded again, not left with the old text's vector");
    }

    private static async Task<List<string>> AllIdsAsync(IVectorStore store)
    {
        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
            ids.AddRange(await store.GetChunkIdsByDocumentIdAsync($"d{i:00}", Ct));
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    [Fact(Timeout = 60_000)]
    public async Task AStoreBoundToA_OpenedBeforeTheSwitch_IsRefusedOnItsNextSearchAndWrite()
    {
        var a = new FakeEmbedder("model-a", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 3);
        var stale = BoundStore(Context(a), a);
        var chunk = (await stale.GetByDocumentIdAsync("d01", Ct)).First();
        (await stale.SearchAsync(a.Embed(chunk.Content), topK: 1, cancellationToken: Ct)).Should().NotBeEmpty("it has checked its binding once");

        (await contextA.Indexer.SwitchEmbeddingAsync(new FakeEmbedder("model-b", 4), cancellationToken: Ct))
            .Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);

        (await stale.Awaiting(s => s.SearchAsync(a.Embed(chunk.Content), topK: 1, cancellationToken: Ct))
                .Should().ThrowAsync<EmbeddingModelMismatchException>())
            .Which.StoredIdentity.Model.Should().Be("model-b");
        chunk.Id = Guid.NewGuid().ToString();
        await stale.Awaiting(s => s.StoreAsync(chunk, Ct)).Should().ThrowAsync<EmbeddingModelMismatchException>();
        await contextA.Indexer.Awaiting(i => i.IndexDocumentAsync("more text", "x", cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>("the switching indexer is still configured with model A");
        var switchingStore = contextA.ServiceProvider.GetRequiredService<IVectorStore>();
        await switchingStore.Awaiting(s => s.SearchAsync(a.Embed(chunk.Content), topK: 1, cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>("the context that ran the switch searches with model A too");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFailingProbe_OrAProbeOfTheWrongDimension_ChangesNothing()
    {
        var a = new FakeEmbedder("model-a", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 3);

        var down = new FakeEmbedder("model-b", 4) { ProbeFailure = new HttpRequestException("no such model") };
        await contextA.Indexer.Awaiting(i => i.SwitchEmbeddingAsync(down, cancellationToken: Ct)).Should().ThrowAsync<HttpRequestException>();

        var wrongDimension = new FakeEmbedder("model-b", 8) { ActualDimension = 6 };
        await contextA.Indexer.Awaiting(i => i.SwitchEmbeddingAsync(wrongDimension, cancellationToken: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*6-dimensional probe*dimension 8*");

        down.BatchCalls.Should().Be(0);
        wrongDimension.BatchCalls.Should().Be(0);
        Tables().Should().Equal("vectors");
        (await BoundStore(Context(a), a).GetRecordedIdentityAsync(Ct)).Should().Be(a.GetIdentity());
    }

    [Fact(Timeout = 60_000)]
    public async Task DroppingASpace_RefusesTheActiveOne_AndRemovesAnOldOne()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 3);
        await contextA.Indexer.SwitchEmbeddingAsync(b, cancellationToken: Ct);
        var spaceB = Tables().Single(t => t != "vectors");

        await contextA.Indexer.Awaiting(i => i.DropEmbeddingSpaceAsync(b.GetIdentity(), Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*active space*");
        RowsIn(spaceB).Should().Be(3);

        (await contextA.Indexer.DropEmbeddingSpaceAsync(a.GetIdentity(), Ct)).Should().BeTrue();
        RowsIn("vectors").Should().Be(0);
        (await contextA.Indexer.DropEmbeddingSpaceAsync(a.GetIdentity(), Ct)).Should().BeFalse("it is gone");

        // B keeps answering after the old space is gone.
        var storeB = BoundStore(Context(b), b);
        (await storeB.CountAsync(Ct)).Should().Be(3);
        // Switching back to A builds A's space again, now in a table of its own.
        await Context(b).Indexer.SwitchEmbeddingAsync(a, cancellationToken: Ct);
        (await BoundStore(Context(a), a).CountAsync(Ct)).Should().Be(3);
    }

    [Fact(Timeout = 60_000)]
    public async Task ClearingAfterASwitch_RemovesEverySpace_AndTheNextModelStartsFresh()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 3);
        await contextA.Indexer.SwitchEmbeddingAsync(b, cancellationToken: Ct);

        var storeB = BoundStore(Context(b), b);
        await storeB.ClearAsync(Ct);

        Tables().Should().Equal("vectors");
        RowsIn("vectors").Should().Be(0);
        var c = new FakeEmbedder("model-c", 4);
        var contextC = Context(c);
        await IndexAsync(contextC, 2);
        (await BoundStore(contextC, c).GetRecordedIdentityAsync(Ct)).Should().Be(c.GetIdentity());
        RowsIn("vectors").Should().Be(2);
    }

    [Fact(Timeout = 60_000)]
    public async Task ASpaceThatNeverConverges_StopsAfterTheBoundedPasses_WithTheIncompleteException()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var store = NSubstitute.Substitute.For<IVectorStore>();
        store.SupportsEmbeddingSpaces.Returns(true);
        store.GetRecordedIdentityAsync(NSubstitute.Arg.Any<CancellationToken>()).Returns(a.GetIdentity());
        store.GetChunkIdsMissingFromSpaceAsync(NSubstitute.Arg.Any<EmbeddingIdentity>(), NSubstitute.Arg.Any<int>(), NSubstitute.Arg.Any<CancellationToken>())
            .Returns(Array.Empty<string>());
        store.TryActivateSpaceAsync(NSubstitute.Arg.Any<EmbeddingIdentity>(), NSubstitute.Arg.Any<CancellationToken>()).Returns(false);
        var indexer = new Indexer(
            store, NSubstitute.Substitute.For<IDocumentRepository>(), a, NSubstitute.Substitute.For<IChunkingService>(), new IndexerOptions());

        (await indexer.Awaiting(i => i.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { MaxPasses = 3 }, Ct))
                .Should().ThrowAsync<EmbeddingSwitchIncompleteException>())
            .Which.Passes.Should().Be(3);
        await store.Received(3).TryActivateSpaceAsync(b.GetIdentity(), NSubstitute.Arg.Any<CancellationToken>());
    }

    [Fact(Timeout = 60_000)]
    public async Task AChunkWrittenAfterTheBuildButBeforeTheFlip_IsEmbeddedInASecondPass()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var contextA = Context(a);
        await IndexAsync(contextA, 3);
        var chunks = (int)RowsIn("vectors");
        var real = contextA.ServiceProvider.GetRequiredService<IVectorStore>();
        var writer = BoundStore(Context(a), a);
        var activations = 0;

        // Forward what the switch uses to the real store; write a chunk in the active space just before the first flip.
        var store = Substitute.For<IVectorStore>();
        store.SupportsEmbeddingSpaces.Returns(true);
        store.GetRecordedIdentityAsync(Arg.Any<CancellationToken>()).Returns(ci => real.GetRecordedIdentityAsync(ci.Arg<CancellationToken>()));
        store.GetChunkIdsMissingFromSpaceAsync(Arg.Any<EmbeddingIdentity>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => real.GetChunkIdsMissingFromSpaceAsync(ci.ArgAt<EmbeddingIdentity>(0), ci.ArgAt<int>(1), ci.ArgAt<CancellationToken>(2)));
        store.GetChunksByIdsAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => real.GetChunksByIdsAsync(ci.ArgAt<IEnumerable<string>>(0), ci.ArgAt<CancellationToken>(1)));
        store.StoreInSpaceAsync(Arg.Any<EmbeddingIdentity>(), Arg.Any<IReadOnlyList<DocumentChunk>>(), Arg.Any<CancellationToken>())
            .Returns(ci => real.StoreInSpaceAsync(ci.ArgAt<EmbeddingIdentity>(0), ci.ArgAt<IReadOnlyList<DocumentChunk>>(1), ci.ArgAt<CancellationToken>(2)));
        store.CountAsync(Arg.Any<CancellationToken>()).Returns(ci => real.CountAsync(ci.Arg<CancellationToken>()));
        store.TryActivateSpaceAsync(Arg.Any<EmbeddingIdentity>(), Arg.Any<CancellationToken>()).Returns(async ci =>
        {
            if (++activations == 1)
            {
                var late = DocumentChunk.Create("late", "a chunk written just before the flip about staplers", 0, 1);
                late.Embedding = a.Embed(late.Content);
                await writer.StoreAsync(late, Ct);
            }
            return await real.TryActivateSpaceAsync(ci.ArgAt<EmbeddingIdentity>(0), ci.ArgAt<CancellationToken>(1));
        });
        var indexer = new Indexer(store, Substitute.For<IDocumentRepository>(), a, Substitute.For<IChunkingService>(), new IndexerOptions());

        var result = await indexer.SwitchEmbeddingAsync(b, cancellationToken: Ct);

        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);
        activations.Should().Be(2, "the first flip found the space one chunk short");
        result.Embedded.Should().Be(chunks + 1);
        var storeB = BoundStore(Context(b), b);
        (await storeB.GetByDocumentIdAsync("late", Ct)).Single().Embedding.Should().Equal(b.Embed("a chunk written just before the flip about staplers"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AStoreThatDoesNotKeepSpaceWrites_StopsTheBuild_InsteadOfLoopingForever()
    {
        var a = new FakeEmbedder("model-a", 4);
        var chunk = DocumentChunk.Create("doc", "text that is never kept", 0, 1);
        var store = Substitute.For<IVectorStore>();
        store.SupportsEmbeddingSpaces.Returns(true);
        store.GetRecordedIdentityAsync(Arg.Any<CancellationToken>()).Returns(a.GetIdentity());
        store.GetChunkIdsMissingFromSpaceAsync(Arg.Any<EmbeddingIdentity>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([chunk.Id]);
        store.GetChunksByIdsAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(_ => [new DocumentChunk { Id = chunk.Id, DocumentId = "doc", Content = chunk.Content, TotalChunks = 1 }]);
        var indexer = new Indexer(store, Substitute.For<IDocumentRepository>(), a, Substitute.For<IChunkingService>(), new IndexerOptions());

        await indexer.Awaiting(i => i.SwitchEmbeddingAsync(new FakeEmbedder("model-b", 4), cancellationToken: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{chunk.Id}'*after it was written*");
        await store.Received(1).StoreInSpaceAsync(Arg.Any<EmbeddingIdentity>(), Arg.Any<IReadOnlyList<DocumentChunk>>(), Arg.Any<CancellationToken>());
    }

    private FluxIndexContext HeadingContext(FakeEmbedder embedder)
    {
        var context = (FluxIndexContext)FluxIndexContext.CreateBuilder()
            .EmbedHeadings()
            .UseSQLite(_db)
            .UseEmbeddingService(embedder)
            .SuppressStartupMessages()
            .AddSQLiteStorage()
            .Build();
        _contexts.Add(context);
        return context;
    }

    private static Document Leaflet(string id, string title)
    {
        var document = Document.Create(id);
        document.AddChunk(new DocumentChunk
        {
            Id = id + "-0",
            DocumentId = id,
            Content = "one tablet a day",
            TotalChunks = 1,
            Metadata = new Dictionary<string, object> { ["title"] = title, ["heading_path"] = "Dosage" },
        });
        return document;
    }

    [Fact(Timeout = 60_000)]
    public async Task EmbedHeadings_EmbedsTheTitleAndHeadings_AndStoresTheChunkAlone()
    {
        var embedder = new FakeEmbedder("model-a", 4);
        var context = HeadingContext(embedder);

        await context.Indexer.IndexDocumentAsync(Leaflet("a", "Aspirin"), cancellationToken: Ct);
        await context.Indexer.IndexBatchAsync([Leaflet("b", "Ibuprofen")], cancellationToken: Ct);

        var store = context.ServiceProvider.GetRequiredService<IVectorStore>();
        var a = (await store.GetByDocumentIdAsync("a", Ct)).Single();
        var b = (await store.GetByDocumentIdAsync("b", Ct)).Single();
        a.Content.Should().Be("one tablet a day");
        a.Embedding.Should().Equal(embedder.Embed("Aspirin > Dosage\n\none tablet a day"));
        b.Embedding.Should().Equal(embedder.Embed("Ibuprofen > Dosage\n\none tablet a day"));
    }

    [Fact(Timeout = 60_000)]
    public async Task AnIndexBuiltWithoutHeadings_RefusesThem_UntilItIsSwitchedInPlace()
    {
        var embedder = new FakeEmbedder("model-a", 4);
        var plain = Context(embedder);
        await plain.Indexer.IndexDocumentAsync(Leaflet("a", "Aspirin"), cancellationToken: Ct);

        await HeadingContext(embedder).Indexer.Awaiting(i => i.IndexDocumentAsync(Leaflet("b", "Ibuprofen"), cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();
        var result = await plain.Indexer.SwitchEmbeddingAsync(new HeadingEmbeddingService(embedder), cancellationToken: Ct);

        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);
        var switched = HeadingContext(embedder);
        await switched.Indexer.IndexDocumentAsync(Leaflet("b", "Ibuprofen"), cancellationToken: Ct);
        var store = switched.ServiceProvider.GetRequiredService<IVectorStore>();
        (await store.GetByDocumentIdAsync("a", Ct)).Single().Embedding.Should().Equal(embedder.Embed("Aspirin > Dosage\n\none tablet a day"));
    }

    private FluxIndexContext VecContext(FakeEmbedder embedder)
    {
        var context = (FluxIndexContext)FluxIndexContext.CreateBuilder()
            .UseEmbeddingService(embedder)
            .SuppressStartupMessages()
            .ConfigureServices(services => services.AddSQLiteVecVectorStore(o =>
            {
                o.DatabasePath = _db;
                o.UseSQLiteVec = true;
                o.VectorDimension = embedder.GetEmbeddingDimension();
                o.FallbackToInMemoryOnError = false;
            }))
            .Build();
        _contexts.Add(context);
        return context;
    }

    private static async Task<bool> SqliteVecAvailableAsync()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new SQLiteVecOptions { FallbackToInMemoryOnError = true });
        var loader = new SQLiteVecExtensionLoader(Microsoft.Extensions.Logging.Abstractions.NullLogger<SQLiteVecExtensionLoader>.Instance, options);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        return await loader.LoadExtensionAsync(connection, Ct);
    }

    [Fact(Timeout = 60_000)]
    public async Task ASqliteVecDatabase_SwitchesToB_AndAStoreStillBoundToAIsRefused()
    {
        if (!await SqliteVecAvailableAsync())
            Assert.Skip("The sqlite-vec native extension is not available on this machine.");
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 8);
        var contextA = VecContext(a);
        await IndexAsync(contextA, 6);
        var stale = BoundStore(VecContext(a), a);
        var chunks = await stale.CountAsync(Ct);

        var result = await contextA.Indexer.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 4 }, Ct);

        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);
        result.Embedded.Should().Be(chunks);
        var storeB = BoundStore(VecContext(b), b);
        (await storeB.GetRecordedIdentityAsync(Ct)).Should().Be(b.GetIdentity());
        var target = (await storeB.GetByDocumentIdAsync("d03", Ct)).First();
        var hits = (await storeB.SearchAsync(b.Embed(target.Content), topK: 1, cancellationToken: Ct)).ToList();
        hits.Should().ContainSingle().Which.Id.Should().Be(target.Id);
        await stale.Awaiting(s => s.SearchAsync(a.Embed(target.Content), topK: 1, cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();
        (await contextA.Indexer.SwitchEmbeddingAsync(b, cancellationToken: Ct)).Outcome.Should().Be(EmbeddingSwitchOutcome.AlreadyCurrent);
        (await contextA.Indexer.DropEmbeddingSpaceAsync(a.GetIdentity(), Ct)).Should().BeTrue();
    }

    /// <summary>
    /// Deterministic vectors from SHA-256 of model and text (never <c>string.GetHashCode</c>, which differs per process).
    /// </summary>
    private sealed class FakeEmbedder(string model, int dimension) : IEmbeddingService
    {
        public Action<int>? OnBatch { get; set; }
        public Func<int, Task>? OnBatchAsync { get; set; }
        public Exception? ProbeFailure { get; init; }
        public int ActualDimension { get; init; } = dimension;
        public int BatchCalls { get; private set; }

        public float[] Embed(string text)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(model + "\n" + text));
            var vector = new float[ActualDimension];
            for (var i = 0; i < vector.Length; i++)
                vector[i] = (bytes[i % bytes.Length] - 127.5f) / 127.5f;
            return vector;
        }

        public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ProbeFailure is not null)
                throw ProbeFailure;
            return Task.FromResult(Embed(text));
        }

        public async Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
        {
            BatchCalls++;
            OnBatch?.Invoke(BatchCalls);
            if (OnBatchAsync is not null)
                await OnBatchAsync(BatchCalls);
            cancellationToken.ThrowIfCancellationRequested();
            return texts.Select(Embed).ToList();
        }

        public int GetEmbeddingDimension() => dimension;
        public string GetModelName() => model;
        public EmbeddingIdentity GetIdentity() => new() { Provider = "test", Model = model, Dimension = dimension };
    }
}
