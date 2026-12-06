using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// Decides how one document of a segment matches the query's text (<see cref="MatchClass"/>). Holds one forward
/// iterator per term it needs, so documents must be offered in ascending doc id order; the walk makes a new matcher
/// for every window. A single-token clause matches exactly (<see cref="IndexFields.Exact"/>), by stem
/// (<see cref="IndexFields.Stem"/>) or by a typo-tolerant expansion of the stem; a quoted single word matches exactly
/// only (K9 box: no stem, no typo); a phrase clause matches its tokens at adjacent positions, exactly or by stem (no
/// typo expansion inside phrases). With <c>has=file</c> (M4) a document must also hold <see cref="IndexFields.FileTerm"/>:
/// the filter's own check, beside the requirement that may have led the walk to the document (as <c>from</c> is checked
/// on the sender's values).
/// </summary>
internal sealed class ClauseMatcher
{
    private readonly IClauseProbe[] _probes;
    private readonly bool _hasFile;
    private readonly DocsEnum? _files;

    public ClauseMatcher(AtomicReader leaf, CompiledQuery query)
    {
        if (query.HasFile)
        {
            _hasFile = true;
            _files = new TermLookup(leaf, IndexFields.HasFile).Docs(IndexFields.FileTerm);
        }

        IReadOnlyList<QueryClause> clauses = query.Text.Clauses;
        _probes = new IClauseProbe[clauses.Count];
        var exactTerms = new TermLookup(leaf, IndexFields.Exact);
        var stemTerms = new TermLookup(leaf, IndexFields.Stem);
        for (int i = 0; i < clauses.Count; i++)
        {
            QueryClause clause = clauses[i];
            _probes[i] = clause.IsPhrase
                ? new PhraseProbe(
                    [.. clause.Tokens.Select(t => exactTerms.Positions(t.Exact))],
                    [.. clause.Tokens.Select(t => stemTerms.Positions(t.Stem))])
                : new TokenProbe(
                    exactTerms.Docs(clause.Tokens[0].Exact),
                    clause.Quoted ? null : stemTerms.Docs(clause.Tokens[0].Stem),
                    DocUnion.Of([.. query.TypoAlternatives(i).Select(stemTerms.Docs)]));
        }
    }

    /// <summary>The match class of <paramref name="doc"/> (no text: <see cref="MatchClass.Exact"/>), or <see cref="MatchClass.None"/>.</summary>
    public int Match(int doc)
    {
        if (_hasFile && !On(_files, doc))
        {
            return MatchClass.None;
        }

        int result = MatchClass.Exact;
        foreach (IClauseProbe probe in _probes)
        {
            int c = probe.Match(doc);
            if (c == MatchClass.None)
            {
                return MatchClass.None;
            }

            result = Math.Max(result, c);
        }

        return result;
    }

    /// <summary>Moves <paramref name="iterator"/> to <paramref name="doc"/> if it can; true when it stands on it.</summary>
    internal static bool On(DocIdSetIterator? iterator, int doc)
    {
        if (iterator is null)
        {
            return false;
        }

        int current = iterator.DocID;
        if (current < doc)
        {
            current = iterator.Advance(doc);
        }

        return current == doc;
    }

    private interface IClauseProbe
    {
        int Match(int doc);
    }

    private sealed class TokenProbe(DocsEnum? exact, DocsEnum? stem, DocIdSetIterator? typo) : IClauseProbe
    {
        public int Match(int doc) =>
            On(exact, doc) ? MatchClass.Exact
            : On(stem, doc) ? MatchClass.Stemmed
            : On(typo, doc) ? MatchClass.Typo
            : MatchClass.None;
    }

    private sealed class PhraseProbe(DocsAndPositionsEnum?[] exact, DocsAndPositionsEnum?[] stem) : IClauseProbe
    {
        public int Match(int doc) =>
            Adjacent(exact, doc) ? MatchClass.Exact
            : Adjacent(stem, doc) ? MatchClass.Stemmed
            : MatchClass.None;

        private static bool Adjacent(DocsAndPositionsEnum?[] tokens, int doc)
        {
            foreach (DocsAndPositionsEnum? token in tokens)
            {
                if (!On(token, doc))
                {
                    return false;
                }
            }

            var positions = new int[tokens.Length][];
            for (int i = 0; i < tokens.Length; i++)
            {
                DocsAndPositionsEnum token = tokens[i]!;
                int freq = token.Freq;
                int[] list = new int[freq];
                for (int j = 0; j < freq; j++)
                {
                    list[j] = token.NextPosition();
                }

                positions[i] = list;
            }

            foreach (int start in positions[0])
            {
                bool all = true;
                for (int i = 1; i < positions.Length && all; i++)
                {
                    all = Array.BinarySearch(positions[i], start + i) >= 0;
                }

                if (all)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>Seeks a segment's terms of one field; null for a term the segment does not hold.</summary>
internal sealed class TermLookup(AtomicReader leaf, string field)
{
    private readonly TermsEnum? _terms = leaf.GetTerms(field)?.GetEnumerator();

    /// <summary>Live documents holding <paramref name="text"/>.</summary>
    public DocsEnum? Docs(string text) =>
        _terms is not null && _terms.SeekExact(new BytesRef(text)) ? _terms.Docs(leaf.LiveDocs, null, DocsFlags.NONE) : null;

    /// <summary>Live documents holding <paramref name="text"/>, with positions.</summary>
    public DocsAndPositionsEnum? Positions(string text) =>
        _terms is not null && _terms.SeekExact(new BytesRef(text)) ? _terms.DocsAndPositions(leaf.LiveDocs, null, DocsAndPositionsFlags.NONE) : null;

    /// <summary>Documents holding <paramref name="text"/> in this segment, deleted ones included (0 when absent).</summary>
    public int DocFreq(string text) => _terms is not null && _terms.SeekExact(new BytesRef(text)) ? _terms.DocFreq : 0;
}

/// <summary>The union of a few forward iterators (a clause's alternatives); at most a handful, so a linear scan.</summary>
internal sealed class DocUnion : DocIdSetIterator
{
    private readonly DocIdSetIterator[] _parts;
    private int _doc = -1;

    private DocUnion(DocIdSetIterator[] parts) => _parts = parts;

    public override int DocID => _doc;

    /// <summary>The union of the present iterators; null when none is present, the iterator itself when one is.</summary>
    public static DocIdSetIterator? Of(IEnumerable<DocIdSetIterator?> parts)
    {
        DocIdSetIterator[] present = [.. parts.Where(p => p is not null).Select(p => p!)];
        return present.Length switch
        {
            0 => null,
            1 => present[0],
            _ => new DocUnion(present),
        };
    }

    public override int NextDoc() => Advance(_doc + 1);

    public override int Advance(int target)
    {
        if (_doc == NO_MORE_DOCS)
        {
            return _doc;
        }

        int min = NO_MORE_DOCS;
        foreach (DocIdSetIterator part in _parts)
        {
            int d = part.DocID;
            if (d < target)
            {
                d = part.Advance(target);
            }

            min = Math.Min(min, d);
        }

        _doc = min;
        return _doc;
    }

    public override long GetCost() => _parts.Sum(p => p.GetCost());
}
