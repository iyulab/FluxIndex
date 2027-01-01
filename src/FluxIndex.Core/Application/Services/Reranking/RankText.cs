using FluxIndex.Core.Application.Services.KeywordSearch;

namespace FluxIndex.Core.Application.Services.Reranking;

/// <summary>
/// The text a reranker scores for a chunk: the headings the chunk sits under, then the chunk.
/// </summary>
/// <remarks>
/// Chunking leaves a document's title and dates in its first chunk, so the later chunks of documents of one shape (a report
/// for each week) read alike and a reranker that sees only the chunk cannot tell them apart.
/// <see cref="Base.RerankerBase"/> uses this text; an <see cref="Interfaces.IReranker"/> of your own can call it too.
/// </remarks>
public static class RankText
{
    private const string PathSeparator = " > ";

    /// <summary>
    /// Puts the headings from <see cref="KeywordFieldOptions.HeadingPathKey"/> in <paramref name="metadata"/> before
    /// <paramref name="content"/>, those the content already holds left out. Returns the content itself when none remain.
    /// </summary>
    public static string Compose(string content, IReadOnlyDictionary<string, object>? metadata)
    {
        ArgumentNullException.ThrowIfNull(content);
        return metadata is null ? content : Prepend(Headings(metadata), content);
    }

    /// <summary>The headings of the path in <paramref name="metadata"/>, outermost first; empty when there is none.</summary>
    internal static string[] Headings(IReadOnlyDictionary<string, object> metadata) =>
        metadata.TryGetValue(KeywordFieldOptions.HeadingPathKey, out var value) && value?.ToString() is { Length: > 0 } path
            ? path.Split(PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

    /// <summary>Puts the headings <paramref name="content"/> does not hold before it.</summary>
    internal static string Prepend(IEnumerable<string> headings, string content)
    {
        var missing = string.Join(PathSeparator, headings.Where(h => !content.Contains(h, StringComparison.OrdinalIgnoreCase)));
        return missing.Length == 0 ? content : $"{missing}\n\n{content}";
    }
}
