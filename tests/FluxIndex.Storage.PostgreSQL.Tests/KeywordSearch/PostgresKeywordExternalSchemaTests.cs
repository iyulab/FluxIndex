using AwesomeAssertions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.SDK;
using FluxIndex.Storage.PostgreSQL.KeywordSearch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace FluxIndex.Storage.PostgreSQL.Tests.KeywordSearch;

/// <summary>
/// A keyword index whose schema is owned by another role. The service ran its whole schema script on first use whatever
/// <c>AutoMigrate</c> said, and PostgreSQL checks the CREATE privilege before "if not exists" looks for the relation - so a
/// role that may only read and write rows could not search a finished schema (<c>42501</c>), while indexing logged the same
/// failure and returned as if the keyword leg had been written.
/// </summary>
[Collection("PostgreSQL")]
[Trait("Category", "Integration")]
public sealed class PostgresKeywordExternalSchemaTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = PostgreSqlTestContainer.Create();
    private string _owner = string.Empty;
    private string _app = string.Empty;
    private string _reader = string.Empty;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        _owner = _container.GetConnectionString();
        _app = await RoleAsync("app_role", "SELECT, INSERT, UPDATE, DELETE");
        _reader = await RoleAsync("reader_role", "SELECT");
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Fact]
    public async Task A_role_with_row_privileges_only_indexes_searches_and_deletes_on_a_schema_the_owner_built()
    {
        using (Build(_owner, autoMigrate: true)) { }
        using var context = Build(_app, autoMigrate: false);
        var keyword = context.ServiceProvider.GetRequiredService<IKeywordSearchService>();

        await context.Indexer.IndexDocumentAsync("the transaction boundary of a ledger", "doc-1", cancellationToken: Ct);
        (await keyword.SearchAsync("transaction", cancellationToken: Ct)).Should().ContainSingle(r => r.Chunk.DocumentId == "doc-1");

        await context.Indexer.DeleteByDocumentIdAsync("doc-1", Ct);
        (await keyword.SearchAsync("transaction", cancellationToken: Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_owners_build_creates_the_identity_table_the_writing_role_records_its_model_in()
    {
        using (Build(_owner, autoMigrate: true)) { }
        using var context = Build(_app, autoMigrate: false);
        await context.Indexer.IndexDocumentAsync("a document", "doc-1", cancellationToken: Ct);

        using var scope = context.ServiceProvider.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IVectorStore>().GetRecordedIdentityAsync(Ct)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_complete_schema_needs_no_ddl_even_while_AutoMigrate_is_on()
    {
        using (var owner = Keyword(_owner)) await owner.EnsureSchemaAsync(Ct);

        using var app = Keyword(_app);
        await app.IndexChunksAsync([DocumentChunk.Create("doc", "a searchable word", 0, 1)], Ct);

        (await app.SearchAsync("searchable", cancellationToken: Ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_role_that_may_only_read_searches_an_index_someone_else_wrote()
    {
        using (var owner = Keyword(_owner))
            await owner.IndexChunksAsync([DocumentChunk.Create("doc", "a searchable word", 0, 1)], Ct);

        using var reader = Keyword(_reader, autoMigrate: false);

        (await reader.SearchAsync("searchable", cancellationToken: Ct)).Should().ContainSingle();
    }

    [Fact]
    public async Task With_AutoMigrate_off_a_missing_schema_is_named_by_search_and_by_indexing_and_nothing_is_created()
    {
        using (Build(_owner, autoMigrate: true)) { }
        await ExecuteAsync("DROP TABLE bm25_chunks; ALTER TABLE bm25_postings DROP COLUMN document_length");
        // The owner, so that only the switch keeps it from creating the table.
        using var context = Build(_owner, autoMigrate: false);
        var keyword = context.ServiceProvider.GetRequiredService<IKeywordSearchService>();

        var search = () => keyword.SearchAsync("transaction", cancellationToken: Ct);
        var index = () => context.Indexer.IndexDocumentAsync("a transaction", "doc-1", cancellationToken: Ct);

        (await search.Should().ThrowAsync<KeywordIndexUnavailableException>()).Which.Message.Should()
            .Contain("Missing: bm25_postings.document_length, bm25_chunks.");
        await index.Should().ThrowAsync<KeywordIndexUnavailableException>();
        (await ScalarAsync("SELECT to_regclass('bm25_chunks') IS NULL")).Should().Be(true);

        // Its owner adds what was missing: the same instance picks it up.
        using (var owner = Keyword(_owner)) await owner.EnsureSchemaAsync(Ct);
        await ExecuteAsync("ALTER TABLE bm25_postings ADD COLUMN document_length integer NOT NULL");
        (await keyword.SearchAsync("transaction", cancellationToken: Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task With_keyword_indexing_off_a_missing_keyword_schema_stops_neither_indexing_nor_deletion()
    {
        using (Build(_owner, autoMigrate: true)) { }
        await ExecuteAsync("DROP TABLE bm25_chunks");
        using var context = Build(_app, autoMigrate: false, indexKeyword: false);

        await context.Indexer.IndexDocumentAsync("a transaction", "doc-1", cancellationToken: Ct);
        await context.Indexer.DeleteChunkAsync("no-such-chunk", Ct);
        await context.Indexer.DeleteByDocumentIdAsync("doc-1", Ct);
    }

    [Fact]
    public async Task A_write_the_role_may_not_make_is_reported_by_indexing()
    {
        using (Build(_owner, autoMigrate: true)) { }
        await ExecuteAsync("REVOKE INSERT ON bm25_chunks FROM app_role");
        using var context = Build(_app, autoMigrate: false);

        var index = () => context.Indexer.IndexDocumentAsync("a transaction", "doc-1", cancellationToken: Ct);

        (await index.Should().ThrowAsync<KeywordIndexUnavailableException>())
            .Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("42501");
    }

    [Fact]
    public async Task With_AutoMigrate_off_a_missing_index_is_a_warning_and_the_owner_repairs_it()
    {
        using (var owner = Keyword(_owner)) await owner.EnsureSchemaAsync(Ct);
        await ExecuteAsync("DROP INDEX idx_bm25_chunks_document; ALTER TABLE bm25_terms ALTER COLUMN term TYPE text COLLATE \"default\"");
        var logger = new LevelLogger(LogLevel.Warning);

        using (var app = Keyword(_app, autoMigrate: false, logger))
            await app.IndexChunksAsync([DocumentChunk.Create("doc", "a searchable word", 0, 1)], Ct);

        logger.Messages.Should().ContainSingle().Which.Should().Contain("idx_bm25_chunks_document").And.Contain("COLLATE \"C\"");

        using (var owner = Keyword(_owner)) await owner.EnsureSchemaAsync(Ct);
        (await ScalarAsync("SELECT to_regclass('idx_bm25_chunks_document') IS NOT NULL")).Should().Be(true);
    }

    /// <summary>
    /// The ranking reads postings from the primary key alone. A key without the columns it reads is used as it is and named in
    /// the log, and the statements in the guide rebuild it.
    /// </summary>
    [Fact]
    public async Task A_posting_key_of_an_earlier_release_works_is_named_once_and_the_guides_statements_rebuild_it()
    {
        using (var owner = Keyword(_owner))
            await owner.IndexChunksAsync([DocumentChunk.Create("doc", "a searchable word", 0, 1)], Ct);
        (await CoveringKeysAsync()).Should().Be(2, "a new schema has them");
        await ExecuteAsync(
            "ALTER TABLE bm25_postings DROP CONSTRAINT bm25_postings_pkey, ADD PRIMARY KEY (term_id, chunk_id); " +
            "ALTER TABLE bm25_field_postings DROP CONSTRAINT bm25_field_postings_pkey, ADD PRIMARY KEY (term_id, chunk_id, field)");
        var logger = new LevelLogger(LogLevel.Information);

        using (var old = Keyword(_owner, logger: logger))
        {
            (await old.SearchAsync("searchable", cancellationToken: Ct)).Should().ContainSingle();
            await old.IndexChunksAsync([DocumentChunk.Create("doc-2", "another searchable word", 0, 1)], Ct);
        }

        logger.Messages.Where(m => m.Contains("primary key", StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Should().Contain("bm25_postings, bm25_field_postings");
        (await CoveringKeysAsync()).Should().Be(0, "nothing is rebuilt unasked");

        // One at a time: an index cannot be built concurrently inside a transaction, and several statements in one command are one.
        foreach (var statement in GuideStatements())
            await ExecuteAsync(statement);

        (await CoveringKeysAsync()).Should().Be(2);
        logger.Messages.Clear();
        using var rebuilt = Keyword(_owner, logger: logger);
        (await rebuilt.SearchAsync("searchable", cancellationToken: Ct)).Should().HaveCount(2);
        logger.Messages.Should().NotContain(m => m.Contains("primary key", StringComparison.Ordinal));
    }

    private async Task<long> CoveringKeysAsync() => (long)(await ScalarAsync(
        "SELECT count(*) FROM pg_index WHERE indisprimary AND indnatts > indnkeyatts AND indrelid IN ('bm25_postings'::regclass, 'bm25_field_postings'::regclass)"))!;

    private static string[] GuideStatements()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "docs", "GUIDE.md")))
            root = root.Parent;
        var guide = File.ReadAllText(Path.Combine(root!.FullName, "docs", "GUIDE.md"));
        var start = guide.IndexOf("CREATE UNIQUE INDEX CONCURRENTLY bm25_postings_cover", StringComparison.Ordinal);
        return guide[start..guide.IndexOf("```", start, StringComparison.Ordinal)]
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>One schema per application, "public" still on the path: the index in "public" belongs to somebody else.</summary>
    [Fact]
    public async Task While_the_service_creates_its_schema_an_index_further_down_the_search_path_is_not_taken_for_its_own()
    {
        using (var other = Keyword(_owner))
            await other.IndexChunksAsync([DocumentChunk.Create("theirs", "a searchable word", 0, 1)], Ct);
        await ExecuteAsync("CREATE SCHEMA tenant");

        using var mine = Keyword(new NpgsqlConnectionStringBuilder(_owner) { SearchPath = "tenant,public" }.ConnectionString);

        (await mine.SearchAsync("searchable", cancellationToken: Ct)).Should().BeEmpty();
        (await ScalarAsync("SELECT to_regclass('tenant.bm25_terms') IS NOT NULL")).Should().Be(true);
    }

    /// <summary>The list the check reads is the schema the script creates: a column or index added to one has to be added to the other.</summary>
    [Fact]
    public async Task The_checked_columns_and_indexes_are_the_ones_the_schema_script_creates()
    {
        using (var owner = Keyword(_owner)) await owner.EnsureSchemaAsync(Ct);

        var columns = (string[])(await ScalarAsync(
            "SELECT array_agg(table_name || '.' || column_name) FROM information_schema.columns WHERE table_schema = 'public' AND table_name LIKE 'bm25%'"))!;
        var indexes = (string[])(await ScalarAsync(
            "SELECT array_agg(indexname::text) FROM pg_indexes WHERE schemaname = 'public' AND indexname LIKE 'idx_bm25%'"))!;

        PostgresKeywordSearchService.SchemaColumns.Should().BeEquivalentTo(columns);
        PostgresKeywordSearchService.SchemaIndexes.Should().BeEquivalentTo(indexes);
    }

    private static IFluxIndexContext Build(string connectionString, bool autoMigrate, bool indexKeyword = true)
    {
        var builder = FluxIndexContext.CreateBuilder().UsePostgreSQL(connectionString).UseInMemoryEmbedding();
        builder.Options.VectorStore.EnableAutoMigration = autoMigrate;
        builder.Options.GraphStore.AutoMigrate = autoMigrate;
        builder.Options.SemanticCache.AutoMigrate = autoMigrate;
        return builder.AddPostgreSQLStorage().WithIndexerOptions(o => o.IndexKeyword = indexKeyword).Build();
    }

    private static PostgresKeywordSearchService Keyword(
        string connectionString, bool autoMigrate = true, ILogger<PostgresKeywordSearchService>? logger = null) =>
        new(connectionString, logger ?? NullLogger<PostgresKeywordSearchService>.Instance, autoMigrate: autoMigrate);

    /// <summary>A role with <paramref name="privileges"/> on the rows of every table the owner creates, and no CREATE on the schema.</summary>
    private async Task<string> RoleAsync(string name, string privileges)
    {
        await ExecuteAsync(
            $"CREATE ROLE {name} LOGIN PASSWORD '{name}'; GRANT USAGE ON SCHEMA public TO {name}; " +
            $"ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT {privileges} ON TABLES TO {name};");
        return new NpgsqlConnectionStringBuilder(_owner) { Username = name, Password = name }.ConnectionString;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_owner);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_owner);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private sealed class LevelLogger(LogLevel level) : ILogger<PostgresKeywordSearchService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == level)
                Messages.Add(formatter(state, exception));
        }
    }
}
