using System.Text;

namespace FluxIndex.Core.Application.Services.KeywordSearch;

/// <summary>Brings characters that read the same into one form, so that keyword search and the names of a graph compare what a reader sees.</summary>
internal static class MatchingText
{
    /// <summary>
    /// Whether this process can compose text. Under <c>InvariantGlobalization</c> (the default of some container images) the
    /// runtime returns text as it came, without an error.
    /// </summary>
    internal static bool Composes { get; } = "\u1100\u1161".Normalize(NormalizationForm.FormKC) == "\uAC00";

    /// <summary>
    /// <paramref name="text"/> in Unicode normalization form KC, lower-cased: a decomposed Hangul syllable or accented letter is
    /// composed, and a full-width letter, digit or sign becomes its usual form. Half a surrogate pair, which text cut in the
    /// middle can hold and which cannot be normalized, becomes U+FFFD.
    /// </summary>
    internal static string Fold(string text) => WellFormed(text).Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    /// <summary>The form an entity's normalized name is stored and looked up in: <see cref="Fold"/>, without outer white space.</summary>
    internal static string FoldName(string name) => Fold(name).Trim();

    /// <summary>
    /// <paramref name="name"/> as <see cref="FoldName"/> gives it and as graphs stored before names were folded to form KC hold it
    /// (lower-cased only), without repeats.
    /// </summary>
    internal static string[] StoredNames(string name)
    {
        var folded = FoldName(name);
        var lowered = name.ToLowerInvariant().Trim();
        return string.Equals(folded, lowered, StringComparison.Ordinal) ? [folded] : [folded, lowered];
    }

    private static string WellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
                continue;
            if (i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1]))
            {
                i++;
                continue;
            }

            // EnumerateRunes gives U+FFFD for every half.
            var repaired = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes())
                repaired.Append(rune);
            return repaired.ToString();
        }

        return text;
    }
}
