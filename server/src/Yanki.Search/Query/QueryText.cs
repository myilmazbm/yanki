using Yanki.Core.Search;
using Yanki.Search.Analysis;

namespace Yanki.Search.Query;

/// <summary>
/// The text of a query as the index matches it. The terms come from <see cref="SearchQueryText.TryParse"/>, the one
/// implementation of P10's rule that the api node used to accept the query; the index never counts terms another way.
/// Each clause is then analyzed like a body: a plain term becomes one token, or a phrase of tokens when the analyzer
/// splits it (<c>foo-bar</c>); a quoted phrase becomes the tokens of all its terms, adjacent. A clause that analyzes to
/// nothing (only punctuation) is dropped; a text whose clauses are all dropped matches nothing.
/// </summary>
internal sealed class QueryText
{
    private QueryText(IReadOnlyList<QueryClause> clauses, bool matchesNothing)
    {
        Clauses = clauses;
        MatchesNothing = matchesNothing;
    }

    /// <summary>The clauses; every one must match (K9 box: several terms are searched together). Empty = no text.</summary>
    public IReadOnlyList<QueryClause> Clauses { get; }

    /// <summary>The text had terms but none of them has a token: nothing can match.</summary>
    public bool MatchesNothing { get; }

    /// <summary>No text (<see cref="SearchQueryTextStatus.Empty"/>): only the filters select.</summary>
    public bool IsEmpty => Clauses.Count == 0 && !MatchesNothing;

    /// <summary>Reads <paramref name="text"/>; null when the rule refuses it (the query is then invalid).</summary>
    public static QueryText? Parse(string? text)
    {
        SearchQueryTextStatus status = SearchQueryText.TryParse(text, out ParsedSearchText? parsed);
        if (status == SearchQueryTextStatus.Empty)
        {
            return new QueryText([], matchesNothing: false);
        }

        if (status != SearchQueryTextStatus.Ok || parsed is null)
        {
            return null;
        }

        var clauses = new List<QueryClause>(parsed.Clauses.Count);
        foreach (SearchTextClause clause in parsed.Clauses)
        {
            var tokens = new List<QueryToken>();
            foreach (string term in clause.Terms)
            {
                foreach (AnalyzedToken token in TextAnalysis.Tokens(term))
                {
                    tokens.Add(new QueryToken(token.Text, TextStemmer.Stem(token.Text)));
                }
            }

            if (tokens.Count > 0)
            {
                clauses.Add(new QueryClause(tokens, clause.IsPhrase));
            }
        }

        return new QueryText(clauses, matchesNothing: clauses.Count == 0);
    }
}

/// <summary>One clause: a single token, or a phrase whose tokens match at adjacent positions.</summary>
/// <param name="Tokens">The analyzed tokens.</param>
/// <param name="Quoted">
/// Written between double quotes, even when it is a single token: a quoted single word asks for that word, so it
/// matches its exact (folded) form only, never its stem or a typo-tolerant expansion (K9 box, P20 (x)). A quoted phrase
/// of several tokens matches them adjacent, exactly or by stem, like an unquoted one the analyzer splits.
/// </param>
internal sealed record QueryClause(IReadOnlyList<QueryToken> Tokens, bool Quoted)
{
    /// <summary>More than one token: matched by position.</summary>
    public bool IsPhrase => Tokens.Count > 1;
}

/// <summary>One query token: its exact form and its stem.</summary>
internal sealed record QueryToken(string Exact, string Stem);
