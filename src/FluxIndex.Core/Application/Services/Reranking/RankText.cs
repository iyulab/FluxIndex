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
        if (metadata is null || !metadata.TryGetValue(KeywordFieldOptions.HeadingPathKey, out var value)
            || value?.ToString() is not { Length: > 0 } path)
            return content;

        var missing = path
            .Split(PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(heading => !content.Contains(heading, StringComparison.OrdinalIgnoreCase));
        var headings = string.Join(PathSeparator, missing);
        return headings.Length == 0 ? content : $"{headings}\n\n{content}";
    }
}
