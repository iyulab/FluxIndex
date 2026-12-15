using System;
using System.Linq;
using FluxIndex.SDK;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// PostgreSQL vector store initializer. Creates the pgvector extension and the vector store schema on
/// Build(), symmetric with the SQLite initializer. Registered by
/// <see cref="FluxIndexContextBuilderExtensions.AddPostgreSQLStorage"/> and by direct registration;
/// does nothing when <see cref="PostgreSQLOptions.AutoMigrate"/> is false (the builder maps
/// <see cref="FluxIndex.SDK.Configuration.VectorStoreOptions.EnableAutoMigration"/> onto it).
/// </summary>
/// <remarks>
/// Provisioning goes through <see cref="RelationalSchemaProvisioner"/>, which creates only the
/// relations this store owns — see that type for why <c>EnsureCreated()</c> cannot be used.
/// </remarks>
internal sealed class PostgreSQLStorageInitializer : IStorageInitializer
{
    public void InitializeSync(IServiceProvider serviceProvider)
    {
        using var scope = serviceProvider.CreateScope();
        var postgresOptions = scope.ServiceProvider.GetRequiredService<IOptions<PostgreSQLOptions>>().Value;
        if (!postgresOptions.AutoMigrate)
        {
            // Schema managed externally: touch nothing — not even a connection.
            return;
        }

        var context = scope.ServiceProvider.GetRequiredService<FluxIndexDbContext>();

        // The pgvector extension must exist before the vector-typed column and HNSW index are built,
        // and installing it requires the database to exist first.
        RelationalSchemaProvisioner.EnsureDatabase(context);

        // CREATE EXTENSION IF NOT EXISTS is a privilege-free no-op when the extension is already
        // installed (the managed-PostgreSQL case); it only needs CREATE privilege when the extension
        // is absent — the one scenario where a caller should opt out via EnableAutoMigration. The helper
        // also reloads the data source's type catalogue, which EnsureDatabase above cached before the
        // type existed.
        RelationalSchemaProvisioner.EnsureVectorExtension(context);

        RelationalSchemaProvisioner.ProvisionTables(context);

        // Part of the schema like the rest: the role that provisions it is not always the one that writes, and the writing
        // role may not be allowed to create the table when its first write needs it.
        EnsureIdentityTable(context);
        EnsureVectorSizeMatches(
            scope.ServiceProvider.GetRequiredService<PostgresDataSources>().Get(postgresOptions.ConnectionString),
            postgresOptions.EmbeddingDimensions);
        TotalChunksBackfill.Run(context, "vectors");
    }

    /// <summary>
    /// Table provisioning never alters an existing table, so a store configured for another embedding size (a model
    /// change, a different <c>EmbeddingDimensions</c>) started cleanly and then failed every write and every vector
    /// search with <c>22000: expected N dimensions, not M</c>. The mismatch is a startup error instead, naming both sizes.
    /// The table measured is the active embedding space's: <c>vectors</c>, or the table a model switch made active.
    /// </summary>
    internal static void EnsureVectorSizeMatches(NpgsqlDataSource dataSource, int configuredDimensions)
    {
        using var connection = dataSource.OpenConnection();
        var table = ActiveVectorTable(connection);
        using var command = new NpgsqlCommand(
            "SELECT atttypmod FROM pg_attribute WHERE attrelid = to_regclass(@table) AND attname = 'Embedding' AND NOT attisdropped",
            connection);
        command.Parameters.AddWithValue("table", "\"" + table + "\"");
        if (command.ExecuteScalar() is not int stored || stored <= 0)
            return; // no table yet, or an unsized vector column: nothing to compare

        if (stored != configuredDimensions)
            throw new InvalidOperationException(
                $"The PostgreSQL vector store holds {stored}-dimension embeddings ({table}.\"Embedding\" is vector({stored})), " +
                $"but EmbeddingDimensions is {configuredDimensions}. Configure {stored} to keep this index; to move it to the new " +
                "embedding model, start with the model it was built with and call Indexer.SwitchEmbeddingAsync with the new " +
                "model's embedding service. The existing vectors cannot be compared with the new ones.");
    }

    private static void EnsureIdentityTable(FluxIndexDbContext context)
    {
        if (context.Database.SqlQuery<bool>($"SELECT to_regclass('fluxindex_vector_identity') IS NOT NULL AS \"Value\"").Single())
            return;

        PostgresSchemaLock.Run(
            context.Database.GetDbConnection(),
            () => context.Database.ExecuteSqlRaw(PostgreSQLVectorStore.CreateIdentityTableSql));
    }

    /// <summary>The active embedding space's table: the switch pointer in the identity table, else <c>vectors</c>.</summary>
    private static string ActiveVectorTable(NpgsqlConnection connection)
    {
        const string fallback = FluxIndexDbContext.DefaultVectorTable;
        using (var exists = new NpgsqlCommand("SELECT to_regclass('fluxindex_vector_identity') IS NOT NULL", connection))
        {
            if (exists.ExecuteScalar() is not true)
                return fallback;
        }

        using var pointer = new NpgsqlCommand(
            "SELECT identity_record FROM fluxindex_vector_identity WHERE store_key = @key", connection);
        pointer.Parameters.AddWithValue("key", fallback + ":active");
        return pointer.ExecuteScalar() is string table && table.StartsWith(fallback + "_", StringComparison.Ordinal) ? table : fallback;
    }
}
