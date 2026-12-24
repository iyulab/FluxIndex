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

    /// <summary>Creates the table with its triggers and fills it from the chunks already stored, all or nothing. A no-op once it exists.</summary>
    public static async Task EnsureAsync(DbContext context, CancellationToken cancellationToken)
    {
        if (await ExistsAsync(context, cancellationToken))
            return;

        // BEGIN IMMEDIATE (Microsoft.Data.Sqlite's default): a second process waits here and then finds the table.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await ExistsAsync(context, cancellationToken))
            return;

        var timeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(0); // the backfill reads every chunk of an existing store
        try
        {
            await context.Database.ExecuteSqlRawAsync(CreateSql.Replace("{", "{{").Replace("}", "}}"), cancellationToken);
        }
        finally
        {
            context.Database.SetCommandTimeout(timeout);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static Task<bool> ExistsAsync(DbContext context, CancellationToken cancellationToken) =>
        context.Database
            .SqlQuery<int>($"SELECT 1 AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = {TableName}")
            .AnyAsync(cancellationToken);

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
    private static string RowsOf(string json, string chunkId, string from) => $"""
        SELECT e.key, {Value("e")}, {chunkId}
        FROM {from}json_each(CASE WHEN json_valid({json}) THEN {json} ELSE '[]' END) e
        WHERE e.key IS NOT NULL AND e.type NOT IN ('array','null')
        UNION
        SELECT e.key, {Value("a")}, {chunkId}
        FROM {from}json_each(CASE WHEN json_valid({json}) THEN {json} ELSE '[]' END) e,
             json_each(CASE WHEN e.type = 'array' THEN e.value ELSE '[]' END) a
        WHERE e.key IS NOT NULL AND a.type <> 'null'
        """;

    private static readonly string s_insertNew = $"""
        INSERT OR IGNORE INTO {TableName} (meta_key, meta_value, chunk_id)
        {RowsOf("NEW.Metadata", "NEW.Id", "")};
        """;

    // By the old values, so the primary key finds the rows and no second index is needed.
    private static readonly string s_deleteOld = $"""
        DELETE FROM {TableName} WHERE (meta_key, meta_value, chunk_id) IN ({RowsOf("OLD.Metadata", "OLD.Id", "")});
        """;

    private static readonly string CreateSql = $"""
        CREATE TABLE {TableName} (
            meta_key TEXT NOT NULL,
            meta_value NOT NULL,
            chunk_id TEXT NOT NULL,
            PRIMARY KEY (meta_key, meta_value, chunk_id)
        ) WITHOUT ROWID;
        INSERT OR IGNORE INTO {TableName} (meta_key, meta_value, chunk_id)
        {RowsOf("c.Metadata", "c.Id", "vector_chunks c, ")};
        CREATE TRIGGER vector_chunk_metadata_insert AFTER INSERT ON vector_chunks BEGIN
            {s_insertNew}
        END;
        CREATE TRIGGER vector_chunk_metadata_delete AFTER DELETE ON vector_chunks BEGIN
            {s_deleteOld}
        END;
        CREATE TRIGGER vector_chunk_metadata_update AFTER UPDATE OF Id, Metadata ON vector_chunks
        WHEN OLD.Id IS NOT NEW.Id OR OLD.Metadata IS NOT NEW.Metadata BEGIN
            {s_deleteOld}
            {s_insertNew}
        END;
        """;
}
