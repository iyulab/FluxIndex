using FluxIndex.Core.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Data.Common;

namespace FluxIndex.Storage.Shared;

/// <summary>
/// The codebooks a quantized store keeps beside its copies, in a table of its own: one row per training. The last one saved
/// is the one a restarted app loads.
/// </summary>
internal static class QuantizerCodebooks
{
    internal const string Table = "fluxindex_quantizer_codebooks";

    internal static string CreateTableSql(string binaryType) =>
        $"CREATE TABLE IF NOT EXISTS {Table} (codebook_id text PRIMARY KEY, codebook {binaryType} NOT NULL, saved_at bigint NOT NULL)";

    /// <summary>
    /// Loads the last saved codebook into an untrained <paramref name="quantizer"/>; returns whether the quantizer can be used.
    /// </summary>
    internal static async Task<bool> LoadAsync(DbContext context, IVectorQuantizer quantizer, CancellationToken cancellationToken)
    {
        if (quantizer is not ICodebookQuantizer learned || quantizer.IsTrained)
            return true;

        await using var command = await CommandAsync(
            context, $"SELECT codebook FROM {Table} ORDER BY saved_at DESC LIMIT 1", cancellationToken);
        return await command.ExecuteScalarAsync(cancellationToken) is byte[] codebook && learned.TryLoadCodebook(codebook);
    }

    /// <summary>Keeps the codebook of a trained <paramref name="quantizer"/>, unless the store has it already.</summary>
    internal static async Task SaveAsync(DbContext context, IVectorQuantizer quantizer, CancellationToken cancellationToken)
    {
        if (quantizer is not ICodebookQuantizer learned || learned.ExportCodebook() is not { } codebook)
            return;

        // Looked up first: a codebook is about a kilobyte per dimension, too much to send with every write.
        await using (var exists = await CommandAsync(context, $"SELECT 1 FROM {Table} WHERE codebook_id = @id", cancellationToken, ("@id", codebook.Id)))
        {
            if (await exists.ExecuteScalarAsync(cancellationToken) is not null)
                return;
        }

        await using var insert = await CommandAsync(
            context,
            $"INSERT INTO {Table} (codebook_id, codebook, saved_at) VALUES (@id, @codebook, @at) ON CONFLICT (codebook_id) DO NOTHING",
            cancellationToken,
            ("@id", codebook.Id), ("@codebook", codebook.Data), ("@at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The copies a query can be compared with: those made with the codebook the query was.</summary>
    internal static bool SameCodebook(QuantizedVector query, QuantizedVector stored) =>
        string.Equals(query.Metadata?.CodebookId, stored.Metadata?.CodebookId, StringComparison.Ordinal);

    // The context closes the connection when it is disposed.
    private static async Task<DbCommand> CommandAsync(
        DbContext context, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await context.Database.OpenConnectionAsync(cancellationToken);

        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command;
    }
}
