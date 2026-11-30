using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The typo-tolerant alternatives of a query (K9: tolerance only when results are few; P10: the server chooses it and
/// a term's expansion is bounded). Each single-token clause whose stem is long enough expands to the most frequent
/// stems of the index within one edit (two for long stems), with the same first letter; phrases and quoted words do not expand.
/// Bounds and lengths are <see cref="QueryPolicy"/>'s and provisional until the K9 box is written. Open for the lead:
/// candidates and their frequency ranking are taken from the whole index, conversations the caller cannot read included,
/// and are recomputed from the current reader on every page of a typo list, so they can change between pages.
/// </summary>
internal static class TypoExpansion
{
    /// <summary>The alternatives per clause; all empty when nothing expands.</summary>
    public static IReadOnlyList<string>[] Expand(IndexReader reader, CompiledQuery query, QueryPolicy policy)
    {
        var result = new IReadOnlyList<string>[query.Text.Clauses.Count];
        Terms? terms = MultiFields.GetTerms(reader, IndexFields.Stem);
        for (int i = 0; i < result.Length; i++)
        {
            QueryClause clause = query.Text.Clauses[i];
            string stem = clause.Tokens[0].Stem;
            result[i] = terms is null || clause.IsPhrase || clause.Quoted || stem.Length < policy.TypoMinLength
                ? []
                : Candidates(terms, stem, policy);
        }

        return result;
    }

    private static string[] Candidates(Terms terms, string stem, QueryPolicy policy)
    {
        int edits = stem.Length >= policy.TypoTwoEditsLength ? 2 : 1;
        var fuzzy = new FuzzyTermsEnum(terms, new AttributeSource(), new Term(IndexFields.Stem, stem), edits, 1, true);
        var found = new List<(string Text, int DocFreq)>();
        int examined = 0;
        while (examined < policy.TypoMaxCandidates && fuzzy.MoveNext())
        {
            examined++;
            string text = fuzzy.Term.Utf8ToString();
            if (!string.Equals(text, stem, StringComparison.Ordinal))
            {
                found.Add((text, fuzzy.DocFreq));
            }
        }

        return [.. found
            .OrderByDescending(f => f.DocFreq)
            .ThenBy(f => f.Text, StringComparer.Ordinal)
            .Take(policy.TypoMaxExpansions)
            .Select(f => f.Text)];
    }
}
