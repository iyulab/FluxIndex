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
    /// <summary>pgvector's own default: the scan stops at <c>hnsw.ef_search</c> candidates, so a metadata-filtered search can return fewer rows than exist.</summary>
    Off,

    /// <summary>Keeps scanning until the limit is met; rows may arrive slightly out of order, and the search puts them in order afterwards.</summary>
    RelaxedOrder,

    /// <summary>Keeps scanning until the limit is met and keeps the rows in exact distance order.</summary>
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
    private static readonly ConcurrentDictionary<string, bool> IterativeScanSupport = new(StringComparer.Ordinal);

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

        var wantsIterative = options.HnswIterativeScan != HnswIterativeScan.Off || options.HnswMaxScanTuples is not null;
        if (!wantsIterative || !await SupportsIterativeScanAsync(context, logger, cancellationToken))
        {
            return settings;
        }

        if (options.HnswIterativeScan != HnswIterativeScan.Off)
        {
            settings.Add(("hnsw.iterative_scan", options.HnswIterativeScan == HnswIterativeScan.StrictOrder ? "strict_order" : "relaxed_order"));
        }

        if (options.HnswMaxScanTuples is { } maxScanTuples)
        {
            settings.Add(("hnsw.max_scan_tuples", maxScanTuples.ToString(CultureInfo.InvariantCulture)));
        }

        return settings;
    }

    private static async Task<bool> SupportsIterativeScanAsync(DbContext context, ILogger? logger, CancellationToken cancellationToken)
    {
        var key = context.Database.GetConnectionString() ?? string.Empty;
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
        IterativeScanSupport[key] = supported;
        if (!supported && logger is not null)
        {
            LogIterativeScanUnavailable(logger, installed ?? "none");
        }

        return supported;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "pgvector {Version} is installed; iterative HNSW scans need 0.8.0, so a metadata-filtered vector search can return fewer rows than topK while more match. Upgrade pgvector, or set PostgreSQLOptions.HnswIterativeScan to Off to silence this.")]
    private static partial void LogIterativeScanUnavailable(ILogger logger, string version);
}
