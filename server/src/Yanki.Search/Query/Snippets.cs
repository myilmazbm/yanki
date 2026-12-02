using Yanki.Core.Search;
using Yanki.Search.Analysis;

namespace Yanki.Search.Query;

/// <summary>
/// The snippet and highlight ranges of a hit (T10; docs/protocol.md "Arama": a fragment of the indexed raw body, at
/// most <see cref="QueryPolicy.SnippetLength"/> UTF-16 units, highlights as ascending, non-overlapping [start, end)
/// ranges inside it). The body is analyzed once more with the index's own chain, so a highlighted word is exactly a
/// word that matched: its exact form, its stem or, in a result of the typo class only, a typo-tolerant alternative of a
/// query token (a quoted single word: its exact form only; P20 (hc) (2): an exact "4712" hit does not mark "471"). A body of at most 200 units is the snippet whole; a longer one is cut to a 200-unit window that
/// starts 40 units before the first highlight (at the start when there is none), earlier when the body ends within the
/// window, and never splits a surrogate pair (K9 box).
/// </summary>
internal static class Snippets
{
    private const int Lead = 40;

    /// <summary>
    /// Builds the snippet of <paramref name="body"/> for <paramref name="query"/>; <paramref name="matchClass"/> is the
    /// result's <see cref="MatchClass"/>, and only a <see cref="MatchClass.Typo"/> result marks the typo alternatives.
    /// </summary>
    public static (string Snippet, IReadOnlyList<SearchHighlight> Highlights) Build(string body, CompiledQuery query, int matchClass, int maxLength)
    {
        bool typo = matchClass == MatchClass.Typo;
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var stems = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < query.Text.Clauses.Count; i++)
        {
            QueryClause clause = query.Text.Clauses[i];
            foreach (QueryToken token in clause.Tokens)
            {
                exact.Add(token.Exact);
                if (!clause.Quoted || clause.IsPhrase)
                {
                    stems.Add(token.Stem); // A quoted single word matched in its exact form only.
                }
            }

            if (typo)
            {
                stems.UnionWith(query.TypoAlternatives(i));
            }
        }

        var ranges = new List<(int Start, int End)>();
        if (exact.Count > 0)
        {
            foreach (AnalyzedToken token in TextAnalysis.Tokens(body))
            {
                if (exact.Contains(token.Text) || stems.Contains(TextStemmer.Stem(token.Text)))
                {
                    ranges.Add((token.Start, token.End));
                }
            }
        }

        int start = 0;
        int end = body.Length;
        if (body.Length > maxLength)
        {
            start = ranges.Count == 0 ? 0 : Math.Max(0, ranges[0].Start - Lead);
            end = Math.Min(body.Length, start + maxLength);
            start = Math.Max(0, end - maxLength);
            if (start > 0 && char.IsLowSurrogate(body[start]))
            {
                start++;
            }

            if (end < body.Length && char.IsHighSurrogate(body[end - 1]))
            {
                end--;
            }
        }

        var highlights = new List<SearchHighlight>();
        int last = 0;
        foreach ((int s, int e) in ranges)
        {
            int hs = Math.Max(s, start) - start;
            int he = Math.Min(e, end) - start;
            if (he <= hs || hs < last)
            {
                continue;
            }

            highlights.Add(new SearchHighlight(hs, he));
            last = he;
        }

        return (body[start..end], highlights);
    }
}
