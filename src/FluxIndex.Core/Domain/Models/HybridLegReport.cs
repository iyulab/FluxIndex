using System.Text.Json.Serialization;

namespace FluxIndex.Core.Domain.Models;

/// <summary>A leg of a hybrid search.</summary>
public enum HybridLeg
{
    /// <summary>The vector similarity search, including the query embedding it needs.</summary>
    Vector = 0,

    /// <summary>The keyword (BM25) search.</summary>
    Keyword = 1,

    /// <summary>The entity graph search (<see cref="HybridSearchOptions.GraphOptions"/>).</summary>
    Graph = 2,
}

/// <summary>What became of a leg.</summary>
public enum HybridLegStatus
{
    /// <summary>The leg ran to its end. A count of zero means it found nothing.</summary>
    Completed = 0,

    /// <summary>The leg threw; <see cref="HybridLegReport.Exception"/> says why.</summary>
    Failed = 1,

    /// <summary>The leg was not run because this service has none: a keyword-only context has no vector leg.</summary>
    NotAvailable = 2,

    /// <summary>
    /// The keyword leg found nothing because its index holds no document at all, so no query could have matched: an
    /// in-process index after a restart, documents indexed with keyword indexing off, or nothing indexed yet. The rows come
    /// from the other legs.
    /// </summary>
    IndexEmpty = 3,
}

/// <summary>What a hybrid search does when a leg fails (<see cref="HybridSearchOptions.LegFailure"/>).</summary>
public enum LegFailureMode
{
    /// <summary>Answer from the legs that are left and report the failure.</summary>
    Degrade = 0,

    /// <summary>Throw <see cref="HybridSearchLegException"/>.</summary>
    Throw = 1,
}

/// <summary>What one leg of a hybrid search did.</summary>
/// <param name="Leg">The leg.</param>
/// <param name="Status">Whether it completed, failed or was not there to run.</param>
/// <param name="Count">
/// The candidates it handed to the fusion, before the fused list is cut. A vector leg can fail and still have a count: its
/// search succeeded and the extra search for documents with a positive prior did not.
/// </param>
public sealed record HybridLegReport(HybridLeg Leg, HybridLegStatus Status, int Count)
{
    /// <summary>
    /// What a failed leg threw; null otherwise. Not serialized: an exception can name hosts and connection details.
    /// </summary>
    [JsonIgnore]
    public Exception? Exception { get; init; }

    /// <summary>
    /// Whether the leg's own search ran: it completed, or only an extra step after it failed. A count of zero does not say
    /// which, because a search can find nothing.
    /// </summary>
    internal bool Answered { get; init; } = Status == HybridLegStatus.Completed;
}

/// <summary>
/// A hybrid search could not be answered as asked: a leg failed under <see cref="LegFailureMode.Throw"/>, or no leg that
/// carries weight was left. The inner exception is the first failed leg's.
/// </summary>
public sealed class HybridSearchLegException : Exception
{
    /// <summary>Creates the exception from the reports of a search with at least one failed leg.</summary>
    public HybridSearchLegException(IReadOnlyList<HybridLegReport> legs)
        : base(Describe(legs), legs.FirstOrDefault(leg => leg.Exception is not null)?.Exception)
        => Legs = legs;

    /// <summary>What every leg of the search did.</summary>
    public IReadOnlyList<HybridLegReport> Legs { get; }

    private static string Describe(IReadOnlyList<HybridLegReport> legs)
    {
        ArgumentNullException.ThrowIfNull(legs);
        var failed = legs.Where(leg => leg.Status == HybridLegStatus.Failed)
            .Select(leg => $"{leg.Leg} ({leg.Exception?.GetType().Name}: {leg.Exception?.Message})");
        return $"Hybrid search failed in: {string.Join("; ", failed)}.";
    }
}
