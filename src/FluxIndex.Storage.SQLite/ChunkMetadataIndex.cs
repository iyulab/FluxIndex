using System.Data.Common;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Base;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FluxIndex.Storage.SQLite;

/// <summary>
/// <c>vector_chunk_metadata</c>: one row for each value a chunk's metadata holds under a key, so an equality or any-of
/// filter is resolved to its chunks through a B-tree instead of by reading every chunk's metadata.
/// </summary>
/// <remarks>
/// <para>
/// Triggers on <c>vector_chunks</c> maintain it, the way they maintain <c>chunk_fts</c>: every statement that writes, moves
/// or deletes a chunk is covered, one issued by an earlier version of this library included.
/// </para>
/// <para>
/// It answers with a superset. A value is stored up to <see cref="ValuePrefixLength"/> characters, and one whose text in
/// SQLite can differ from its text in .NET (a fraction, a nested object) is stored as an empty BLOB that every lookup of
/// its key accepts. <see cref="MetadataFilterMatcher"/> still decides each match.
/// </para>
/// </remarks>
internal static class ChunkMetadataIndex
{
    internal const string TableName = "vector_chunk_metadata";
    private const int ValuePrefixLength = 128;

    // Values bound per statement (well under SQLite's variable limit).
    private const int BatchSize = 900;

    /// <summary>
    /// Creates the table with its triggers and fills it from the chunks already stored, all or nothing. In a store that has
    /// the table with triggers of another version, only the triggers are replaced. Otherwise a no-op.
    /// </summary>
    public static async Task EnsureAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (await FindMissingSqlAsync(context, cancellationToken) is null)
            return;

        // BEGIN IMMEDIATE (Microsoft.Data.Sqlite's default): a second process waits here and then finds nothing missing.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await FindMissingSqlAsync(context, cancellationToken) is not { } sql)
            return;

        var timeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(0); // the backfill reads every chunk of an existing store
        try
        {
            await context.Database.ExecuteSqlRawAsync(sql.Replace("{", "{{").Replace("}", "}}"), cancellationToken);
        }
        finally
        {
            context.Database.SetCommandTimeout(timeout);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>What brings the store to this version of the index, or null when it is there.</summary>
    private static async Task<string?> FindMissingSqlAsync(DbContext context, CancellationToken cancellationToken)
    {
        var stored = (await context.Database
            .SqlQuery<string>($"SELECT sql AS \"Value\" FROM sqlite_master WHERE name = {TableName} OR (type = 'trigger' AND name LIKE {TableName + "%"})")
            .ToListAsync(cancellationToken))
            .Select(Normalize)
            .ToHashSet(StringComparer.Ordinal);

        var missing = s_triggers
            .Where(t => !stored.Contains(Normalize(t.Sql)))
            .Select(t => $"DROP TRIGGER IF EXISTS {t.Name};\n{t.Sql};")
            .ToList();
        if (!stored.Any(sql => sql.StartsWith("CREATE TABLE", StringComparison.Ordinal)))
            missing.Insert(0, CreateTableSql);
        return missing.Count == 0 ? null : string.Join('\n', missing);

        static string Normalize(string sql) => sql.ReplaceLineEndings("\n");
    }

    /// <summary>
    /// The chunks that hold one of <paramref name="values"/> under <paramref name="key"/>, or null when there are more than
    /// <paramref name="limit"/>. <see cref="FilterKeys.DocumentId"/> is read from the chunk's own column, as the matcher does.
    /// </summary>
    public static async Task<HashSet<string>?> FindAsync(
        DbConnection connection,
        string key,
        IReadOnlyCollection<string> values,
        long limit,
        CancellationToken cancellationToken)
    {
        var byDocument = string.Equals(key, FilterKeys.DocumentId, StringComparison.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in values.Chunk(BatchSize))
        {
            using var command = connection.CreateCommand();
            command.CommandText = byDocument
                ? $"SELECT Id FROM vector_chunks WHERE DocumentId IN ({string.Join(",", batch.Select((_, i) => $"@v{i}"))})"
                : $"SELECT chunk_id FROM {TableName} WHERE meta_key = @key AND meta_value IN (x'',{string.Join(",", batch.Select((_, i) => $"substr(@v{i},1,{ValuePrefixLength})"))})";
            command.Parameters.Add(new SqliteParameter("@key", key));
            for (var i = 0; i < batch.Length; i++)
                command.Parameters.Add(new SqliteParameter($"@v{i}", batch[i]));

            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.Add(reader.GetString(0));
                if (found.Count > limit)
                    return null;
            }
        }

        return found;
    }

    private static string Value(string row) =>
        $"CASE WHEN {row}.type IN ('true','false') THEN {row}.type " +
        $"WHEN {row}.type = 'text' THEN substr({row}.value,1,{ValuePrefixLength}) " +
        $"WHEN typeof({row}.value) = 'integer' THEN CAST({row}.value AS TEXT) ELSE x'' END";

    // A JSON null is a key that was never written (MetadataValues), and a chunk without a value matches no named value.
    private static string ScalarsOf(string json, string select, string from = "") => $"""
        SELECT {select}, {Value("e")} FROM {from}json_each({Parsed(json)}) e
        WHERE e.key IS NOT NULL AND e.type NOT IN ('array','null')
        """;

    private static string ElementsOf(string json, string select, string from = "") => $"""
        SELECT {select}, {Value("a")} FROM {from}json_each({Parsed(json)}) e, json_each(CASE WHEN e.type = 'array' THEN e.value ELSE '[]' END) a
        WHERE e.key IS NOT NULL AND a.type <> 'null'
        """;

    private static string Parsed(string json) => $"CASE WHEN json_valid({json}) THEN {json} ELSE '[]' END";

    private static string Insert(string json, string chunkId, string from = "") => $"""
        INSERT OR IGNORE INTO {TableName} (chunk_id, meta_key, meta_value)
        {ScalarsOf(json, $"{chunkId}, e.key", from)}
        UNION
        {ElementsOf(json, $"{chunkId}, e.key", from)};
        """;

    // By the old values, so the primary key finds the rows and no second index is needed. The shape decides that: given one
    // subquery with a UNION, SQLite reads the whole table for every chunk; without the chunk_id term it reads, once ANALYZE
    // has run, every chunk that shares the value.
    private static string Delete(string rows) => $"DELETE FROM {TableName} WHERE chunk_id = OLD.Id AND (meta_key, meta_value) IN ({rows});";

    private static readonly string s_insertNew = Insert("NEW.Metadata", "NEW.Id");

    private static readonly string s_deleteOld =
        Delete(ScalarsOf("OLD.Metadata", "CAST(e.key AS TEXT)")) + "\n" + Delete(ElementsOf("OLD.Metadata", "CAST(e.key AS TEXT)"));

    private static readonly string CreateTableSql = $"""
        CREATE TABLE {TableName} (
            meta_key TEXT NOT NULL,
            meta_value NOT NULL,
            chunk_id TEXT NOT NULL,
            PRIMARY KEY (meta_key, meta_value, chunk_id)
        ) WITHOUT ROWID;
        {Insert("c.Metadata", "c.Id", "vector_chunks c, ")}

        """;

    private static readonly (string Name, string Sql)[] s_triggers =
    [
        ($"{TableName}_insert", $"""
            CREATE TRIGGER {TableName}_insert AFTER INSERT ON vector_chunks BEGIN
                {s_insertNew}
            END
            """),
        ($"{TableName}_delete", $"""
            CREATE TRIGGER {TableName}_delete AFTER DELETE ON vector_chunks BEGIN
                {s_deleteOld}
            END
            """),
        ($"{TableName}_update", $"""
            CREATE TRIGGER {TableName}_update AFTER UPDATE OF Id, Metadata ON vector_chunks
            WHEN OLD.Id IS NOT NEW.Id OR OLD.Metadata IS NOT NEW.Metadata BEGIN
                {s_deleteOld}
                {s_insertNew}
            END
            """),
    ];
}
