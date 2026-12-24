using FluxIndex.Core.Application.Interfaces;

namespace FluxIndex.Core.Application.Services.Base;

/// <summary>
/// A metadata filter with its match alternatives already expanded and normalized, so matching many
/// rows against one filter costs one lookup per row instead of re-expanding the filter every time.
/// </summary>
/// <remarks>
/// <para>
/// Match semantics are exactly <see cref="VectorStoreBase.MatchesMetadataFilter"/>'s — keys
/// AND-combine, a collection-valued entry matches when the metadata value equals ANY of its
/// elements, a collection-valued metadata value matches when ANY of its elements does — because this type composes the same
/// <see cref="VectorStoreBase.ExpandFilterValue"/> and
/// <see cref="VectorStoreBase.NormalizeFilterValue"/> rather than restating them.
/// </para>
/// <para>
/// Why it exists: a store that cannot push a filter into its query walks candidate rows and matches
/// in memory. Expanding a filter per row makes a vault-wide scope quadratic in allowed values — a
/// scope of 100 documents over 6,000 rows was 600,000 normalizations for one search. Compiling once
/// makes that 6,000 set lookups.
/// </para>
/// <para>
/// Compiling validates: an unsupported filter value throws here rather than on the first row, so a
/// malformed filter fails the search even when no row reaches the match.
/// </para>
/// </remarks>
public sealed class MetadataFilterMatcher
{
    private readonly (string Key, HashSet<string> Alternatives, bool AllowsNull)[] _entries;

    private MetadataFilterMatcher((string, HashSet<string>, bool)[] entries) => _entries = entries;

    /// <summary>
    /// An empty filter, which every row matches. Returned by <see cref="Compile"/> for a null or
    /// empty filter dictionary so callers need no null branch of their own.
    /// </summary>
    public static MetadataFilterMatcher MatchAll { get; } = new([]);

    /// <summary>True when this matcher constrains nothing, so walking rows to apply it is wasted work.</summary>
    public bool IsMatchAll => _entries.Length == 0;

    /// <summary>
    /// The document ids a match must have, when the filter holds a <see cref="FilterKeys.DocumentId"/> entry that does
    /// not admit a missing id; otherwise null. Every matching row's document id is in this set, so a store that can look
    /// rows up by document id can resolve the scope first and match only those rows — the cost then follows the scope,
    /// not the store. The other entries still have to be matched with <see cref="Matches"/>.
    /// </summary>
    public IReadOnlyCollection<string>? DocumentIds
    {
        get
        {
            foreach (var (key, alternatives, allowsNull) in _entries)
            {
                if (!allowsNull && string.Equals(key, FilterKeys.DocumentId, StringComparison.Ordinal))
                    return alternatives;
            }

            return null;
        }
    }

    /// <summary>
    /// For each filter entry that does not admit a missing value, its key and the normalized values it accepts. A matching row
    /// holds one of them under every key listed (<see cref="FilterKeys.DocumentId"/> means the row's document id), so a store
    /// that can look rows up by one key can resolve that scope first and match only those rows with <see cref="Matches"/>.
    /// </summary>
    public IEnumerable<(string Key, IReadOnlyCollection<string> Values)> RequiredValues =>
        from entry in _entries
        where !entry.AllowsNull
        select (entry.Key, (IReadOnlyCollection<string>)entry.Alternatives);

    /// <summary>
    /// Expands and normalizes <paramref name="filters"/> once. Throws the same exceptions
    /// <see cref="VectorStoreBase.ExpandFilterValue"/> throws for an unsupported or empty value.
    /// </summary>
    public static MetadataFilterMatcher Compile(IReadOnlyDictionary<string, object>? filters)
    {
        if (filters is not { Count: > 0 })
            return MatchAll;

        var entries = new (string, HashSet<string>, bool)[filters.Count];
        var i = 0;
        foreach (var (key, value) in filters)
        {
            var alternatives = new HashSet<string>(StringComparer.Ordinal);
            var allowsNull = false;
            foreach (var alternative in VectorStoreBase.ExpandFilterValue(key, value))
            {
                // A null alternative cannot live in the set (and a null metadata value normalizes to
                // null), so it is carried as its own flag rather than silently dropped.
                if (alternative is null)
                    allowsNull = true;
                else
                    alternatives.Add(alternative);
            }

            entries[i++] = (key, alternatives, allowsNull);
        }

        return new MetadataFilterMatcher(entries);
    }

    /// <summary>
    /// Returns true if a chunk with <paramref name="documentId"/> and <paramref name="metadata"/>
    /// satisfies every entry of the compiled filter. An entry under
    /// <see cref="FilterKeys.DocumentId"/> matches <paramref name="documentId"/>; every other entry
    /// matches a metadata value. Null metadata fails any metadata entry.
    /// </summary>
    /// <remarks>
    /// The document id is a parameter rather than something read from the metadata so no store can
    /// answer a document scope from a metadata copy that a chunk may or may not carry.
    /// </remarks>
    public bool Matches(string? documentId, IReadOnlyDictionary<string, object>? metadata)
    {
        foreach (var (key, alternatives, allowsNull) in _entries)
        {
            if (string.Equals(key, FilterKeys.DocumentId, StringComparison.Ordinal))
            {
                if (!Accepts(string.IsNullOrEmpty(documentId) ? null : documentId))
                    return false;
                continue;
            }

            if (metadata is null || !metadata.TryGetValue(key, out var metaValue))
                return false;

            var matched = VectorStoreBase.MetadataElements(metaValue) is { } elements
                ? elements.Any(element => Accepts(VectorStoreBase.NormalizeFilterValue(element)))
                : Accepts(VectorStoreBase.NormalizeFilterValue(metaValue));
            if (!matched)
                return false;

            bool Accepts(string? normalized) => normalized is null ? allowsNull : alternatives.Contains(normalized);
        }

        return true;
    }
}
