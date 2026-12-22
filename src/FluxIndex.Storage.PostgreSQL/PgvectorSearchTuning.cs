using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FluxIndex.Storage.PostgreSQL;

/// <summary>
/// How an HNSW index scan continues when its candidate list runs out before the query's <c>LIMIT</c> is met. pgvector
/// 0.8.0 and later can keep scanning (an "iterative" scan); before it, a scan stops at <c>hnsw.ef_search</c> candidates
/// and everything after them is lost.
/// </summary>
public enum HnswIterativeScan
{
    /// <summary>No iterative scan: the scan stops at <c>hnsw.ef_search</c> candidates, so a metadata-filtered search can return
    /// fewer rows than exist. Set explicitly on pgvector 0.8.0 and later (pgvector 1.0.0 turns iterative scans on by default),
    /// so it means the same on every version.</summary>
    Off,

    /// <summary>Keeps scanning until the limit is met; rows may arrive slightly out of order, and the search puts them in order afterwards. The default.</summary>
    RelaxedOrder,

    /// <summary>
    /// Keeps scanning until the limit is met and returns rows in exact distance order - which pgvector does by dropping every
    /// row a later round finds nearer than one it already returned. Those rows are missing from the result, so a large
    /// <c>topK</c> loses near neighbours that <see cref="RelaxedOrder"/> returns.
    /// </summary>
    StrictOrder,
}

/// <summary>
/// Applies the pgvector search settings of <see cref="PostgreSQLOptions"/> to one search. The settings are set with
/// <c>set_config(..., true)</c> inside the search's own transaction, so they never outlive it on a pooled connection.
/// </summary>
internal static partial class PgvectorSearchTuning
{
    private static readonly Version IterativeScanSince = new(0, 8, 0);

    // Per database: whether the installed pgvector knows the iterative-scan settings (a setting it does not know is an error).
    private static readonly ConcurrentDictionary<string, (bool Supported, string? Installed)> IterativeScanSupport = new(StringComparer.Ordinal);

    // Per database: whether the "iterative scans unavailable" warning was already logged.
    private static readonly ConcurrentDictionary<string, bool> IterativeScanWarned = new(StringComparer.Ordinal);

    public static async Task<T> RunAsync<T>(
        DbContext context,
        PostgreSQLOptions options,
        ILogger? logger,
        Func<Task<T>> search,
        CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(context, options, logger, cancellationToken);
        if (settings.Count == 0)
        {
            return await search();
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        foreach (var (name, value) in settings)
        {
            await context.Database.ExecuteSqlAsync($"SELECT set_config({name}, {value}, true)", cancellationToken);
        }

        var result = await search();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>The settings to apply: what <paramref name="options"/> asks for, minus what the installed pgvector does not know.</summary>
    private static async Task<List<(string Name, string Value)>> SettingsAsync(
        DbContext context, PostgreSQLOptions options, ILogger? logger, CancellationToken cancellationToken)
    {
        var settings = new List<(string, string)>();
        if (options.HnswEfSearch is { } efSearch)
        {
            settings.Add(("hnsw.ef_search", efSearch.ToString(CultureInfo.InvariantCulture)));
        }

        // Off is set too, not left to the server: pgvector 1.0.0 turned iterative scans on by default, so leaving the
        // setting alone made Off mean "on" there.
        var (supported, installed) = await SupportsIterativeScanAsync(context, cancellationToken);
        if (!supported)
        {
            var wantsIterative = options.HnswIterativeScan != HnswIterativeScan.Off || options.HnswMaxScanTuples is not null;
            if (wantsIterative && logger is not null && IterativeScanWarned.TryAdd(ConnectionKey(context), true))
            {
                LogIterativeScanUnavailable(logger, installed ?? "none");
            }

            return settings;
        }

        settings.Add(("hnsw.iterative_scan", options.HnswIterativeScan switch
        {
            HnswIterativeScan.StrictOrder => "strict_order",
            HnswIterativeScan.RelaxedOrder => "relaxed_order",
            _ => "off",
        }));

        if (options.HnswMaxScanTuples is { } maxScanTuples)
        {
            settings.Add(("hnsw.max_scan_tuples", maxScanTuples.ToString(CultureInfo.InvariantCulture)));
        }

        return settings;
    }

    private static string ConnectionKey(DbContext context) => context.Database.GetConnectionString() ?? string.Empty;

    private static async Task<(bool Supported, string? Installed)> SupportsIterativeScanAsync(DbContext context, CancellationToken cancellationToken)
    {
        var key = ConnectionKey(context);
        if (IterativeScanSupport.TryGetValue(key, out var known))
        {
            return known;
        }

        var installed = await context.Database
            .SqlQuery<string>($"SELECT extversion AS \"Value\" FROM pg_extension WHERE extname = 'vector'")
            .FirstOrDefaultAsync(cancellationToken);
        var supported = installed is not null
            && Version.TryParse(installed, out var version)
            && version >= IterativeScanSince;
        IterativeScanSupport[key] = (supported, installed);
        return (supported, installed);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "pgvector {Version} is installed; iterative HNSW scans need 0.8.0, so a metadata-filtered vector search can return fewer rows than topK while more match. Upgrade pgvector, or set PostgreSQLOptions.HnswIterativeScan to Off to silence this.")]
    private static partial void LogIterativeScanUnavailable(ILogger logger, string version);
}
