using Yanki.Core.Search;
using Yanki.Search.Analysis;

namespace Yanki.Search.Query;

/// <summary>
/// The snippet and highlight ranges of a hit (T10; docs/protocol.md "Arama": a fragment of the indexed raw body, at
/// most <see cref="QueryPolicy.SnippetLength"/> UTF-16 units, highlights as ascending, non-overlapping [start, end)
/// ranges inside it). The body is analyzed once more with the index's own chain, so a highlighted word is exactly a
/// word that matched: its exact form, its stem or a typo-tolerant alternative of a query token. The window opens a
/// little before the first highlight and never splits a surrogate pair.
/// </summary>
internal static class Snippets
{
    private const int Lead = 40;

    /// <summary>Builds the snippet of <paramref name="body"/> for <paramref name="query"/>.</summary>
    public static (string Snippet, IReadOnlyList<SearchHighlight> Highlights) Build(string body, CompiledQuery query, int maxLength)
    {
        var exact = new HashSet<string>(StringComparer.Ordinal);
        var stems = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < query.Text.Clauses.Count; i++)
        {
            foreach (QueryToken token in query.Text.Clauses[i].Tokens)
            {
                exact.Add(token.Exact);
                stems.Add(token.Stem);
            }

            stems.UnionWith(query.TypoAlternatives(i));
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
