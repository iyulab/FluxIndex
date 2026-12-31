using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.KeywordSearch;
using FluxIndex.Core.Domain.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Data.Common;
using System.Globalization;

namespace FluxIndex.Storage.PostgreSQL.KeywordSearch;

/// <summary>
/// PostgreSQL-backed implementation of <see cref="IKeywordSearchService"/>.
/// Persists the inverted index in the same database as the vector store, so the keyword leg of a
/// hybrid search survives a restart and is shared by every process pointed at that database.
/// <para>
/// The index behavior — schema shape, tokenization, BM25 ranking, maintenance — lives in
/// <see cref="RelationalKeywordSearchService"/> so it cannot diverge from the other SQL backends.
/// What remains here is PostgreSQL dialect: identity columns, its upsert syntax, and an array
/// parameter in place of an inlined id list.
/// </para>
/// </summary>
public sealed partial class PostgresKeywordSearchService : RelationalKeywordSearchService
{
    private readonly Func<DbConnection> _connect;
    private readonly bool _autoMigrate;
    private bool _schemaGapsWarned;
    private bool _notCoveringLogged;

    /// <summary>
    /// Creates the service from the configured PostgreSQL options. With <see cref="PostgreSQLOptions.AutoMigrate"/> off
    /// it creates and alters nothing.
    /// </summary>
    public PostgresKeywordSearchService(
        IOptions<PostgreSQLOptions> options,
        ILogger<PostgresKeywordSearchService> logger,
        ITextAnalyzer? analyzer = null,
        KeywordFieldOptions? fields = null)
        : base(logger, analyzer, fields)
    {
        ArgumentNullException.ThrowIfNull(options);
        // PostgreSQLOptions.CommandTimeout reaches the keyword index too, not only the vector store: a full keyword
        // rebuild on a large index needs the operator to be able to raise it.
        var connectionString = new NpgsqlConnectionStringBuilder(options.Value.ConnectionString)
        {
            CommandTimeout = options.Value.CommandTimeout,
        }.ConnectionString;
        _connect = () => new NpgsqlConnection(connectionString);
        _autoMigrate = options.Value.AutoMigrate;
    }

    /// <summary>
    /// Creates the service against an explicit connection string. Its <c>Command Timeout</c> (Npgsql default 30 s)
    /// applies to every statement, including document-frequency maintenance during a rebuild.
    /// </summary>
    /// <param name="connectionString">The database holding the keyword index.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="analyzer">The text analyzer; the default one when null.</param>
    /// <param name="fields">The metadata keys scored as fields.</param>
    /// <param name="autoMigrate">
    /// Whether the service may create or alter its relations. When false the schema belongs to someone else: a missing
    /// table is a <see cref="KeywordIndexUnavailableException"/>, and the role needs no DDL privilege.
    /// </param>
    public PostgresKeywordSearchService(
        string connectionString,
        ILogger<PostgresKeywordSearchService> logger,
        ITextAnalyzer? analyzer = null,
        KeywordFieldOptions? fields = null,
        bool autoMigrate = true)
        : base(logger, analyzer, fields)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        _connect = () => new NpgsqlConnection(connectionString);
        _autoMigrate = autoMigrate;
    }

    /// <summary>Creates the service on a data source it shares with the other stores of its provider, which owns it.</summary>
    internal PostgresKeywordSearchService(
        NpgsqlDataSource dataSource,
        ILogger<PostgresKeywordSearchService> logger,
        ITextAnalyzer? analyzer,
        KeywordFieldOptions? fields,
        bool autoMigrate)
        : base(logger, analyzer, fields)
    {
        _connect = dataSource.CreateConnection;
        _autoMigrate = autoMigrate;
    }

    /// <inheritdoc />
    protected override string BackendName => "PostgreSQL";

    /// <summary>
    /// Term ids per document-frequency statement. Each statement costs about the number of terms it names, and a
    /// rebuild of one large entry touches tens of thousands — sent as one statement it ran past the command timeout
    /// (measured: ~68 µs per term on a 1.5 M-posting index). Batches stay inside the caller's transaction, so the
    /// result is the same.
    /// </summary>
    protected override int TermIdBatchSize => 2_000;

    /// <summary>
    /// A B-tree entry holds at most about a third of an 8 KB page (2 704 bytes), and <c>meta_value</c> is in both the
    /// primary key and the lookup index of <c>bm25_chunk_metadata</c>, so a longer value failed the write
    /// (<c>54000</c>). Values above 1 KB are stored as their digest, which leaves room for the chunk id and key.
    /// </summary>
    protected override int? MaxStoredMetadataValueBytes => 1_024;

    /// <inheritdoc />
    protected override DbConnection CreateConnection() => _connect();

    /// <summary>
    /// Mirrors the SQLite schema one-for-one — same relations, same columns, same indexes — because
    /// the shared BM25 implementation queries them by name. Only the types and the identity syntax
    /// are PostgreSQL's.
    /// <para>
    /// Terms are stored already lower-cased by the tokenizer and looked up the same way, so a plain
    /// unique constraint is all the index needs; no case-insensitive collation is involved.
    /// </para>
    /// <para>
    /// <c>bm25_terms.term</c> uses the <c>"C"</c> collation (byte order). Terms are compared only for equality and
    /// sorted only to give writers one insert order, so the database's linguistic collation bought nothing and cost
    /// every term insert and document-frequency update a locale comparison per index level - measured on Korean text
    /// under <c>en_US.utf8</c>, indexing a fresh vocabulary spent most of its time there (107 s against 22-30 s for the
    /// same 2,000 chunks). A table created by an earlier release is converted once on first open; the column type
    /// does not change, so only its unique index is rebuilt.
    /// </para>
    /// <para>
    /// The primary keys of the two posting tables carry the columns the ranking reads, so a term's postings come from the
    /// key alone. Without them every posting is another page of the table. A key made by an earlier release is left as it is:
    /// rebuilding it locks the table for as long as it takes, minutes for millions of chunks. <see cref="LogKeysNotCovering"/> says so.
    /// </para>
    /// </summary>
    protected override string SchemaDdl => """
        CREATE TABLE IF NOT EXISTS bm25_terms (
            id bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
            term text COLLATE "C" NOT NULL UNIQUE,
            document_frequency integer NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS bm25_postings (
            term_id bigint NOT NULL REFERENCES bm25_terms(id) ON DELETE CASCADE,
            chunk_id text NOT NULL,
            term_frequency integer NOT NULL,
            document_length integer NOT NULL,
            PRIMARY KEY (term_id, chunk_id) INCLUDE (term_frequency, document_length)
        );

        CREATE TABLE IF NOT EXISTS bm25_field_postings (
            term_id bigint NOT NULL REFERENCES bm25_terms(id) ON DELETE CASCADE,
            chunk_id text NOT NULL,
            field text NOT NULL,
            term_frequency integer NOT NULL,
            field_length integer NOT NULL,
            document_length integer NOT NULL,
            PRIMARY KEY (term_id, chunk_id, field) INCLUDE (term_frequency, field_length, document_length)
        );

        CREATE TABLE IF NOT EXISTS bm25_chunks (
            chunk_id text PRIMARY KEY,
            document_id text NOT NULL,
            chunk_index integer NOT NULL DEFAULT 0,
            content text NOT NULL,
            token_count integer NOT NULL DEFAULT 0,
            metadata text
        );

        CREATE TABLE IF NOT EXISTS bm25_chunk_metadata (
            chunk_id text NOT NULL,
            meta_key text NOT NULL,
            meta_value text NOT NULL,
            PRIMARY KEY (chunk_id, meta_key, meta_value)
        );

        CREATE INDEX IF NOT EXISTS idx_bm25_chunk_metadata_lookup
            ON bm25_chunk_metadata (meta_key, meta_value);

        CREATE TABLE IF NOT EXISTS bm25_statistics (
            key text PRIMARY KEY,
            value double precision NOT NULL
        );

        -- The UNIQUE constraint on bm25_terms.term already indexes the column; a second index on it only doubled
        -- the cost of every term insert and document-frequency update. Dropped where an earlier release created it.
        DROP INDEX IF EXISTS idx_bm25_terms_term;

        -- A table created before term used the "C" collation is converted once (the unique index is rebuilt).
        DO $$
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_attribute
                WHERE attrelid = 'bm25_terms'::regclass AND attname = 'term'
                  AND attcollation <> 'pg_catalog."C"'::regcollation) THEN
                ALTER TABLE bm25_terms ALTER COLUMN term TYPE text COLLATE "C";
            END IF;
        END $$;
        CREATE INDEX IF NOT EXISTS idx_bm25_postings_chunk ON bm25_postings(chunk_id);
        CREATE INDEX IF NOT EXISTS idx_bm25_field_postings_chunk ON bm25_field_postings(chunk_id);
        CREATE INDEX IF NOT EXISTS idx_bm25_chunks_document ON bm25_chunks(document_id);
        """;

    /// <summary>
    /// <c>DO NOTHING</c> leaves an existing row unlocked. The no-op <c>DO UPDATE</c> this replaced returned the id in
    /// one statement but locked the row to the end of the transaction, so every writer sharing the word waited for
    /// the whole batch.
    /// </summary>
    protected override string InsertTermIfAbsentSql => """
        INSERT INTO bm25_terms (term, document_frequency) VALUES (@term, 0)
        ON CONFLICT (term) DO NOTHING;
        """;

    /// <summary>
    /// One statement for the whole set, in the given order (the rows are inserted in the order the sorted select
    /// produces them), so a registration costs one round trip rather than one per term.
    /// </summary>
    protected override async Task InsertTermsAsync(DbConnection connection, IReadOnlyList<string> orderedTerms, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO bm25_terms (term, document_frequency)
            SELECT t, 0 FROM unnest(@terms) AS t ORDER BY t COLLATE "C"
            ON CONFLICT (term) DO NOTHING;
            """;
        AddParameter(command, "@terms", orderedTerms.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writers run concurrently here, so new terms are committed before the write transaction starts.</summary>
    protected override bool RegistersTermsInOwnTransaction => true;

    /// <summary>
    /// <c>NO KEY UPDATE</c>, not <c>UPDATE</c>: every posting insert takes a key-share lock on its term row through
    /// the foreign key and holds it to commit, and <c>FOR UPDATE</c> would wait for every such writer's whole batch.
    /// </summary>
    protected override string? TermRowLockClause => "FOR NO KEY UPDATE";

    /// <inheritdoc />
    protected override string? ExclusiveRowLockClause => "FOR UPDATE";

    /// <summary>
    /// A zero-frequency row another writer holds is one that writer is giving a posting; it is skipped rather than
    /// waited for (and would be kept anyway).
    /// </summary>
    protected override string? TermCleanupLockClause => "FOR UPDATE SKIP LOCKED";

    /// <summary>
    /// One transaction-scoped advisory lock per chunk id, in ascending key order so two writers cannot wait on each
    /// other in both directions. Keys are a hash of the chunk id under a fixed class id; a collision only makes two
    /// unrelated chunks take turns.
    /// </summary>
    protected override async Task LockChunksAsync(DbConnection connection, IReadOnlyCollection<string> chunkIds, CancellationToken cancellationToken)
    {
        var keys = chunkIds.Select(ChunkLockKey).Distinct().Order().ToArray();
        if (keys.Length == 0)
            return;

        // One statement for the whole batch: the locks are taken as unnest yields the sorted keys, in array order, and
        // the aggregate makes every row's call run before the statement returns.
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(pg_advisory_xact_lock(@lockClass, k)) FROM unnest(@lockKeys) AS k";
        AddParameter(command, "@lockClass", ChunkLockClass);
        AddParameter(command, "@lockKeys", keys);
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The advisory-lock class id of keyword-index chunk locks (ASCII "FXKC").</summary>
    private const int ChunkLockClass = 0x46584B43;

    /// <summary>FNV-1a over the UTF-16 code units of the chunk id - stable across processes, unlike string.GetHashCode.</summary>
    private static int ChunkLockKey(string chunkId)
    {
        var hash = 2166136261u;
        foreach (var c in chunkId)
        {
            hash ^= c;
            hash *= 16777619u;
        }

        return unchecked((int)hash);
    }

    /// <summary>A posting whose term row a concurrent cleanup removed fails its foreign key (<c>23503</c>).</summary>
    protected override bool IsTermRowRemovedFailure(DbException exception)
        => exception is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation, TableName: "bm25_postings" or "bm25_field_postings" };

    /// <inheritdoc />
    protected override string BuildTermTextPredicate(DbCommand command, string columnRef, IReadOnlyCollection<string> terms)
    {
        AddParameter(command, "@terms", terms.ToArray());
        return $"{columnRef} = ANY(@terms)";
    }

    /// <summary>Most rows one array-valued insert carries, so a very large batch does not build one huge message.</summary>
    private const int RowsPerArrayInsert = 50_000;

    /// <summary>
    /// One <c>INSERT … SELECT FROM unnest(…)</c> per <see cref="RowsPerArrayInsert"/> rows: each column travels as one
    /// array parameter, so the statement and its parameter count stay the same size whatever the batch holds.
    /// </summary>
    protected override async Task InsertRowsAsync(
        DbConnection connection,
        string table,
        IReadOnlyList<string> columns,
        IReadOnlyList<Array> values,
        string conflictClause,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(values);

        var count = values[0].Length;
        for (var start = 0; start < count; start += RowsPerArrayInsert)
        {
            var length = Math.Min(RowsPerArrayInsert, count - start);
            await using var command = connection.CreateCommand();
            var parameters = new List<string>(columns.Count);
            for (var c = 0; c < columns.Count; c++)
            {
                var slice = Array.CreateInstance(values[c].GetType().GetElementType()!, length);
                Array.Copy(values[c], start, slice, 0, length);
                var name = "@c" + c.ToString(CultureInfo.InvariantCulture);
                parameters.Add(name);
                AddParameter(command, name, slice);
            }

            command.CommandText =
                $"INSERT INTO {table} ({string.Join(", ", columns)}) SELECT * FROM unnest({string.Join(", ", parameters)}) {conflictClause}";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    protected override string UpsertStatisticSql => """
        INSERT INTO bm25_statistics (key, value) VALUES (@key, @value)
        ON CONFLICT (key) DO UPDATE SET value = excluded.value;
        """;

    /// <summary>
    /// Nothing to run. PostgreSQL reclaims space through autovacuum, and an explicit VACUUM cannot run
    /// inside a transaction and requires table ownership — so issuing one here would fail for exactly
    /// the deployments that share a database with other applications.
    /// </summary>
    protected override string? CompactSql => null;

    /// <summary>The columns <see cref="SchemaDdl"/> creates, as <c>table.column</c>.</summary>
    internal static IReadOnlyList<string> SchemaColumns { get; } =
    [
        "bm25_terms.id", "bm25_terms.term", "bm25_terms.document_frequency",
        "bm25_postings.term_id", "bm25_postings.chunk_id", "bm25_postings.term_frequency", "bm25_postings.document_length",
        "bm25_field_postings.term_id", "bm25_field_postings.chunk_id", "bm25_field_postings.field",
        "bm25_field_postings.term_frequency", "bm25_field_postings.field_length", "bm25_field_postings.document_length",
        "bm25_chunks.chunk_id", "bm25_chunks.document_id", "bm25_chunks.chunk_index", "bm25_chunks.content",
        "bm25_chunks.token_count", "bm25_chunks.metadata",
        "bm25_chunk_metadata.chunk_id", "bm25_chunk_metadata.meta_key", "bm25_chunk_metadata.meta_value",
        "bm25_statistics.key", "bm25_statistics.value",
    ];

    /// <summary>The indexes <see cref="SchemaDdl"/> creates beside the primary and unique keys.</summary>
    internal static IReadOnlyList<string> SchemaIndexes { get; } =
    [
        "idx_bm25_chunk_metadata_lookup", "idx_bm25_postings_chunk", "idx_bm25_field_postings_chunk", "idx_bm25_chunks_document",
    ];

    /// <inheritdoc />
    /// <remarks>
    /// The catalogue is read first and nothing is executed when the schema is complete. "If not exists" is not a no-op
    /// for privileges: PostgreSQL checks CREATE on the schema (and ownership of the table, for an index) before it looks
    /// whether the relation is there, so a role that may only read and write rows failed on a finished schema. What has
    /// to run runs under <see cref="PostgresSchemaLock"/>: keyword indexes started at the same moment take turns.
    /// </remarks>
    protected override async Task ExecuteSchemaDdlAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var (missing, outdated, notCovering) = await ReadSchemaGapsAsync(connection, cancellationToken).ConfigureAwait(false);
        if (notCovering.Count > 0 && !_notCoveringLogged)
        {
            _notCoveringLogged = true;
            var tables = string.Join(", ", notCovering);
            LogKeysNotCovering(Logger, tables);
        }

        if (missing.Count == 0 && outdated.Count == 0)
            return;

        if (_autoMigrate)
        {
            await PostgresSchemaLock.RunAsync(
                connection, () => base.ExecuteSchemaDdlAsync(connection, cancellationToken), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (missing.Count > 0)
        {
            throw new KeywordIndexUnavailableException(
                $"The PostgreSQL keyword index schema is incomplete and automatic migration is off, so nothing was created. Missing: {string.Join(", ", missing)}. " +
                "Provision it with the role that owns the schema (the same registration with automatic migration on creates it), " +
                "or check that the tables are on this role's search_path.");
        }

        // Every statement works without these; they only cost time.
        if (!_schemaGapsWarned)
        {
            _schemaGapsWarned = true;
            LogSchemaOutdated(Logger, string.Join(", ", outdated));
        }
    }

    /// <summary>
    /// What <see cref="SchemaDdl"/> would change: <c>Missing</c> relations and columns, without which statements fail, and
    /// <c>Outdated</c> parts (indexes, the term collation) that only cost time. <c>NotCovering</c> names the posting tables whose
    /// primary key an earlier release made, which it does not change.
    /// </summary>
    /// <remarks>
    /// While this service may create the schema it looks in <c>current_schema()</c>, where the DDL would create it: an
    /// index another application keeps further down the search path is not this one's. When it may not, the tables its
    /// statements resolve to are the ones that count, wherever the search path finds them.
    /// </remarks>
    private async Task<(List<string> Missing, List<string> Outdated, List<string> NotCovering)> ReadSchemaGapsAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH scope AS (
                SELECT CASE WHEN @createHere THEN quote_ident(current_schema()) || '.' ELSE '' END AS prefix
            ), columns AS (
                SELECT c AS name, to_regclass(prefix || split_part(c, '.', 1)) AS relation, split_part(c, '.', 2) AS attribute, position
                FROM scope, unnest(@columns) WITH ORDINALITY AS u(c, position)
            )
            SELECT * FROM (
                SELECT 0 AS kind, CASE WHEN relation IS NULL THEN split_part(name, '.', 1) ELSE name END AS name, min(position) AS position
                FROM columns
                WHERE relation IS NULL
                   OR NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = relation AND attname = attribute AND NOT attisdropped)
                GROUP BY 1, 2
                UNION ALL
                SELECT 1, i, 1000 + position
                FROM scope, unnest(@indexes) WITH ORDINALITY AS u(i, position)
                WHERE to_regclass(prefix || i) IS NULL
                UNION ALL
                SELECT 1, 'bm25_terms.term COLLATE "C"', 2000
                FROM columns JOIN pg_attribute ON attrelid = relation AND attname = attribute
                WHERE name = 'bm25_terms.term' AND attcollation <> 'pg_catalog."C"'::regcollation
                UNION ALL
                SELECT 1, 'idx_bm25_terms_term (redundant, to be dropped)', 2001
                FROM scope
                WHERE to_regclass(prefix || 'idx_bm25_terms_term') IS NOT NULL
                UNION ALL
                SELECT 2, t, 3000
                FROM scope, unnest(ARRAY['bm25_postings', 'bm25_field_postings']) AS t
                JOIN pg_index ON indrelid = to_regclass((SELECT prefix FROM scope) || t) AND indisprimary
                WHERE indnatts = indnkeyatts
            ) AS gaps
            ORDER BY position
            """;
        AddParameter(command, "@createHere", _autoMigrate);
        AddParameter(command, "@columns", SchemaColumns.ToArray());
        AddParameter(command, "@indexes", SchemaIndexes.ToArray());

        var missing = new List<string>();
        var outdated = new List<string>();
        var notCovering = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var part = reader.GetInt32(0) switch { 0 => missing, 1 => outdated, _ => notCovering };
            part.Add(reader.GetString(1));
        }

        return (missing, outdated, notCovering);
    }

    /// <summary>
    /// A missing privilege, relation, column or schema, and a write on a read-only server: refused the same way until
    /// somebody changes the database.
    /// </summary>
    protected override bool IsAccessFailure(DbException exception) => exception is PostgresException
    {
        SqlState: PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedColumn
            or PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.ReadOnlySqlTransaction,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The PostgreSQL keyword index works but its schema is behind this release and automatic migration is off: {Outdated}")]
    private static partial void LogSchemaOutdated(ILogger logger, string outdated);

    [LoggerMessage(Level = LogLevel.Information, Message = "The primary key of {Tables} was made by an earlier release and does not hold the columns keyword ranking reads. Searches work; on a large index they are slower than they could be. The guide (The keyword index) has the statements that rebuild it while the index stays in use")]
    private static partial void LogKeysNotCovering(ILogger logger, string tables);

    private protected override bool RanksInDatabase => true;

    private protected override string BuildChunkIdPredicate(DbCommand command, string columnRef, IReadOnlyList<string> chunkIds)
    {
        AddParameter(command, "@rankedIds", chunkIds.ToArray());
        return $"{columnRef} = ANY(@rankedIds)";
    }

    /// <summary>
    /// A condition is applied before the ranking while it accepts at most this share of the chunks. A wider one would have the
    /// server look up nearly every posting; it is tested on the best chunks afterwards, and few of those fail it.
    /// </summary>
    private const double NarrowShare = 0.05;

    /// <summary>In a small index a condition is always applied first while it accepts at most this many chunks.</summary>
    internal int NarrowLeast { get; init; } = 20_000;

    /// <inheritdoc />
    /// <remarks>
    /// One statement sums each chunk's BM25F over the terms and returns the best. The server's just-in-time compilation is off
    /// for it: its cost estimate asks for the compilation, which takes longer than the query.
    /// </remarks>
    private protected override async Task<IReadOnlyList<string>> RankInDatabaseAsync(
        DbConnection connection, RankingRequest request, CancellationToken cancellationToken)
    {
        var wide = await FindWideConditionsAsync(connection, request, cancellationToken).ConfigureAwait(false);

        // Room for some of the best to fail a wide condition; many more are ranked when too many do.
        for (var limit = wide.Count == 0 ? request.Count : (2L * request.Count) + 20; ; limit *= 8)
        {
            await using var command = connection.CreateCommand();
            var narrow = string.Concat(Enumerable.Range(0, request.Filter.Count).Except(wide).Select(i => $" AND x.chunk_id IN (SELECT m.chunk_id {ConditionSource(command, request, i)})"));
            if (request.DocumentId is not null)
            {
                narrow += " AND x.chunk_id IN (SELECT c.chunk_id FROM bm25_chunks c WHERE c.document_id = @documentIdFilter)";
                AddParameter(command, "@documentIdFilter", request.DocumentId);
            }

            var accepted = wide.Count == 0
                ? "true"
                : string.Join(" AND ", wide.Select(i => $"EXISTS (SELECT 1 {ConditionSource(command, request, i)} AND m.chunk_id = r.chunk_id)"));
            command.CommandText = $"""
                SELECT set_config('jit', 'off', true);
                WITH q AS (SELECT * FROM unnest(@termIds, @termWeights) AS u(term_id, weight)),
                {ScoresSql(request, narrow)}
                SELECT r.chunk_id, {accepted}
                FROM (SELECT chunk_id, score FROM scores ORDER BY score DESC, chunk_id LIMIT @limit) AS r
                ORDER BY r.score DESC, r.chunk_id;
                """;
            AddParameter(command, "@termIds", request.TermIds);
            AddParameter(command, "@termWeights", request.TermWeights);
            AddParameter(command, "@k1", request.K1);
            AddParameter(command, "@b", request.B);
            AddParameter(command, "@averageLength", request.AverageDocumentLength);
            AddParameter(command, "@limit", limit);
            if (request.Fields.Count > 0)
            {
                AddParameter(command, "@fieldNames", request.Fields.Select(f => f.Name).ToArray());
                AddParameter(command, "@fieldWeights", request.Fields.Select(f => f.Weight).ToArray());
                AddParameter(command, "@fieldLengths", request.Fields.Select(f => f.AverageLength).ToArray());
            }

            var best = new List<string>();
            var read = 0L;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            while (best.Count < request.Count && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                read++;
                if (reader.GetBoolean(1))
                    best.Add(reader.GetString(0));
            }

            if (best.Count == request.Count || read < limit)
                return best;
        }
    }

    /// <summary>The common table expressions that end in <c>scores(chunk_id, score)</c>.</summary>
    private static string ScoresSql(RankingRequest request, string narrow)
    {
        const string BodyFrequency = "x.term_frequency / (1 - @b + @b * (x.document_length / @averageLength))";
        if (request.Fields.Count == 0)
        {
            return $"""
                scores AS (
                    SELECT chunk_id, sum(weight * frequency * (@k1 + 1) / (frequency + @k1)) AS score
                    FROM (SELECT x.chunk_id, q.weight, {BodyFrequency} AS frequency
                          FROM q JOIN bm25_postings x ON x.term_id = q.term_id WHERE true{narrow}) AS body
                    GROUP BY chunk_id)
                """;
        }

        // BM25F: the length-normalized frequencies of a term in the text and the fields are added up and saturated once.
        return $"""
            evidence AS (
                SELECT x.chunk_id, x.term_id, q.weight, {BodyFrequency} AS frequency
                FROM q JOIN bm25_postings x ON x.term_id = q.term_id WHERE true{narrow}
                UNION ALL
                SELECT x.chunk_id, x.term_id, q.weight,
                    n.weight * x.term_frequency / CASE WHEN n.average > 0 THEN 1 - @b + @b * (x.field_length / n.average) ELSE 1 END
                FROM q JOIN bm25_field_postings x ON x.term_id = q.term_id
                JOIN unnest(@fieldNames, @fieldWeights, @fieldLengths) AS n(field, weight, average) ON n.field = x.field
                WHERE true{narrow}),
            terms AS (
                SELECT chunk_id, weight, sum(frequency) AS frequency FROM evidence GROUP BY chunk_id, term_id, weight),
            scores AS (
                SELECT chunk_id, sum(CASE WHEN frequency = 0 THEN 0 ELSE weight * frequency * (@k1 + 1) / (frequency + @k1) END) AS score
                FROM terms GROUP BY chunk_id)
            """;
    }

    /// <summary>Which conditions accept more chunks than are worth applying first. Counts no further than that.</summary>
    private async Task<List<int>> FindWideConditionsAsync(
        DbConnection connection, RankingRequest request, CancellationToken cancellationToken)
    {
        var wide = new List<int>();
        var most = (long)Math.Max(NarrowLeast, request.TotalDocuments * NarrowShare);
        if (request.Filter.Count == 0 || request.TotalDocuments <= most)
            return wide;

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT " + string.Join(", ", request.Filter.Select((_, i) =>
            $"(SELECT count(*) FROM (SELECT 1 {ConditionSource(command, request, i)} LIMIT @most + 1) AS c{i}) > @most"));
        AddParameter(command, "@most", most);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < request.Filter.Count; i++)
        {
            if (reader.GetBoolean(i))
                wide.Add(i);
        }

        return wide;
    }

    /// <summary>The rows that meet one condition, as <c>m</c>.</summary>
    private static string ConditionSource(DbCommand command, RankingRequest request, int index)
    {
        var (key, accepted) = request.Filter[index];
        AddParameter(command, $"@accepted{index}", accepted);
        if (key is null)
            return $"FROM bm25_chunks m WHERE m.document_id = ANY(@accepted{index})";

        AddParameter(command, $"@key{index}", key);
        return $"FROM bm25_chunk_metadata m WHERE m.meta_key = @key{index} AND m.meta_value = ANY(@accepted{index})";
    }

    /// <summary>
    /// PostgreSQL has a real array type, so the ids travel as one parameter. The statement stays a
    /// fixed size no matter how many terms a batch touched, which is why
    /// <see cref="RelationalKeywordSearchService.TermIdBatchSize"/> is left unbounded here.
    /// </summary>
    protected override string BuildTermIdPredicate(
        DbCommand command,
        string columnRef,
        IReadOnlyCollection<long> termIds)
    {
        AddParameter(command, "@termIds", termIds.ToArray());
        return $"{columnRef} = ANY(@termIds)";
    }
}
