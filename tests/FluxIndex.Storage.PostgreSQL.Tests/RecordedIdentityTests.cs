using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using FluxIndex.SDK;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// The PostgreSQL vector store is registered per request scope, so only a record in the database can refuse another
/// model: a fresh scope bound to another model than the one the table's vectors were written with is refused.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class RecordedIdentityTests : IAsyncLifetime
{
    private const int Dimension = 1536;
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();
    private ServiceProvider _provider = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _provider = Provider(_container.GetConnectionString());
        foreach (var initializer in _provider.GetServices<IStorageInitializer>())
            initializer.InitializeSync(_provider);
    }

    private static ServiceProvider Provider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore(connectionString);
        return services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _container.DisposeAsync();
    }

    /// <summary>A store from a new request scope — what each request of a server gets.</summary>
    private IVectorStore Scope(string model)
    {
        var store = _provider.CreateScope().ServiceProvider.GetRequiredService<IVectorStore>();
        store.BindIdentity(new EmbeddingIdentity { Provider = "test", Model = model, Dimension = Dimension });
        return store;
    }

    private static DocumentChunk Chunk()
    {
        var chunk = new DocumentChunk
        {
            Id = Guid.NewGuid().ToString(), DocumentId = "doc", Content = "text", ChunkIndex = 0, TotalChunks = 1, TokenCount = 1,
            CreatedAt = DateTime.UtcNow,
        };
        var vector = new float[Dimension];
        vector[0] = 1f;
        chunk.SetEmbedding(vector);
        return chunk;
    }

    [Fact]
    public async Task AScopeBoundToAnotherModel_IsRefused_AndTheSameModelWorks_AndClearingForgetsTheRecord()
    {
        var ct = TestContext.Current.CancellationToken;
        await Scope("model-a").StoreAsync(Chunk(), ct);

        (await Scope("model-b").Awaiting(s => s.StoreAsync(Chunk(), ct)).Should().ThrowAsync<EmbeddingModelMismatchException>())
            .Which.StoredIdentity.Model.Should().Be("model-a");

        var same = Scope("model-a");
        await same.StoreAsync(Chunk(), ct);
        (await same.CountAsync(ct)).Should().Be(2);

        await same.ClearAsync(ct);
        var next = Scope("model-b");
        await next.StoreAsync(Chunk(), ct);
        (await next.CountAsync(ct)).Should().Be(1);
    }

    /// <summary>
    /// The identity table is created on first use. On a fresh database many first writes arrive together, and PostgreSQL does not
    /// make concurrent "CREATE TABLE IF NOT EXISTS" of one name safe: a loser can fail with a unique violation on the catalogue
    /// (23505) instead of the "already exists" no-op. Every one of them must succeed, also when there are more callers than
    /// pooled connections: creating the table takes one connection per caller, so a full pool only makes them wait.
    /// </summary>
    [Theory]
    [InlineData(64)]
    [InlineData(4)]
    [InlineData(1)]
    public async Task ManyFirstWritesOnAFreshDatabase_AllSucceed_AndRecordOneIdentity(int maxPoolSize)
    {
        var ct = TestContext.Current.CancellationToken;
        const int Callers = 16;

        // Provisioning creates the table; the first write creates it where a database was provisioned before it existed.
        await using (var connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync(ct);
            await using var drop = new NpgsqlCommand("DROP TABLE fluxindex_vector_identity", connection);
            await drop.ExecuteNonQueryAsync(ct);
        }

        await _provider.DisposeAsync();
        _provider = Provider(new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { MaxPoolSize = maxPoolSize }.ConnectionString);
        using var start = new ManualResetEventSlim(false);

        var writes = Enumerable.Range(0, Callers).Select(_ => Task.Run(async () =>
        {
            var store = Scope("model-a");
            start.Wait(ct);
            await store.StoreAsync(Chunk(), ct);
        }, ct)).ToList();

        // Let every caller reach the gate, then release them together.
        await Task.Delay(500, ct);
        start.Set();

        await Task.WhenAll(writes);
        (await Scope("model-a").CountAsync(ct)).Should().Be(Callers);
        (await Scope("model-b").Awaiting(s => s.StoreAsync(Chunk(), ct)).Should().ThrowAsync<EmbeddingModelMismatchException>())
            .Which.StoredIdentity.Model.Should().Be("model-a");
    }
}
