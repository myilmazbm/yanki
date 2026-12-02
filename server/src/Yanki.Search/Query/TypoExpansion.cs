using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The typo-tolerant alternatives of a query (K9: tolerance only when results are few; P10: the server chooses it and
/// a term's expansion is bounded). Each single-token clause whose stem is long enough expands to the most frequent
/// stems of the index within one edit (two for long stems), with the same first letter; phrases and quoted words do not expand.
/// The bounds are <see cref="QueryPolicy"/>'s and are the K9 box's of docs/protocol.md. Decided (P20 (y)): candidates
/// and their frequency ranking come from the whole index, conversations the caller cannot read included, so that real
/// words win over other people's typos; every result still passes the authorization filter, so the choice reveals at
/// most which spellings exist somewhere, never a hit. They are recomputed from the current reader on every page of a
/// typo list, so the alternatives can change between pages.
/// </summary>
internal static class TypoExpansion
{
    /// <summary>
    /// The alternatives per clause; all empty when nothing expands. Checks <paramref name="work"/>'s cancellation per clause
    /// and per candidate term (at most 256 a clause). <paramref name="frequencies"/>, when given, receives each chosen
    /// alternative's index-wide document count.
    /// </summary>
    public static IReadOnlyList<string>[] Expand(IndexReader reader, CompiledQuery query, QueryPolicy policy, QueryWork work, IDictionary<string, long>? frequencies = null)
    {
        var result = new IReadOnlyList<string>[query.Text.Clauses.Count];
        Terms? terms = MultiFields.GetTerms(reader, IndexFields.Stem);
        for (int i = 0; i < result.Length; i++)
        {
            work.Check();
            QueryClause clause = query.Text.Clauses[i];
            string stem = clause.Tokens[0].Stem;
            result[i] = terms is null || clause.IsPhrase || clause.Quoted || stem.Length < policy.TypoMinLength
                ? []
                : Candidates(terms, stem, policy, work, frequencies);
        }

        return result;
    }

    private static string[] Candidates(Terms terms, string stem, QueryPolicy policy, QueryWork work, IDictionary<string, long>? frequencies)
    {
        int edits = stem.Length >= policy.TypoTwoEditsLength ? 2 : 1;
        var fuzzy = new FuzzyTermsEnum(terms, new AttributeSource(), new Term(IndexFields.Stem, stem), edits, 1, true);
        var found = new List<(string Text, int DocFreq)>();
        int examined = 0;
        while (examined < policy.TypoMaxCandidates && fuzzy.MoveNext())
        {
            examined++;
            work.Seeks++;
            work.Check();
            string text = fuzzy.Term.Utf8ToString();
            if (!string.Equals(text, stem, StringComparison.Ordinal))
            {
                found.Add((text, fuzzy.DocFreq));
            }
        }

        (string Text, int DocFreq)[] chosen = [.. found
            .OrderByDescending(f => f.DocFreq)
            .ThenBy(f => f.Text, StringComparer.Ordinal)
            .Take(policy.TypoMaxExpansions)];
        if (frequencies is not null)
        {
            foreach ((string text, int docFreq) in chosen)
            {
                frequencies[text] = docFreq;
            }
        }

        return [.. chosen.Select(f => f.Text)];
    }
}
