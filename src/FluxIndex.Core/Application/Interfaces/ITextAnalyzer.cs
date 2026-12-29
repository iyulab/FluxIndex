namespace FluxIndex.Core.Application.Interfaces;

/// <summary>
/// Turns text into the terms the keyword (BM25) index stores and queries.
/// </summary>
/// <remarks>
/// <para>
/// One analyzer owns tokenization, stop-word policy and minimum token length <em>together</em>:
/// the three are coupled, and swapping only the tokenizer while an English stop-word list and a
/// "two characters or more" rule stay in place silently drops single-syllable tokens in a language
/// that has them. The keyword index uses the same analyzer instance on the index path and on the
/// query path, so a consumer cannot end up with two sides that disagree.
/// </para>
/// <para>
/// Register one in the container (<c>services.AddSingleton&lt;ITextAnalyzer&gt;(…)</c>) and the
/// relational keyword backends pick it up; leave it out and <see cref="Services.KeywordSearch.CjkBigramTextAnalyzer"/>
/// applies. The index records the <see cref="Identity"/> it was built with; opened with an analyzer of
/// another identity, it re-tokenizes its stored chunks once, so stored terms and query terms always
/// come from the same analyzer.
/// </para>
/// </remarks>
public interface ITextAnalyzer
{
    /// <summary>
    /// A stable name for the terms this analyzer produces — for example <c>"fluxindex.cjk-bigram/2"</c>.
    /// The keyword index stores it and rebuilds its terms when it is opened with a different one, so
    /// change it whenever the analyzer would turn the same text into different terms (another
    /// configuration, stop-word list or tokenizer version), and keep it otherwise. Must not be empty.
    /// </summary>
    string Identity { get; }

    /// <summary>
    /// Produces the terms for <paramref name="text"/>, already normalized to the form the index
    /// stores (the default lower-cases). Returns nothing for null, empty or whitespace input.
    /// </summary>
    IEnumerable<string> Tokenize(string text);

    /// <summary>
    /// Produces the terms of a search question, each with how much its match counts. The terms have to be those
    /// <see cref="Tokenize"/> gives for the same text; only the weights are this method's own, so changing them needs no new
    /// <see cref="Identity"/> and no new index. By default every term counts 1. An analyzer that wraps another one passes the
    /// call on, or the weights of the inner one are lost.
    /// </summary>
    IEnumerable<QueryTerm> AnalyzeQuery(string query) => Tokenize(query).Select(term => new QueryTerm(term));
}

/// <summary>A term of a search question.</summary>
/// <param name="Term">The term as the index stores it.</param>
/// <param name="Weight">What the term's BM25 score is multiplied by; 1 leaves it as it is. Must be positive and finite.</param>
public readonly record struct QueryTerm(string Term, double Weight = 1.0);
