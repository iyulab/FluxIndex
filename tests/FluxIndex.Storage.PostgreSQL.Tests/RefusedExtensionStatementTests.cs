using AwesomeAssertions;
using FluxIndex.SDK;
using FluxIndex.Storage.PostgreSQL.Cache;
using FluxIndex.Storage.PostgreSQL.EntityGraph;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// Azure Database for PostgreSQL refuses <c>CREATE EXTENSION IF NOT EXISTS vector</c> from a role outside its administrators
/// before it looks whether the extension is installed, so the statement must not be sent when there is nothing to create.
/// An event trigger that rejects the statement stands in for that server: it too fires before the existence check.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class RefusedExtensionStatementTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    public static TheoryData<string, string> Components => new()
    {
        { "vector store", "vectors" },
        { "quantized store", "quantized_vectors" },
        { "entity graph", "entities" },
        { "semantic cache", "semantic_cache" },
        { "logged semantic cache", "semantic_cache" },
    };

    [Theory]
    [MemberData(nameof(Components))]
    public async Task An_installed_extension_is_not_created_again(string component, string table)
    {
        await ExecuteAsync("CREATE EXTENSION vector");
        await RefuseCreateExtensionAsync();

        await ProvisionAsync(component);

        (await ScalarAsync($"SELECT count(*) FROM pg_tables WHERE tablename LIKE '%{table}'")).Should().Be(1L);
        (await ScalarAsync("SELECT count(*) FROM pg_indexes WHERE indexdef LIKE '%USING hnsw%'")).Should().NotBe(0L, "the vector indexes are built");
    }

    [Fact]
    public async Task A_missing_extension_still_reports_the_refusal()
    {
        await RefuseCreateExtensionAsync();

        var act = () => ProvisionAsync("vector store");

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    private async Task ProvisionAsync(string component)
    {
        var connectionString = _container.GetConnectionString();
        var services = new ServiceCollection();
        services.AddLogging();
        switch (component)
        {
            case "vector store":
                services.AddPostgreSQLVectorStore(o => o.ConnectionString = connectionString);
                break;
            case "quantized store":
                services.AddPostgreSQLQuantizedVectorStore(connectionString);
                break;
            case "entity graph":
                services.AddPostgresEntityGraph(connectionString, o => o.EmbeddingDimension = 4);
                break;
            default:
                services.AddPostgreSQLSemanticCache(o =>
                {
                    o.ConnectionString = connectionString;
                    o.UseUnloggedTable = component == "semantic cache";
                });
                break;
        }

        await using var provider = services.BuildServiceProvider();
        foreach (var initializer in provider.GetServices<IStorageInitializer>())
            initializer.InitializeSync(provider);
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(Ct);
    }

    private Task RefuseCreateExtensionAsync() => ExecuteAsync(
        """
        CREATE FUNCTION refuse_extension() RETURNS event_trigger LANGUAGE plpgsql AS
        $$ BEGIN RAISE EXCEPTION 'only administrators may use CREATE EXTENSION' USING ERRCODE = '42501'; END $$;
        CREATE EVENT TRIGGER refuse_extension ON ddl_command_start WHEN TAG IN ('CREATE EXTENSION') EXECUTE FUNCTION refuse_extension();
        """);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
