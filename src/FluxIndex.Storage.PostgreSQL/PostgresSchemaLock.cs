using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// Serializes FluxIndex schema creation within one database. Every statement is "if not exists", but PostgreSQL does not
/// make concurrent DDL on the same catalogue safe: two sessions creating the same relation, type or extension at once
/// fail with a unique violation on the catalogue (23505), a duplicate relation (42P07) or a deadlock (40P01). Several
/// processes or workers starting against a fresh database at the same moment hit exactly that, so each FluxIndex
/// component holds this session-level advisory lock around its DDL — the usual way migration tools serialize.
/// </summary>
/// <remarks>
/// <para>
/// The lock is held on the connection the DDL runs on, so creating the schema takes one pooled connection per caller. A
/// second one for the lock starved a small pool: callers waiting their turn filled it, and the one holding the lock could
/// not open the connection its statements needed. A closed connection is opened first and stays open for the whole block;
/// EF neither reopens nor closes a connection it did not open.
/// </para>
/// <para>
/// One key for every FluxIndex component: the vector store, the keyword index, the graph and the cache all create
/// relations in the same catalogue, and a single key cannot deadlock against itself. Advisory locks are per database,
/// so stores in different databases do not wait on each other. The lock is held only while schema is created or
/// checked, never during normal reads and writes.
/// </para>
/// <para>
/// The block must run its statements on that connection and leave it open: the lock belongs to the session. PostgreSQL
/// lets a session take the lock again, so a nested <c>Run</c> on the same connection is harmless, while one on another
/// connection would wait on its own caller forever.
/// </para>
/// </remarks>
internal static class PostgresSchemaLock
{
    /// <summary>The advisory lock key (an arbitrary constant: the ASCII of "FluxIdx\0").</summary>
    internal const long Key = 0x466C7578_49647800;

    private static readonly string LockSql = FormattableString.Invariant($"SELECT pg_advisory_lock({Key})");
    private const string RollbackSql = "ROLLBACK";
    private static readonly string UnlockSql = FormattableString.Invariant($"SELECT pg_advisory_unlock({Key})");

    /// <summary>Runs <paramref name="action"/> while <paramref name="connection"/> holds the lock in its database.</summary>
    public static void Run(DbConnection connection, Action action)
    {
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
            connection.Open();
        try
        {
            try
            {
                Execute(connection, LockSql);
                action();
            }
            finally
            {
                try
                {
                    Execute(connection, UnlockSql);
                }
                catch (Exception ex) when (ex is DbException or InvalidOperationException)
                {
                    UnlockAfterFailure(connection);
                }
            }
        }
        finally
        {
            if (openedHere)
                connection.Close();
        }
    }

    /// <summary>Runs <paramref name="action"/> while <paramref name="connection"/> holds the lock in its database.</summary>
    public static async Task RunAsync(DbConnection connection, Func<Task> action, CancellationToken cancellationToken)
    {
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await ExecuteAsync(connection, LockSql, cancellationToken).ConfigureAwait(false);
                await action().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    // Not the caller's token: an unlock skipped on cancellation would leave the lock on a pooled
                    // connection. Unlocking what a cancelled wait never took is only a warning on the server.
                    await ExecuteAsync(connection, UnlockSql, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DbException or InvalidOperationException)
                {
                    await UnlockAfterFailureAsync(connection).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (openedHere)
                await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    // The unlock is refused when the block failed inside the caller's transaction, and a pooled session would keep the lock.
    // That transaction can only be rolled back, so this does it and unlocks. Where this fails too the connection is broken,
    // and the server released the lock with the session. The block's own exception is the one the caller sees.
    private static void UnlockAfterFailure(DbConnection connection)
    {
        try
        {
            Execute(connection, RollbackSql);
            Execute(connection, UnlockSql);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // Nothing is left to release.
        }
    }

    private static async Task UnlockAfterFailureAsync(DbConnection connection)
    {
        try
        {
            await ExecuteAsync(connection, RollbackSql, CancellationToken.None).ConfigureAwait(false);
            await ExecuteAsync(connection, UnlockSql, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // Nothing is left to release.
        }
    }

    private static void Execute(DbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
