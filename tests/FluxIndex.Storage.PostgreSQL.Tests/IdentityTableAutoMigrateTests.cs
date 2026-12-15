using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// The table that records which model wrote a store's vectors (<c>fluxindex_vector_identity</c>) was created on first use
/// even with <c>AutoMigrate</c> off, so a schema kept by an external tool, and an application role that may not create
/// tables, got a failure (or a table nobody planned) from the first write. With <c>AutoMigrate</c> off nothing is created: the
/// store works, and the identity is not recorded until the table is provisioned with the rest of the schema.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class IdentityTableAutoMigrateTests : IAsyncLifetime
{
    private const int Dimensions = 4;
    private const string IdentityTable = "public.fluxindex_vector_identity";
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Fact]
    public async Task With_AutoMigrate_off_a_write_creates_no_identity_table_and_the_chunk_is_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await ProvisionedDatabaseAsync("off", ct);

        await using var provider = Provider(connectionString, autoMigrate: false);
        var store = BoundStore(provider);
        var id = await store.StoreAsync(Chunk("doc-1", "chunk-1"), ct);

        (await store.GetAsync(id, ct)).Should().NotBeNull("the write itself does not depend on the identity record");
        (await RegClassAsync(connectionString, IdentityTable, ct)).Should().BeNull("AutoMigrate is off: nothing may be created");
    }

    [Fact]
    public async Task With_AutoMigrate_on_the_first_write_creates_the_identity_table()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await ProvisionedDatabaseAsync("on", ct);

        await using var provider = Provider(connectionString, autoMigrate: true);
        await BoundStore(provider).StoreAsync(Chunk("doc-1", "chunk-1"), ct);

        (await RegClassAsync(connectionString, IdentityTable, ct)).Should().Be("fluxindex_vector_identity");
    }

    [Fact]
    public async Task With_AutoMigrate_off_a_table_the_schema_owner_provisioned_is_used()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await ProvisionedDatabaseAsync("owned", ct);
        await ExecuteAsync(connectionString, "CREATE TABLE fluxindex_vector_identity (store_key text PRIMARY KEY, identity_record text NOT NULL)", ct);

        await using var provider = Provider(connectionString, autoMigrate: false);
        var store = BoundStore(provider);
        await store.StoreAsync(Chunk("doc-1", "chunk-1"), ct);

        (await store.GetAsync(Chunk("doc-1", "chunk-1").Id, ct)).Should().NotBeNull();
    }

    /// <summary>The store with an embedding identity bound, which is what makes it read and write the identity record.</summary>
    private static IVectorStore BoundStore(IServiceProvider provider)
    {
        var store = provider.GetRequiredService<IVectorStore>();
        store.BindIdentity(new EmbeddingIdentity { Provider = "test", Model = "identity-table", Dimension = Dimensions });
        return store;
    }

    private static DocumentChunk Chunk(string documentId, string id) => new()
    {
        Id = id,
        DocumentId = documentId,
        Content = "content",
        ChunkIndex = 0,
        TotalChunks = 1,
        Embedding = [0.1f, 0.2f, 0.3f, 0.4f],
    };

    private static ServiceProvider Provider(string connectionString, bool autoMigrate)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSQLVectorStore(connectionString, Dimensions, autoMigrate);
        return services.BuildServiceProvider();
    }

    /// <summary>A database whose vector schema exists (provisioned the way the schema's owner would) but not the identity table.</summary>
    private async Task<string> ProvisionedDatabaseAsync(string name, CancellationToken ct)
    {
        await ExecuteAsync(_container.GetConnectionString(), $"CREATE DATABASE db_{name}", ct);
        var connectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = $"db_{name}" }.ConnectionString;
        await using var provisioner = Provider(connectionString, autoMigrate: true);
        new PostgreSQLStorageInitializer().InitializeSync(provisioner);
        (await RegClassAsync(connectionString, IdentityTable, ct)).Should().NotBeNull("the table is provisioned with the rest of the schema");
        // As a schema provisioned by an earlier release, or by an external tool that does not know the table.
        await ExecuteAsync(connectionString, "DROP TABLE fluxindex_vector_identity", ct);
        return connectionString;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string?> RegClassAsync(string connectionString, string relation, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("SELECT to_regclass(@rel)::text", connection);
        command.Parameters.AddWithValue("rel", relation);
        var result = await command.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : (string?)result;
    }
}
