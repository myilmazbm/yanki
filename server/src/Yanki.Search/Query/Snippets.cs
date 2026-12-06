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
/// window, and never splits a surrogate pair (K9 box). An attachment's name (M4, m4-search-files) is marked by the same
/// rule, whole (a name is at most 100 units), in every one of its indexed forms (<see cref="NameForms"/>), the ranges
/// merged.
/// </summary>
internal static class Snippets
{
    private const int Lead = 40;

    /// <summary>
    /// Builds the snippet of <paramref name="body"/> for <paramref name="query"/>; <paramref name="matchClass"/> is the
    /// result's <see cref="MatchClass"/>, and only a <see cref="MatchClass.Typo"/> result marks the typo alternatives.
    /// </summary>
    public static (string Snippet, IReadOnlyList<SearchHighlight> Highlights) Build(string body, CompiledQuery query, int matchClass, int maxLength) =>
        Build(body, new HighlightTerms(query, matchClass), maxLength);

    /// <summary>Builds the snippet of <paramref name="body"/> for the words of <paramref name="terms"/>.</summary>
    public static (string Snippet, IReadOnlyList<SearchHighlight> Highlights) Build(string body, HighlightTerms terms, int maxLength)
    {
        List<(int Start, int End)> ranges = Ranges(body, terms);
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

    /// <summary>
    /// The ranges of <paramref name="name"/> (an attachment's name, whole) whose words match <paramref name="terms"/>, in
    /// UTF-16 units of the name: the tokens of every indexed form (<see cref="NameForms.Of(string)"/>, each token with its offsets
    /// in the name). The forms overlap (a joined token contains the cut words inside it), so the ranges are merged into
    /// ascending ranges that neither overlap nor touch.
    /// </summary>
    public static SearchHighlight[] NameHighlights(string name, HighlightTerms terms)
    {
        if (terms.Exact.Count == 0)
        {
            return [];
        }

        var ranges = new List<(int Start, int End)>();
        foreach (NameForm form in NameForms.Of(name))
        {
            foreach (AnalyzedToken token in form.Tokens)
            {
                if (terms.Exact.Contains(token.Text) || terms.Stems.Contains(TextStemmer.Stem(token.Text)))
                {
                    ranges.Add((token.Start, token.End));
                }
            }
        }

        ranges.Sort();
        var highlights = new List<SearchHighlight>(ranges.Count);
        foreach ((int start, int end) in ranges)
        {
            if (highlights.Count > 0 && start <= highlights[^1].End)
            {
                SearchHighlight last = highlights[^1];
                highlights[^1] = new SearchHighlight(last.Start, Math.Max(last.End, end));
                continue;
            }

            highlights.Add(new SearchHighlight(start, end));
        }

        return [.. highlights];
    }

    /// <summary>The token ranges of <paramref name="text"/> that match, ascending (tokens never overlap).</summary>
    private static List<(int Start, int End)> Ranges(string text, HighlightTerms terms)
    {
        var ranges = new List<(int Start, int End)>();
        if (terms.Exact.Count > 0)
        {
            foreach (AnalyzedToken token in TextAnalysis.Tokens(text))
            {
                if (terms.Exact.Contains(token.Text) || terms.Stems.Contains(TextStemmer.Stem(token.Text)))
                {
                    ranges.Add((token.Start, token.End));
                }
            }
        }

        return ranges;
    }
}

/// <summary>
/// The words a hit marks (<see cref="Snippets"/>): every query token's exact form, its stem unless it is a quoted single
/// word, and in a result of the typo class the typo-tolerant alternatives. Made once per hit, used for its body and names.
/// </summary>
internal sealed class HighlightTerms
{
    public HighlightTerms(CompiledQuery query, int matchClass)
    {
        bool typo = matchClass == MatchClass.Typo;
        for (int i = 0; i < query.Text.Clauses.Count; i++)
        {
            QueryClause clause = query.Text.Clauses[i];
            foreach (QueryToken token in clause.Tokens)
            {
                Exact.Add(token.Exact);
                if (!clause.Quoted || clause.IsPhrase)
                {
                    Stems.Add(token.Stem); // A quoted single word matched in its exact form only.
                }
            }

            if (typo)
            {
                Stems.UnionWith(query.TypoAlternatives(i));
            }
        }
    }

    /// <summary>Exact forms.</summary>
    public HashSet<string> Exact { get; } = new(StringComparer.Ordinal);

    /// <summary>Stems (and typo alternatives).</summary>
    public HashSet<string> Stems { get; } = new(StringComparer.Ordinal);
}
