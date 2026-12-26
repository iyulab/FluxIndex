using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Models;
using Microsoft.Extensions.Logging;

namespace FluxIndex.Core.Application.Services;

/// <summary>
/// Runs the legs of a hybrid search and judges their failures. Shared by every <see cref="IHybridSearchService"/> so that
/// <see cref="HybridSearchOptions.LegFailure"/> means the same whichever service is registered - the same reason
/// <see cref="HybridFusion"/> is shared.
/// </summary>
public static partial class HybridLegs
{
    /// <summary>
    /// How many candidates a leg fetches: <see cref="HybridSearchOptions.CandidateCount"/>, or more when the leg's own
    /// maximum or the number of results asked for is higher.
    /// </summary>
    internal static int CandidatesFor(HybridSearchOptions options, int legMaximum)
        => Math.Max(options.CandidateCount, Math.Max(legMaximum, options.MaxResults));

    /// <summary>
    /// Runs one leg. A failure becomes a report with no rows; an <see cref="ArgumentException"/> (the caller's error: a scoped
    /// query must not be answered without its scope) and a cancellation of <paramref name="cancellationToken"/> pass through.
    /// </summary>
    public static async Task<(IReadOnlyList<T> Rows, HybridLegReport Report)> RunAsync<T>(
        HybridLeg leg,
        Func<CancellationToken, Task<IReadOnlyList<T>>> search,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(logger);

        try
        {
            var rows = await search(cancellationToken).ConfigureAwait(false);
            return (rows, new HybridLegReport(leg, HybridLegStatus.Completed, rows.Count));
        }
        catch (Exception ex) when (ex is not ArgumentException
            && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            LogLegFailed(logger, ex, leg);
            return ([], new HybridLegReport(leg, HybridLegStatus.Failed, 0) { Exception = ex });
        }
    }

    /// <summary>
    /// Throws <see cref="HybridSearchLegException"/> when a leg failed and either <paramref name="mode"/> is
    /// <see cref="LegFailureMode.Throw"/> or the legs left cannot answer: none of those that carry weight in
    /// <paramref name="fusion"/> completed, or the fusion method keeps only rows both text legs found.
    /// </summary>
    public static void ThrowIfUnanswered(
        IReadOnlyList<HybridLegReport> legs,
        AppliedFusion fusion,
        LegFailureMode mode)
    {
        ArgumentNullException.ThrowIfNull(legs);
        ArgumentNullException.ThrowIfNull(fusion);

        if (!legs.Any(leg => leg.Status == HybridLegStatus.Failed))
            return;

        // A leg of weight zero contributes no score: with the vector leg down, a search weighted 1 / 0 has no answer in the
        // keyword rows. When no weight is positive the legs count alike.
        bool Weighs(HybridLegReport leg) => leg.Leg switch
        {
            HybridLeg.Vector => fusion.VectorWeight > 0,
            HybridLeg.Keyword => fusion.SparseWeight > 0,
            _ => fusion.GraphWeight > 0,
        };
        bool Unanswered()
        {
            // Product and HarmonicMean keep only rows both text legs found, whatever the weights: one of them down leaves nothing.
            if (!HybridFusion.AcceptsGraphLeg(fusion.Method))
                return legs.Any(leg => leg.Status == HybridLegStatus.Failed && !leg.Answered);

            var weighted = legs.Where(Weighs).ToList();
            return !(weighted.Count > 0 ? weighted : legs).Any(leg => leg.Answered);
        }

        if (mode == LegFailureMode.Throw || Unanswered())
            throw new HybridSearchLegException(legs);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Leg} leg of a hybrid search failed")]
    private static partial void LogLegFailed(ILogger logger, Exception exception, HybridLeg leg);
}
