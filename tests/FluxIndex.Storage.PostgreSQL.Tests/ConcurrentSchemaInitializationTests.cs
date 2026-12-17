using AwesomeAssertions;
using FluxIndex.Storage.PostgreSQL.KeywordSearch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests;

/// <summary>
/// Several processes or workers that start against the same database at the same moment all create the schema at
/// once. Every statement is "if not exists", but concurrent DDL on the same catalogue still deadlocks (40P01) or
/// collides on a relation another session created a moment earlier (42P07, 23505 on pg_type) — and schema creation
/// was not retried, so one of the starters failed to start. Each fact starts on a database nobody has initialized.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class ConcurrentSchemaInitializationTests : IAsyncLifetime
{
    private const int Starters = 4;
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();

    public ValueTask InitializeAsync() => new(_container.StartAsync());

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Fact]
    public async Task Keyword_indexes_initialized_at_the_same_time_on_a_fresh_database_all_start()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var round = 0; round < 10; round++)
        {
            var connectionString = await FreshDatabaseAsync($"kw_{round}", ct);
            var services = Enumerable.Range(0, Starters)
                .Select(_ => new PostgresKeywordSearchService(connectionString, NullLogger<PostgresKeywordSearchService>.Instance))
                .ToList();
            try
            {
                using var start = new SemaphoreSlim(0, Starters);
                var starts = services.Select(s => Task.Run(async () =>
                {
                    await start.WaitAsync(ct);
                    await s.EnsureSchemaAsync(ct);
                }, ct)).ToList();
                start.Release(Starters);

                var act = () => Task.WhenAll(starts);
                await act.Should().NotThrowAsync($"round {round}");
            }
            finally
            {
                services.ForEach(s => s.Dispose());
            }
        }
    }

    [Fact]
    public async Task Vector_stores_initialized_at_the_same_time_on_a_database_that_does_not_exist_yet_all_start()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var round = 0; round < 5; round++)
        {
            // The database itself is absent: every starter tries to create it, then the extension, then the tables.
            var connectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
            {
                Database = $"vs_{round}",
            }.ConnectionString;
            var providers = Enumerable.Range(0, Starters).Select(_ =>
            {
                var services = new ServiceCollection();
                services.AddPostgreSQLVectorStore(connectionString);
                return services.BuildServiceProvider();
            }).ToList();
            try
            {
                using var start = new SemaphoreSlim(0, Starters);
                var starts = providers.Select(p => Task.Run(async () =>
                {
                    await start.WaitAsync(ct);
                    new PostgreSQLStorageInitializer().InitializeSync(p);
                }, ct)).ToList();
                start.Release(Starters);

                var act = () => Task.WhenAll(starts);
                await act.Should().NotThrowAsync($"round {round}");
                (await RegClassAsync(connectionString, "public.vectors", ct)).Should().NotBeNull();
            }
            finally
            {
                foreach (var provider in providers)
                {
                    await provider.DisposeAsync();
                }
            }
        }
    }

    /// <summary>
    /// Creating the schema takes one connection per starter. With a second one for the lock, starters waiting their turn
    /// filled the pool and the one holding the lock could not open the connection its statements needed.
    /// </summary>
    [Fact]
    public async Task Keyword_indexes_sharing_a_pool_of_one_connection_all_start()
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = OneConnection(await FreshDatabaseAsync("kw_small", ct));
        var services = Enumerable.Range(0, Starters)
            .Select(_ => new PostgresKeywordSearchService(connectionString, NullLogger<PostgresKeywordSearchService>.Instance))
            .ToList();
        try
        {
            await Task.WhenAll(services.Select(s => Task.Run(() => s.EnsureSchemaAsync(ct), ct)));
            (await RegClassAsync(connectionString, "public.bm25_terms", ct)).Should().NotBeNull();
        }
        finally
        {
            services.ForEach(s => s.Dispose());
        }
    }

    [Fact]
    public async Task A_vector_store_whose_pool_has_one_connection_starts_on_a_database_that_does_not_exist_yet()
    {
        var connectionString = OneConnection(new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = "vs_small" }.ConnectionString);
        var services = new ServiceCollection();
        services.AddPostgreSQLVectorStore(connectionString);
        await using var provider = services.BuildServiceProvider();

        new PostgreSQLStorageInitializer().InitializeSync(provider);

        (await RegClassAsync(connectionString, "public.fluxindex_vector_identity", TestContext.Current.CancellationToken)).Should().NotBeNull();
    }

    /// <summary>A statement that fails must not leave the lock behind on a pooled connection: the next starter would wait for good.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_schema_statement_releases_the_lock(bool fromDataSource)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var source = NpgsqlDataSource.Create(_container.GetConnectionString());
        await using var first = fromDataSource ? source.CreateConnection() : new NpgsqlConnection(_container.GetConnectionString());
        await first.OpenAsync(ct);

        // Inside a transaction the failure also refuses the unlock until the transaction is rolled back.
        await using (var transaction = await first.BeginTransactionAsync(ct))
        {
            var fail = () => PostgresSchemaLock.RunAsync(first, async () =>
            {
                await using var command = new NpgsqlCommand("SELECT * FROM no_such_relation", first, transaction);
                await command.ExecuteNonQueryAsync(ct);
            }, ct);
            (await fail.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UndefinedTable);
        }

        await first.CloseAsync();

        await using var second = new NpgsqlConnection(_container.GetConnectionString());
        await second.OpenAsync(ct);
        await using var tryLock = new NpgsqlCommand($"SELECT pg_try_advisory_lock({PostgresSchemaLock.Key})", second);
        var taken = false;
        for (var attempt = 0; attempt < 20 && !taken; attempt++)
        {
            // The server ends a closed session on its own time.
            taken = (bool)(await tryLock.ExecuteScalarAsync(ct))!;
            if (!taken)
                await Task.Delay(100, ct);
        }

        taken.Should().BeTrue();
    }

    private static string OneConnection(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = 1, Timeout = 5 }.ConnectionString;

    private async Task<string> FreshDatabaseAsync(string name, CancellationToken ct)
    {
        await using (var connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync(ct);
            await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
            await command.ExecuteNonQueryAsync(ct);
        }

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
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
