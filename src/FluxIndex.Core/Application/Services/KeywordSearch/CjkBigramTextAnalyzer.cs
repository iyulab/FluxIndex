using System.Text;
using FluxIndex.Core.Application.Interfaces;

namespace FluxIndex.Core.Application.Services.KeywordSearch;

/// <summary>
/// Dependency-free analyzer for text that mixes Latin script with Korean, Japanese or Chinese.
/// Latin tokens are handled exactly as <see cref="WordTextAnalyzer"/> does; a run of CJK
/// characters is emitted as overlapping character bigrams (a single character stands alone), so a
/// bare stem in the query matches its inflected forms in the index by their shared bigrams
/// (<c>규정</c> ⊂ <c>규정에</c>, <c>규정을</c>, <c>규정이</c>).
/// </summary>
/// <remarks>
/// This is the recall-first baseline that needs no morphological analyzer. It over-generates
/// (bigrams that cross a morpheme boundary are indexed too). In a question that counts one word several
/// times, so <see cref="AnalyzeQuery"/> weighs the bigrams of a word down. A consumer that wants linguistic
/// precision plugs in a real tokenizer through <see cref="ITextAnalyzer"/>. The keyword index's default since 0.93.0 (it was opt-in before).
/// Scans by Unicode scalar, not UTF-16 code unit, so a supplementary-plane ideograph is one
/// character and is never split into the halves of its surrogate pair. Text is brought to Unicode form KC first, so
/// decomposed Hangul and full-width letters give the terms of the usual form; the stored text is not changed.
/// </remarks>
public sealed class CjkBigramTextAnalyzer : ITextAnalyzer
{
    /// <summary>Shared instance; the analyzer holds no state.</summary>
    public static CjkBigramTextAnalyzer Instance { get; } = new();

    /// <inheritdoc />
    /// <remarks>
    /// Version 2 composes the text first (Unicode form KC). A process that cannot, under <c>InvariantGlobalization</c>, makes the
    /// terms of version 1 and says so.
    /// </remarks>
    public string Identity => MatchingText.Composes ? "fluxindex.cjk-bigram/2" : "fluxindex.cjk-bigram/1";

    /// <summary>Whether <paramref name="text"/> holds a Korean, Japanese or Chinese character.</summary>
    internal static bool ContainsCjk(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsCjk(rune))
                return true;
        }

        return false;
    }

    /// <summary>
    /// How much a name or number counts in a question that also holds Korean, Japanese or Chinese: a term with a digit, or a word of
    /// another script of three characters or more. One such term stands for the whole word, against several bigrams for every
    /// word around it.
    /// </summary>
    internal const double NameWeight = 3;

    // Shorter words of another script are as often a unit or an abbreviation as a name.
    private const int LeastNameLength = 3;

    /// <inheritdoc />
    public IEnumerable<string> Tokenize(string text) => SplitRuns(text).SelectMany(run => EmitRun(run.Scalars, run.IsCjk));

    /// <inheritdoc />
    /// <remarks>
    /// A run of n bigrams is one word's evidence seen n times over, so each counts 1/√n. In a question that holds such runs a
    /// name or number counts <see cref="NameWeight"/>: «A-1234가 뜨면 어떻게 하나요» has to find the passage with that number, and
    /// «Lovell은 어디에 쓰나요» the one with that name, not one that says «어떻게 하나요». A question in Latin script alone has no weights.
    /// </remarks>
    public IEnumerable<QueryTerm> AnalyzeQuery(string query)
    {
        var runs = SplitRuns(query).ToList();
        var mixed = runs.Exists(run => run.IsCjk);

        foreach (var (scalars, isCjk) in runs)
        {
            var terms = EmitRun(scalars, isCjk);
            var weight = isCjk ? 1 / Math.Sqrt(terms.Length)
                : mixed && (scalars.Count >= LeastNameLength || scalars.Exists(s => Rune.IsDigit(Rune.GetRuneAt(s, 0)))) ? NameWeight
                : 1;

            foreach (var term in terms)
                yield return new QueryTerm(term, weight);
        }
    }

    /// <summary>
    /// The maximal sequences of word scalars of one script class (CJK or not); a separator or a script change ends one.
    /// </summary>
    private static IEnumerable<(List<string> Scalars, bool IsCjk)> SplitRuns(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;

        var run = new List<string>();
        var runIsCjk = false;

        foreach (var rune in MatchingText.Fold(text).EnumerateRunes())
        {
            var isWord = Rune.IsLetterOrDigit(rune) || rune.Value == '_';
            var cjk = isWord && IsCjk(rune);
            if (run.Count > 0 && (!isWord || cjk != runIsCjk))
            {
                yield return (run, runIsCjk);
                run = [];
            }

            if (!isWord)
                continue;

            runIsCjk = cjk;
            run.Add(rune.ToString());
        }

        if (run.Count > 0)
            yield return (run, runIsCjk);
    }

    private static string[] EmitRun(List<string> run, bool cjk)
    {
        if (run.Count == 0)
            return [];

        if (!cjk)
        {
            var word = string.Concat(run);
            if (word.Length <= 1 || WordTextAnalyzer.StopWords.Contains(word))
                return [];
            return [word];
        }

        if (run.Count == 1)
            return [run[0]];

        var bigrams = new string[run.Count - 1];
        for (var i = 0; i < bigrams.Length; i++)
            bigrams[i] = run[i] + run[i + 1];
        return bigrams;
    }

    /// <summary>
    /// Hangul (syllables and jamo), CJK unified ideographs (base block, extension A, the
    /// compatibility block, and the supplementary-plane extensions B–I), Hiragana, Katakana.
    /// </summary>
    internal static bool IsCjk(Rune r) => r.Value switch
    {
        >= 0xAC00 and <= 0xD7A3 => true,     // Hangul syllables
        >= 0x1100 and <= 0x11FF => true,     // Hangul jamo
        >= 0x3130 and <= 0x318F => true,     // Hangul compatibility jamo
        >= 0x4E00 and <= 0x9FFF => true,     // CJK unified ideographs
        >= 0x3400 and <= 0x4DBF => true,     // CJK extension A
        >= 0xF900 and <= 0xFAFF => true,     // CJK compatibility ideographs
        >= 0x3040 and <= 0x309F => true,     // Hiragana
        >= 0x30A0 and <= 0x30FF => true,     // Katakana
        >= 0x20000 and <= 0x3134F => true,   // CJK extensions B–I (supplementary planes)
        _ => false,
    };
}
