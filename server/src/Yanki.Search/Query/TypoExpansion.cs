using System.Text;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The typo-tolerant alternatives of a query (K9: tolerance only when results are few; P10: the server chooses it and
/// a term's expansion is bounded). Each single-token clause whose stem is long enough expands to the most frequent
/// stems of the index within one edit (two for long stems), with the same first letter; phrases, quoted words and a stem
/// that holds a digit do not expand (P20 (hc) (2): a number is an identifier, "4712" must not find "471"); a query with
/// more expandable terms than <see cref="QueryPolicy.TypoMaxTerms"/> does not expand at all (P20 (hd) (1)).
/// The bounds are <see cref="QueryPolicy"/>'s and are the K9 box's of docs/protocol.md. Decided (P20 (y)): candidates
/// and their frequency ranking come from the whole index, conversations the caller cannot read included, so that real
/// words win over other people's typos; every result still passes the authorization filter, so the choice reveals at
/// most which spellings exist somewhere, never a hit. They are recomputed from the current reader on every page of a
/// typo list, so the alternatives can change between pages.
/// </summary>
internal static class TypoExpansion
{
    /// <summary>
    /// The alternatives per clause; all empty when nothing expands, and also when more than
    /// <see cref="QueryPolicy.TypoMaxTerms"/> clauses would (P20 (hd) (1): a long query is a sentence, its words are meant;
    /// the term dictionary is then not opened). Checks <paramref name="work"/>'s cancellation per clause and per candidate
    /// term (at most 256 a clause). <paramref name="frequencies"/>, when given, receives each chosen alternative's
    /// index-wide document count.
    /// </summary>
    public static IReadOnlyList<string>[] Expand(IndexReader reader, CompiledQuery query, QueryPolicy policy, QueryWork work, IDictionary<string, long>? frequencies = null)
    {
        IReadOnlyList<QueryClause> clauses = query.Text.Clauses;
        var result = new IReadOnlyList<string>[clauses.Count];
        int expanding = Expanding(clauses, policy);
        Terms? terms = expanding > 0 && expanding <= policy.TypoMaxTerms ? MultiFields.GetTerms(reader, IndexFields.Stem) : null;
        for (int i = 0; i < result.Length; i++)
        {
            work.Check();
            QueryClause clause = clauses[i];
            result[i] = terms is null || !Expands(clause, policy)
                ? []
                : Candidates(terms, clause.Tokens[0].Stem, policy, work, frequencies);
        }

        return result;
    }

    /// <summary>
    /// How many of <paramref name="clauses"/> <see cref="Expands"/> accepts: the count the limit of
    /// <see cref="QueryPolicy.TypoMaxTerms"/> is taken on (quoted, phrase, short and digit terms do not count; a word written
    /// twice counts twice, as it is two clauses).
    /// </summary>
    internal static int Expanding(IReadOnlyList<QueryClause> clauses, QueryPolicy policy)
    {
        int count = 0;
        foreach (QueryClause clause in clauses)
        {
            if (Expands(clause, policy))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Whether <paramref name="clause"/> is expanded at all (K9 box): an unquoted single token whose stem is at least
    /// <see cref="QueryPolicy.TypoMinLength"/> long and holds no digit ("4712", "f5101", "v2beta" match only exactly or by
    /// their stem). A digit is any Unicode decimal digit, also outside the BMP; the analysis has already folded the
    /// other digit forms it knows (superscript, circled) to ASCII ones.
    /// </summary>
    internal static bool Expands(QueryClause clause, QueryPolicy policy)
    {
        if (clause.IsPhrase || clause.Quoted)
        {
            return false;
        }

        string stem = clause.Tokens[0].Stem;
        if (stem.Length < policy.TypoMinLength)
        {
            return false;
        }

        foreach (Rune rune in stem.EnumerateRunes())
        {
            if (Rune.IsDigit(rune))
            {
                return false;
            }
        }

        return true;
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
