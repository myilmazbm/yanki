namespace Yanki.Core.Search;

/// <summary>
/// The query text rule (P10; docs/protocol.md "Arama (M3, T10)", "Sorgu metni"), written once for both sides of the
/// search seam: the api node (m3-search-query) checks <c>q</c> with it to answer <c>400</c>/<c>422</c>, and the index
/// (m3-search-index) reads <see cref="SearchIndexQuery.Text"/> with it to build its query, so a query the endpoint
/// accepted is never refused by the index for its terms. Terms are counted here, never by the index's analyzer (which
/// may split a term such as <c>foo-bar</c> further; that is matching, not counting). Pure; thread-safe.
/// </summary>
/// <remarks>
/// <para>The rule: leading and trailing Unicode whitespace is trimmed; more than <see cref="MaxLength"/> UTF-16 units
/// after that is <see cref="SearchQueryTextStatus.TooLong"/>. Text between double quotes (U+0022) is a phrase; an
/// unclosed quote closes at the end. Inside and outside phrases the text is split on Unicode whitespace
/// (<see cref="char.IsWhiteSpace(char)"/>); every non-empty part is a term. An empty phrase and an empty part count
/// for nothing. More than <see cref="MaxTerms"/> terms in all is <see cref="SearchQueryTextStatus.TooManyTerms"/>; no
/// term at all is <see cref="SearchQueryTextStatus.Empty"/>. Nothing else is interpreted: operators, wildcards and
/// field syntax stay in the terms as typed.</para>
/// <para>The client core does not count terms (its <c>parseSearchInput</c> only takes the filters out); the server's
/// answer is the rule.</para>
/// </remarks>
public static class SearchQueryText
{
    /// <summary>Most UTF-16 units of <c>q</c> after trimming.</summary>
    public const int MaxLength = 256;

    /// <summary>Most terms, phrases' terms included.</summary>
    public const int MaxTerms = 16;

    /// <summary>
    /// Parses <paramref name="text"/>. <paramref name="query"/> is set for <see cref="SearchQueryTextStatus.Ok"/> only.
    /// </summary>
    public static SearchQueryTextStatus TryParse(string? text, out ParsedSearchText? query)
    {
        query = null;
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length > MaxLength)
        {
            return SearchQueryTextStatus.TooLong;
        }

        var clauses = new List<SearchTextClause>();
        int terms = 0;
        int position = 0;
        while (position < trimmed.Length)
        {
            int quote = trimmed.IndexOf('"', position);
            int plainEnd = quote < 0 ? trimmed.Length : quote;
            foreach (string term in Split(trimmed, position, plainEnd))
            {
                clauses.Add(new SearchTextClause([term], IsPhrase: false));
                terms++;
            }

            if (quote < 0)
            {
                break;
            }

            int close = trimmed.IndexOf('"', quote + 1);
            int phraseEnd = close < 0 ? trimmed.Length : close;
            List<string> phrase = Split(trimmed, quote + 1, phraseEnd);
            if (phrase.Count > 0)
            {
                clauses.Add(new SearchTextClause(phrase, IsPhrase: true));
                terms += phrase.Count;
            }

            position = phraseEnd + 1;
        }

        if (terms > MaxTerms)
        {
            return SearchQueryTextStatus.TooManyTerms;
        }

        if (terms == 0)
        {
            return SearchQueryTextStatus.Empty;
        }

        query = new ParsedSearchText(clauses, terms);
        return SearchQueryTextStatus.Ok;
    }

    private static List<string> Split(string text, int start, int end)
    {
        var parts = new List<string>();
        int i = start;
        while (i < end)
        {
            while (i < end && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            int partStart = i;
            while (i < end && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i > partStart)
            {
                parts.Add(text[partStart..i]);
            }
        }

        return parts;
    }
}

/// <summary>Outcome of <see cref="SearchQueryText.TryParse"/>.</summary>
public enum SearchQueryTextStatus
{
    /// <summary>One or more terms within the bounds.</summary>
    Ok = 0,

    /// <summary>No term (empty, only whitespace or empty quotes): <c>q</c> counts as empty (<c>400</c> without a filter).</summary>
    Empty = 1,

    /// <summary>More than <see cref="SearchQueryText.MaxLength"/> units after trimming (<c>422 limit_exceeded</c>).</summary>
    TooLong = 2,

    /// <summary>More than <see cref="SearchQueryText.MaxTerms"/> terms (<c>422 limit_exceeded</c>).</summary>
    TooManyTerms = 3,
}

/// <summary>A parsed query text: its clauses in the order typed.</summary>
/// <param name="Clauses">Plain terms (one term each) and phrases (their terms in order, matched adjacent).</param>
/// <param name="TermCount">All terms, phrases' included; 1 to <see cref="SearchQueryText.MaxTerms"/>.</param>
public sealed record ParsedSearchText(IReadOnlyList<SearchTextClause> Clauses, int TermCount)
{
    /// <summary>Never the text.</summary>
    public override string ToString() => $"ParsedSearchText {{ Clauses = {Clauses.Count}, Terms = {TermCount} }}";
}

/// <summary>One clause of the query text.</summary>
/// <param name="Terms">One term for a plain term; one or more for a phrase.</param>
/// <param name="IsPhrase">Written between double quotes.</param>
public sealed record SearchTextClause(IReadOnlyList<string> Terms, bool IsPhrase)
{
    /// <summary>Never the text.</summary>
    public override string ToString() => $"SearchTextClause {{ Terms = {Terms.Count}, IsPhrase = {IsPhrase} }}";
}
