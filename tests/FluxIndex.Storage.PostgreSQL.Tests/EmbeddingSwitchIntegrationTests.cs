using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.SDK;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// Switching the embedding model of a PostgreSQL store (<see cref="Indexer.SwitchEmbeddingAsync"/>): each embedding space is
/// its own table with its own <c>vector(N)</c> column and indexes, the existing <c>vectors</c> table is the space of the
/// model that wrote it (no migration), and the new space becomes active in one transaction once it holds every chunk.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class EmbeddingSwitchIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();
    private readonly List<ServiceProvider> _providers = [];
    private string _db = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        var name = "switch_" + Guid.NewGuid().ToString("N")[..8];
        await ExecuteAsync(_container.GetConnectionString(), $"CREATE DATABASE {name}");
        _db = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
        new PostgreSQLStorageInitializer().InitializeSync(Provider(4));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in _providers)
            await provider.DisposeAsync();
        await _container.DisposeAsync();
    }

    private ServiceProvider Provider(int dimensions)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore(_db, dimensions, autoMigrate: true);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    private PostgreSQLVectorStore Store(FakeEmbedder embedder)
    {
        var store = (PostgreSQLVectorStore)Provider(embedder.Dimension).CreateScope().ServiceProvider.GetRequiredService<IVectorStore>();
        store.BindIdentity(embedder.GetIdentity());
        return store;
    }

    private static Indexer IndexerOver(IVectorStore store, FakeEmbedder embedder) =>
        new(store, Substitute.For<IDocumentRepository>(), embedder, Substitute.For<IChunkingService>(), new IndexerOptions());

    private static DocumentChunk Chunk(FakeEmbedder embedder, string id, string content) => new()
    {
        Id = id, DocumentId = "doc-" + id, Content = content, ChunkIndex = 0, TotalChunks = 1, TokenCount = 1, Embedding = embedder.Embed(content),
    };

    private static async Task SeedAsync(IVectorStore store, FakeEmbedder embedder, int count)
    {
        for (var i = 0; i < count; i++)
            await store.StoreAsync(Chunk(embedder, $"c{i:00}", $"chunk {i} about printers and toner"), Ct);
    }

    [Fact]
    public async Task ADatabaseWrittenByModelA_SwitchesToB_WithoutMigration_IntoATableOfItsOwnDimensionAndIndexes()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 8);
        var storeA = Store(a);
        await SeedAsync(storeA, a, 6);

        var result = await IndexerOver(storeA, a).SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 4 }, Ct);

        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);
        result.Embedded.Should().Be(6);
        var tables = await VectorTablesAsync();
        tables.Should().HaveCount(2).And.Contain("vectors", "the previous space stays until it is dropped");
        var space = tables.Single(t => t != "vectors");
        (await ScalarAsync<long>("SELECT COUNT(*) FROM vectors")).Should().Be(6);
        (await ColumnTypeAsync(space)).Should().Be("vector(8)");
        (await ColumnTypeAsync("vectors")).Should().Be("vector(4)");
        var indexes = await IndexesAsync(space);
        indexes.Should().HaveCount((await IndexesAsync("vectors")).Count, "a new space gets the same indexes as the first one");
        indexes.Should().Contain(i => i.Contains("hnsw", StringComparison.Ordinal) && i.Contains("vector_cosine_ops", StringComparison.Ordinal));

        var storeB = Store(b);
        (await storeB.GetRecordedIdentityAsync(Ct)).Should().Be(b.GetIdentity());
        var hit = (await storeB.SearchAsync(b.Embed("chunk 3 about printers and toner"), topK: 1, cancellationToken: Ct)).Single();
        hit.Id.Should().Be("c03");
        hit.Embedding.Should().Equal(b.Embed("chunk 3 about printers and toner"));

        // Startup measures the active space: a process configured for B starts; one still configured for A is told how to move.
        await using var source = Npgsql.NpgsqlDataSource.Create(_db);
        PostgreSQLStorageInitializer.EnsureVectorSizeMatches(source, 8);
        var stale = () => PostgreSQLStorageInitializer.EnsureVectorSizeMatches(source, 4);
        stale.Should().Throw<InvalidOperationException>().WithMessage($"*{space}*vector(8)*SwitchEmbeddingAsync*");
    }

    [Fact]
    public async Task AnInterruptedSwitch_LeavesAActive_AndTheNextCallEmbedsOnlyTheRest()
    {
        var a = new FakeEmbedder("model-a", 4);
        var storeA = Store(a);
        await SeedAsync(storeA, a, 10);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var b = new FakeEmbedder("model-b", 4) { OnBatch = n => { if (n == 3) cts.Cancel(); } };
        var indexer = IndexerOver(storeA, a);
        await indexer.Awaiting(i => i.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 2 }, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var fresh = Store(a);
        (await fresh.GetRecordedIdentityAsync(Ct)).Should().Be(a.GetIdentity());
        (await fresh.SearchAsync(a.Embed("chunk 5 about printers and toner"), topK: 1, cancellationToken: Ct)).Single().Id.Should().Be("c05");

        b.OnBatch = null;
        var result = await indexer.SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 2 }, Ct);
        result.Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);
        result.Embedded.Should().Be(6, "the two batches written before the cancellation are not embedded again");
        result.Skipped.Should().Be(4);
    }

    [Fact]
    public async Task ChunksWrittenAndRewrittenDuringTheSwitch_EndUpInTheNewSpace()
    {
        var a = new FakeEmbedder("model-a", 4);
        var storeA = Store(a);
        await SeedAsync(storeA, a, 6);
        var writer = Store(a);
        var b = new FakeEmbedder("model-b", 4)
        {
            OnBatchAsync = async n =>
            {
                if (n != 2)
                    return;
                // Batch 1 is already in the new space (in storage-key order); rewrite every chunk so some of those are rewritten.
                for (var i = 0; i < 6; i++)
                    await writer.StoreAsync(Chunk(a, $"c{i:00}", $"rewritten text {i} about laser printers"), Ct);
                await writer.StoreAsync(Chunk(a, "late", "a chunk written during the switch about staplers"), Ct);
            },
        };

        (await IndexerOver(storeA, a).SwitchEmbeddingAsync(b, new EmbeddingSwitchOptions { BatchSize = 2 }, Ct))
            .Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);

        var storeB = Store(b);
        (await storeB.GetAsync("late", Ct))!.Embedding.Should().Equal(b.Embed("a chunk written during the switch about staplers"));
        for (var i = 0; i < 6; i++)
        {
            var rewritten = await storeB.GetAsync($"c{i:00}", Ct);
            rewritten!.Content.Should().Be($"rewritten text {i} about laser printers");
            rewritten.Embedding.Should().Equal(b.Embed(rewritten.Content), "a rewrite is embedded again, not left with the old text's vector");
        }
        (await storeB.CountAsync(Ct)).Should().Be(7);
    }

    [Fact]
    public async Task AStoreBoundToA_IsRefusedOnItsNextSearchAndWrite_AfterTheSwitch()
    {
        var a = new FakeEmbedder("model-a", 4);
        var storeA = Store(a);
        await SeedAsync(storeA, a, 3);
        var stale = Store(a);
        (await stale.SearchAsync(a.Embed("chunk 1 about printers and toner"), topK: 1, cancellationToken: Ct)).Should().NotBeEmpty();

        (await IndexerOver(storeA, a).SwitchEmbeddingAsync(new FakeEmbedder("model-b", 4), cancellationToken: Ct))
            .Outcome.Should().Be(EmbeddingSwitchOutcome.Switched);

        await stale.Awaiting(s => s.SearchAsync(a.Embed("chunk 1 about printers and toner"), topK: 1, cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>();
        await stale.Awaiting(s => s.StoreAsync(Chunk(a, "new", "more text"), Ct)).Should().ThrowAsync<EmbeddingModelMismatchException>();
        await storeA.Awaiting(s => s.SearchAsync(a.Embed("chunk 1 about printers and toner"), topK: 1, cancellationToken: Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>("the store the switch ran through is still bound to model A");
    }

    [Fact]
    public async Task AWriteThatReadThePointerBeforeASwitch_IsNotLostInTheOldSpace()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var c = new FakeEmbedder("model-c", 4);
        var switcher = Store(a);
        await SeedAsync(switcher, a, 2);
        var stale = Store(a);
        (await stale.SearchAsync(a.Embed("chunk 0 about printers and toner"), topK: 1, cancellationToken: Ct)).Should().NotBeEmpty();

        // The switch completes after the writer has read the pointer and before it takes the write lock.
        var flipped = false;
        stale.BeforeWriteLock = async ct =>
        {
            if (flipped)
                return;
            flipped = true;
            await switcher.StoreInSpaceAsync(b.GetIdentity(), [Chunk(b, "c00", "chunk 0 about printers and toner"), Chunk(b, "c01", "chunk 1 about printers and toner")], ct);
            (await switcher.TryActivateSpaceAsync(b.GetIdentity(), ct)).Should().BeTrue();
        };

        await stale.Awaiting(s => s.StoreAsync(Chunk(a, "c02", "a third chunk"), Ct)).Should().ThrowAsync<EmbeddingModelMismatchException>();
        (await Store(b).GetAsync("c02", Ct)).Should().BeNull();
        (await ScalarAsync<long>("SELECT COUNT(*) FROM vectors")).Should().Be(2, "the refused write did not land in the previous space either");

        // A delete in the same gap applies to the space that is active when it commits.
        var deleter = Store(b);
        var switchedToC = false;
        deleter.BeforeWriteLock = async ct =>
        {
            if (switchedToC)
                return;
            switchedToC = true;
            await switcher.StoreInSpaceAsync(c.GetIdentity(), [Chunk(c, "c00", "chunk 0 about printers and toner"), Chunk(c, "c01", "chunk 1 about printers and toner")], ct);
            (await switcher.TryActivateSpaceAsync(c.GetIdentity(), ct)).Should().BeTrue();
        };
        (await deleter.DeleteAsync("c00", Ct)).Should().BeTrue();
        (await Store(c).GetAsync("c00", Ct)).Should().BeNull("the delete reached the space that became active before it committed");
    }

    [Fact]
    public async Task ASwitchStartedWhileAWriteHoldsTheLock_WaitsForIt_AndSeesTheWrittenChunk()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var switcher = Store(a);
        await SeedAsync(switcher, a, 2);
        await switcher.StoreInSpaceAsync(b.GetIdentity(), [Chunk(b, "c00", "chunk 0 about printers and toner"), Chunk(b, "c01", "chunk 1 about printers and toner")], Ct);
        var writer = Store(a);

        // The flip starts after the writer has read the pointer inside its transaction and before it writes.
        Task<bool>? flip = null;
        writer.AfterWriteLock = async ct =>
        {
            if (flip is not null)
                return;
            flip = Task.Run(() => switcher.TryActivateSpaceAsync(b.GetIdentity(), ct), ct);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!flip.IsCompleted && !await AdvisoryLockWaitedOnAsync() && DateTime.UtcNow < deadline)
                await Task.Delay(50, ct);
        };

        await writer.StoreAsync(Chunk(a, "c02", "a chunk written while the switch waits"), Ct);
        (await flip!).Should().BeFalse("the flip ran its check after the write committed, and the new space lacks that chunk");
        (await Store(a).GetRecordedIdentityAsync(Ct)).Should().Be(a.GetIdentity());

        writer.AfterWriteLock = null;
        var result = await IndexerOver(switcher, a).SwitchEmbeddingAsync(b, cancellationToken: Ct);
        result.Embedded.Should().Be(1);
        (await Store(b).GetAsync("c02", Ct))!.Embedding.Should().Equal(b.Embed("a chunk written while the switch waits"));
    }

    private async Task<bool> AdvisoryLockWaitedOnAsync() =>
        await ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted)");

    [Fact]
    public async Task DroppingASpace_RefusesTheActiveOne_AndRemovesAnOldOne()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 8);
        var storeA = Store(a);
        await SeedAsync(storeA, a, 3);
        var indexer = IndexerOver(storeA, a);
        await indexer.SwitchEmbeddingAsync(b, cancellationToken: Ct);
        var spaceB = (await VectorTablesAsync()).Single(t => t != "vectors");

        await indexer.Awaiting(i => i.DropEmbeddingSpaceAsync(b.GetIdentity(), Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*active space*");
        (await ScalarAsync<long>($"SELECT COUNT(*) FROM \"{spaceB}\"")).Should().Be(3);

        (await indexer.DropEmbeddingSpaceAsync(a.GetIdentity(), Ct)).Should().BeTrue();
        (await ScalarAsync<long>("SELECT COUNT(*) FROM vectors")).Should().Be(0);
        (await indexer.DropEmbeddingSpaceAsync(a.GetIdentity(), Ct)).Should().BeFalse("it is gone");
        (await Store(b).CountAsync(Ct)).Should().Be(3, "the active space keeps answering");
    }

    /// <summary>A store of a role that may read and write the rows of the tables that exist, and nothing else.</summary>
    private async Task<PostgreSQLVectorStore> RowsOnlyStoreAsync(FakeEmbedder embedder)
    {
        await ExecuteAsync(_db,
            "DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rows_only') THEN CREATE ROLE rows_only LOGIN PASSWORD 'rows_only'; END IF; END $$; " +
            "CREATE TABLE IF NOT EXISTS fluxindex_vector_identity (store_key text PRIMARY KEY, identity_record text NOT NULL); " +
            "GRANT USAGE ON SCHEMA public TO rows_only; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO rows_only;");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore(
            new NpgsqlConnectionStringBuilder(_db) { Username = "rows_only", Password = "rows_only" }.ConnectionString, embedder.Dimension, autoMigrate: false);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        var store = (PostgreSQLVectorStore)provider.CreateScope().ServiceProvider.GetRequiredService<IVectorStore>();
        store.BindIdentity(embedder.GetIdentity());
        return store;
    }

    [Fact]
    public async Task ARoleThatMayOnlyWriteRows_ResetsToAnotherModel_InTheSameTable()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var storeA = await RowsOnlyStoreAsync(a);
        await SeedAsync(storeA, a, 3);

        // The switch is refused without leaving a record of a table nobody can create.
        await IndexerOver(storeA, a).Awaiting(i => i.SwitchEmbeddingAsync(b, cancellationToken: Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*ResetEmbeddingAsync*");
        (await ScalarAsync<long>("SELECT COUNT(*) FROM fluxindex_vector_identity")).Should().Be(1);

        // Started with the next model, as an application whose setting changed is.
        var storeB = await RowsOnlyStoreAsync(b);
        (await IndexerOver(storeB, b).ResetEmbeddingAsync(cancellationToken: Ct)).Should().Be(3);

        await SeedAsync(storeB, b, 2);
        (await storeB.CountAsync(Ct)).Should().Be(2);
        (await VectorTablesAsync()).Should().Equal("vectors");
        (await storeB.GetRecordedIdentityAsync(Ct)).Should().Be(b.GetIdentity());
        await storeA.Awaiting(s => s.StoreAsync(Chunk(a, "late", "text of the previous model"), Ct))
            .Should().ThrowAsync<EmbeddingModelMismatchException>("the new record was written with the reset, not by the first writer afterwards");
    }

    [Fact]
    public async Task AResetToAnotherDimension_ChangesNothing()
    {
        var a = new FakeEmbedder("model-a", 4);
        var store = await RowsOnlyStoreAsync(a);
        await SeedAsync(store, a, 2);

        await IndexerOver(store, a).Awaiting(i => i.ResetEmbeddingAsync(new FakeEmbedder("model-b", 8), Ct))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*vector(4)*8 dimensions*nothing was reset*");

        (await store.CountAsync(Ct)).Should().Be(2);
        (await store.GetRecordedIdentityAsync(Ct)).Should().Be(a.GetIdentity());
    }

    [Fact]
    public async Task ARoleThatMayOnlyWriteRows_ClearsTheStore_AndMayThenUseAnotherModel()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var storeA = await RowsOnlyStoreAsync(a);
        await SeedAsync(storeA, a, 3);

        await storeA.ClearAsync(Ct);

        (await storeA.CountAsync(Ct)).Should().Be(0);
        await SeedAsync(await RowsOnlyStoreAsync(b), b, 1);
    }

    [Fact]
    public async Task AResetWaitsForAWriteInProgress_AndRemovesItsChunk()
    {
        var a = new FakeEmbedder("model-a", 4);
        var b = new FakeEmbedder("model-b", 4);
        var admin = Store(a);
        await SeedAsync(admin, a, 2);
        // An unfinished switch to the same model must not leave two spaces of it.
        await admin.StoreInSpaceAsync(b.GetIdentity(), [Chunk(b, "c00", "half built")], Ct);
        var writer = Store(a);
        Task<int>? reset = null;
        writer.AfterWriteLock = async ct =>
        {
            if (reset is not null)
                return;
            reset = Task.Run(() => admin.ResetActiveSpaceAsync(b.GetIdentity(), ct), ct);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!reset.IsCompleted && !await AdvisoryLockWaitedOnAsync() && DateTime.UtcNow < deadline)
                await Task.Delay(50, ct);
        };

        await writer.StoreAsync(Chunk(a, "late", "written while the reset waits"), Ct);

        (await reset!).Should().Be(3, "the reset saw the write that was in progress");
        (await Store(b).CountAsync(Ct)).Should().Be(0);
        (await ScalarAsync<long>("SELECT COUNT(*) FROM fluxindex_vector_identity")).Should().Be(1);
    }

    private async Task<List<string>> VectorTablesAsync()
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND (tablename = 'vectors' OR tablename LIKE 'vectors\\_%')", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct))
            names.Add(reader.GetString(0));
        return names;
    }

    private async Task<List<string>> IndexesAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' AND tablename = @t", connection);
        command.Parameters.AddWithValue("t", table);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var definitions = new List<string>();
        while (await reader.ReadAsync(Ct))
            definitions.Add(reader.GetString(0));
        return definitions;
    }

    private async Task<string> ColumnTypeAsync(string table) => await ScalarAsync<string>(
        $"SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = to_regclass('\"{table}\"') AND attname = 'Embedding'");

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>
    /// Deterministic vectors from SHA-256 of model and text (never <c>string.GetHashCode</c>, which differs per process).
    /// </summary>
    private sealed class FakeEmbedder(string model, int dimension) : IEmbeddingService
    {
        public Action<int>? OnBatch { get; set; }
        public Func<int, Task>? OnBatchAsync { get; init; }
        public int Dimension => dimension;
        private int _batches;

        public float[] Embed(string text)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(model + "\n" + text));
            var vector = new float[dimension];
            for (var i = 0; i < vector.Length; i++)
                vector[i] = (bytes[i % bytes.Length] - 127.5f) / 127.5f;
            return vector;
        }

        public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Embed(text));
        }

        public async Task<IEnumerable<float[]>> GenerateEmbeddingsBatchAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
        {
            var n = Interlocked.Increment(ref _batches);
            OnBatch?.Invoke(n);
            if (OnBatchAsync is not null)
                await OnBatchAsync(n);
            cancellationToken.ThrowIfCancellationRequested();
            return texts.Select(Embed).ToList();
        }

        public int GetEmbeddingDimension() => dimension;
        public string GetModelName() => model;
        public EmbeddingIdentity GetIdentity() => new() { Provider = "test", Model = model, Dimension = dimension };
    }
}
