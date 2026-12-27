using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FluxIndex.Storage.SQLite;

/// <summary>
/// Work on a whole database file that no store does by itself, because only the application knows when it may take the
/// time: emptying the write-ahead log, and removing what earlier deletes left behind.
/// </summary>
/// <remarks>
/// Every component that shares the file (vector store, keyword index, graph, semantic cache) is covered by one call. A
/// component with a file of its own needs a call for that file.
/// </remarks>
public static class SQLiteMaintenance
{
    /// <summary>
    /// Copies the write-ahead log into the database file and empties it. A delete is written to the log first, next to the
    /// pages it replaces, so deleted text can be read from the <c>-wal</c> file until this has run.
    /// </summary>
    /// <param name="connectionString">The connection string of the database, e.g. <see cref="SQLiteOptions.GetConnectionString"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <see langword="false"/> when another connection was still reading or writing after the connection's timeout
    /// (<c>Default Timeout</c>, 30 s unless set), so the log could not be emptied; call again later.
    /// </returns>
    public static async Task<bool> CheckpointAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        return await EmptyLogAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the deleted text and vectors that are still in the file: from before <see cref="SQLiteOptions.SecureDelete"/> was on, or
    /// from an earlier version. Rewrites the file (<c>VACUUM</c>), so it takes time and free disk space in proportion to its
    /// size, and writers wait meanwhile. Needed once per database.
    /// </summary>
    /// <param name="connectionString">The connection string of the database, e.g. <see cref="SQLiteOptions.GetConnectionString"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Whether the write-ahead log could be emptied too; if <see langword="false"/>, call <see cref="CheckpointAsync"/> later.
    /// </returns>
    public static async Task<bool> PurgeDeletedContentAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 0; // as long as the size of the file takes

        // The full-text index holds the words of deleted rows in live rows of its own, which VACUUM copies as they are.
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'chunk_fts'";
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0)
        {
            command.CommandText = "INSERT INTO chunk_fts(chunk_fts) VALUES('optimize')";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await ZeroDeletedVectorsAsync(connection, cancellationToken).ConfigureAwait(false);

        command.CommandText = "VACUUM";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return await EmptyLogAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Zeroes the slots of deleted vectors. A vec0 table keeps its vectors in blobs of a fixed number of slots, with a bitmap
    /// of the slots in use beside them; these are ordinary tables, so this works without the extension.
    /// </summary>
    private static async Task ZeroDeletedVectorsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name GLOB 'chunk_embeddings*_vector_chunks00'";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                tables.Add(reader.GetString(0).Replace("\"", "\"\"", StringComparison.Ordinal));
        }

        foreach (var vectors in tables)
        {
            var chunks = vectors[..^"_vector_chunks00".Length] + "_chunks";
            await using var transaction = connection.BeginTransaction(); // immediate: no vector is stored meanwhile
            var used = new List<(long Id, int Slots, byte[] InUse)>();
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = $"SELECT chunk_id, size, validity FROM \"{chunks}\"";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    used.Add((reader.GetInt64(0), reader.GetInt32(1), (byte[])reader.GetValue(2)));
            }

            foreach (var (id, slots, inUse) in used)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var blob = new SqliteBlob(connection, vectors, "vectors", id);
                var zeros = new byte[blob.Length / slots];
                for (var slot = 0; slot < slots; slot++)
                {
                    if ((inUse[slot / 8] >> (slot % 8) & 1) != 0)
                        continue;
                    blob.Position = (long)slot * zeros.Length;
                    await blob.WriteAsync(zeros, cancellationToken).ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<SqliteConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        // Never create a file: a mistyped path must not look like a database that was cleaned.
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.ReadWriteCreate)
            builder.Mode = SqliteOpenMode.ReadWrite;

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            // The checkpoint reports a busy database in its result instead of failing, so only this makes it wait.
            command.CommandText = string.Create(CultureInfo.InvariantCulture,
                $"PRAGMA busy_timeout={Math.Max(0, builder.DefaultTimeout) * 1000L}; PRAGMA secure_delete=ON");
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<bool> EmptyLogAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!await TruncateLogAsync(connection, cancellationToken).ConfigureAwait(false))
            return false;

        var tail = await ReadUnusedTailAsync(connection, cancellationToken).ConfigureAwait(false);
        if (tail <= 0)
            return true;

        // Windows does not shorten a file that another connection has mapped into memory (mmap_size), and SQLite carries on
        // without: what VACUUM cut off stays readable behind the end of the database. Grow over it with zeros and give the
        // pages back to the database as free ones.
        const int chunk = 1 << 20;
        await using (var command = connection.CreateCommand())
        {
            command.CommandTimeout = 0;
            command.CommandText = string.Create(CultureInfo.InvariantCulture, $"""
                BEGIN IMMEDIATE;
                CREATE TABLE fluxindex_unused_tail (zeros BLOB);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i <= {tail / chunk})
                    INSERT INTO fluxindex_unused_tail SELECT zeroblob({chunk}) FROM n;
                DROP TABLE fluxindex_unused_tail;
                COMMIT;
                """);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return await TruncateLogAsync(connection, cancellationToken).ConfigureAwait(false)
            && await ReadUnusedTailAsync(connection, cancellationToken).ConfigureAwait(false) <= 0;
    }

    private static async Task<bool> TruncateLogAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 0;
    }

    /// <summary>Bytes of the file behind the last page of the database; 0 or less when there are none.</summary>
    private static async Task<long> ReadUnusedTailAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT file, (SELECT page_count FROM pragma_page_count) * (SELECT page_size FROM pragma_page_size) FROM pragma_database_list WHERE name = 'main'";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var file = await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false) ? "" : reader.GetString(0);
        return file.Length == 0 ? 0 : new FileInfo(file).Length - reader.GetInt64(1); // no file: in memory
    }
}
