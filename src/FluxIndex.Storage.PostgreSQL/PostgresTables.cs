using Microsoft.EntityFrameworkCore;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>Row removal that works for a role which may read and write rows but owns no table.</summary>
internal static class PostgresTables
{
    /// <summary>
    /// Empties <paramref name="tables"/> in one transaction: TRUNCATE where the role may, DELETE otherwise. The names come from
    /// this package, never from input.
    /// </summary>
    public static async Task EmptyAsync(DbContext context, CancellationToken cancellationToken, params string[] tables)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        foreach (var table in tables)
        {
            var quoted = $"\"{table}\"";
            var mayTruncate = await context.Database
                .SqlQuery<bool>($"SELECT has_table_privilege({quoted}, 'TRUNCATE') AS \"Value\"")
                .SingleAsync(cancellationToken);
            var sql = (mayTruncate ? "TRUNCATE TABLE " : "DELETE FROM ") + quoted;
            await context.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
