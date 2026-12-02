using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// A query's necessary conditions that postings can test (m3-search-speed): one requirement per text clause
/// (the documents holding its stem or a typo alternative, or for a phrase each of its tokens' stems, or for a quoted word
/// its exact form) and one for <c>from</c> (the senders' documents, <see cref="IndexFields.Sender"/>). Every result
/// satisfies all of them: they are supersets of what the clauses and the sender filter accept, so a walk may look only at
/// documents in all of them and still offer every document that could be a result. They decide nothing on their own:
/// every document they let through passes the same checks as before (<see cref="QueryWalk"/>'s scan).
/// </summary>
internal sealed class Requirements
{
    private Requirements(IReadOnlyList<BytesRef[]> stems, IReadOnlyList<BytesRef[]> exact, BytesRef[]? senders)
    {
        Stems = stems;
        Exact = exact;
        Senders = senders;
    }

    /// <summary>Per requirement on the stem field: its terms (a document holding any of them satisfies it).</summary>
    public IReadOnlyList<BytesRef[]> Stems { get; }

    /// <summary>Per requirement on the exact field (a quoted single word): its term.</summary>
    public IReadOnlyList<BytesRef[]> Exact { get; }

    /// <summary>The senders' terms; null without <c>from</c>.</summary>
    public BytesRef[]? Senders { get; }

    /// <summary>No requirement at all: every document is a candidate (no text, no <c>from</c>).</summary>
    public bool None => Stems.Count == 0 && Exact.Count == 0 && Senders is null;

    /// <summary>
    /// Documents of the rarest requirement in the whole index (deleted ones included), the leading postings of the term
    /// form; the live documents when there is no requirement. The form selection reads it.
    /// </summary>
    public long LeadCount(IndexReader reader)
    {
        long count = reader.NumDocs;
        bool any = false;
        foreach ((string field, IReadOnlyList<BytesRef[]> list) in new[] { (IndexFields.Stem, Stems), (IndexFields.Exact, Exact), (IndexFields.Sender, Senders is null ? [] : (IReadOnlyList<BytesRef[]>)[Senders]) })
        {
            foreach (BytesRef[] alternatives in list)
            {
                long sum = alternatives.Sum(t => (long)reader.DocFreq(new Term(field, t)));
                count = any ? Math.Min(count, sum) : sum;
                any = true;
            }
        }

        return count;
    }

    /// <summary>The requirements of <paramref name="query"/> (its typo alternatives included when it runs typo-tolerant).</summary>
    public static Requirements Of(CompiledQuery query) => Of(query, onlyAlternatives: -1);

    /// <summary>
    /// For a typo-tolerant list whose strict results are all known (<see cref="QueryWalk.Run"/>'s <c>strict</c>): per
    /// clause with alternatives, its requirements with that clause's stem left out (its alternatives only). A result of the
    /// list that is not a strict result matches some clause only by a typo alternative, so it satisfies one of them.
    /// </summary>
    public static Requirements[] AlternativesOnly(CompiledQuery query) =>
        [.. Enumerable.Range(0, query.Text.Clauses.Count).Where(i => query.TypoAlternatives(i).Count > 0).Select(i => Of(query, i))];

    private static Requirements Of(CompiledQuery query, int onlyAlternatives)
    {
        var stems = new List<BytesRef[]>();
        var exact = new List<BytesRef[]>();
        for (int i = 0; i < query.Text.Clauses.Count; i++)
        {
            QueryClause clause = query.Text.Clauses[i];
            if (clause.IsPhrase)
            {
                // A phrase matches its tokens' exact forms or their stems at adjacent positions: every token's stem is
                // in the document either way (the stem field holds the stem of every exact token).
                foreach (QueryToken token in clause.Tokens)
                {
                    stems.Add([new BytesRef(token.Stem)]);
                }
            }
            else if (clause.Quoted)
            {
                exact.Add([new BytesRef(clause.Tokens[0].Exact)]);
            }
            else if (i == onlyAlternatives)
            {
                stems.Add([.. query.TypoAlternatives(i).Select(t => new BytesRef(t))]);
            }
            else
            {
                // Exact, stem or typo: an exact match holds the stem too.
                stems.Add([new BytesRef(clause.Tokens[0].Stem), .. query.TypoAlternatives(i).Select(t => new BytesRef(t))]);
            }
        }

        return new Requirements(stems, exact, query.SenderTerms);
    }
}

/// <summary>
/// One segment's postings for <see cref="Requirements"/>: each requirement's terms looked up once (their term states and
/// document counts), so a backward window can open fresh iterators without seeking again. Ordered by document count, so
/// the rarest requirement leads and the others follow.
/// </summary>
internal sealed class SegmentRequirements
{
    private readonly AtomicReader _leaf;
    private readonly Part[] _parts;

    private SegmentRequirements(AtomicReader leaf, Part[] parts, bool impossible)
    {
        _leaf = leaf;
        _parts = parts;
        Impossible = impossible;
    }

    /// <summary>A requirement has no document in the segment: nothing in it can be a result.</summary>
    public bool Impossible { get; }

    /// <summary>No requirement: every document of the segment is a candidate.</summary>
    public bool Unconstrained => _parts.Length == 0 && !Impossible;

    /// <summary>Documents of the leading (rarest) requirement, deleted ones included; the segment's size when unconstrained.</summary>
    public long LeadCount => Impossible ? 0 : _parts.Length == 0 ? _leaf.MaxDoc : _parts[0].Count;

    /// <summary>Looks the requirements up in <paramref name="leaf"/>.</summary>
    public static SegmentRequirements Create(AtomicReader leaf, Requirements requirements, QueryWork work)
    {
        var parts = new List<Part>();
        bool impossible = false;
        Add(leaf, IndexFields.Stem, requirements.Stems, parts, ref impossible, work);
        Add(leaf, IndexFields.Exact, requirements.Exact, parts, ref impossible, work);
        if (requirements.Senders is { } senders)
        {
            Add(leaf, IndexFields.Sender, [senders], parts, ref impossible, work);
        }

        parts.Sort(static (a, b) => a.Count.CompareTo(b.Count));
        return new SegmentRequirements(leaf, [.. parts], impossible);
    }

    /// <summary>
    /// The documents satisfying every requirement, ascending, from fresh iterators (a backward window calls it once);
    /// null when <see cref="Unconstrained"/> or <see cref="Impossible"/>.
    /// </summary>
    public Conjunction? Open(QueryWork work, bool leads)
    {
        if (_parts.Length == 0)
        {
            return null;
        }

        return new Conjunction([.. _parts.Select(p => (Func<DocIdSetIterator>)(() => p.Open(_leaf, _leaf.LiveDocs)))], work, leads);
    }

    private static void Add(AtomicReader leaf, string field, IReadOnlyList<BytesRef[]> requirements, List<Part> parts, ref bool impossible, QueryWork work)
    {
        if (requirements.Count == 0)
        {
            return;
        }

        TermsEnum? terms = leaf.GetTerms(field)?.GetEnumerator();
        foreach (BytesRef[] alternatives in requirements)
        {
            var states = new List<(BytesRef Term, TermState State)>(alternatives.Length);
            long count = 0;
            foreach (BytesRef term in alternatives)
            {
                work.Seeks++;
                if (terms is not null && terms.SeekExact(term))
                {
                    states.Add((term, terms.GetTermState()));
                    count += terms.DocFreq;
                }
            }

            if (states.Count == 0)
            {
                impossible = true;
            }

            parts.Add(new Part(field, [.. states], count));
        }
    }

    private sealed class Part(string field, (BytesRef Term, TermState State)[] terms, long count)
    {
        public long Count => count;

        public DocIdSetIterator Open(AtomicReader leaf, IBits? live)
        {
            TermsEnum termsEnum = leaf.GetTerms(field)!.GetEnumerator();
            var iterators = new DocIdSetIterator[terms.Length];
            for (int i = 0; i < terms.Length; i++)
            {
                termsEnum.SeekExact(terms[i].Term, terms[i].State);
                iterators[i] = termsEnum.Docs(live, null, DocsFlags.NONE);
            }

            return iterators.Length == 1 ? iterators[0] : DocUnion.Of(iterators)!;
        }
    }
}

/// <summary>
/// The documents in every one of a few iterators, read two ways. <see cref="Next"/> walks them ascending (leapfrog): the
/// first iterator (the rarest) leads, each other one is advanced to the lead's document, and one that lands beyond it
/// moves the lead there; it stops at the window's end instead of looking for the next match beyond it. <see cref="Check"/>
/// tests one given document and, when it fails, says where the next match can start at the earliest, so a caller with its
/// own ascending candidates skips to there. An iterator that rejected a document is tried first next time (the most
/// selective one rarely is the most frequent one's neighbour in document count: two common words of different languages
/// almost never meet). Counts the lead's documents as postings when it leads the walk (the term form) and every other
/// move as an advance, and each step of a loop towards the cancellation check, so a conjunction that matches nothing
/// still stops within bounded work.
/// </summary>
internal sealed class Conjunction
{
    private readonly Func<DocIdSetIterator>?[] _open;
    private readonly DocIdSetIterator?[] _iterators;
    private readonly QueryWork _work;
    private readonly bool _leads;

    /// <summary>
    /// A conjunction of the iterators <paramref name="open"/> makes, rarest first. Each is made when first needed: a
    /// window of the conversation form usually checks its candidates against one or two of them (the one that rejected
    /// last), and making an iterator costs about as much as reading a few hundred postings.
    /// </summary>
    public Conjunction(Func<DocIdSetIterator>[] open, QueryWork work, bool leads)
    {
        _open = open;
        _iterators = new DocIdSetIterator?[open.Length];
        _work = work;
        _leads = leads;
    }

    /// <summary>
    /// The first document at or after <paramref name="target"/> in every iterator, or a document at or after
    /// <paramref name="limit"/> (possibly <see cref="DocIdSetIterator.NO_MORE_DOCS"/>) when there is none before it.
    /// <paramref name="target"/> is beyond the document returned last.
    /// </summary>
    public int Next(int target, int limit)
    {
        DocIdSetIterator lead = Iterator(0);
        int doc = lead.DocID < target ? lead.Advance(target) : lead.DocID;
        while (doc < limit)
        {
            if (_leads)
            {
                _work.Postings++;
            }
            else
            {
                _work.Advances++;
            }

            _work.Step();
            int beyond = Align(doc, 1);
            if (beyond == doc)
            {
                return doc;
            }

            if (beyond >= limit)
            {
                return beyond;
            }

            _work.Advances++;
            doc = lead.Advance(beyond);
        }

        return doc;
    }

    /// <summary>
    /// <paramref name="doc"/> when every iterator holds it; else a document beyond it before which none can match.
    /// Documents are checked in ascending order.
    /// </summary>
    public int Check(int doc)
    {
        _work.Step();
        return Align(doc, 0);
    }

    /// <summary>Advances the iterators from <paramref name="first"/> on to <paramref name="doc"/>; the first landing beyond it, or <paramref name="doc"/>.</summary>
    private int Align(int doc, int first)
    {
        DocIdSetIterator?[] iterators = _iterators;
        for (int i = first; i < iterators.Length; i++)
        {
            DocIdSetIterator iterator = Iterator(i);
            int d = iterator.DocID;
            if (d < doc)
            {
                _work.Advances++;
                d = iterator.Advance(doc);
            }

            if (d != doc)
            {
                if (i > first)
                {
                    (iterators[first], iterators[i]) = (iterators[i], iterators[first]);
                    (_open[first], _open[i]) = (_open[i], _open[first]);
                }

                return d;
            }
        }

        return doc;
    }

    private DocIdSetIterator Iterator(int i)
    {
        if (_iterators[i] is { } made)
        {
            return made;
        }

        _work.Seeks++;
        DocIdSetIterator iterator = _open[i]!();
        _iterators[i] = iterator;
        return iterator;
    }
}
