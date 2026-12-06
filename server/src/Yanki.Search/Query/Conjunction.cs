using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// One necessary condition of a query that postings can test (m3-search-speed): a document holding any of
/// <paramref name="Terms"/> in <paramref name="Field"/>.
/// </summary>
/// <param name="Field">The field.</param>
/// <param name="Terms">The terms; one of them suffices.</param>
internal sealed record Requirement(string Field, BytesRef[] Terms);

/// <summary>
/// A query's necessary conditions that postings can test (m3-search-speed): one requirement per text clause (the
/// documents holding its stem or a typo alternative, or for a phrase each of its tokens' stems, or for a quoted word its
/// exact form), one for <c>from</c> (the senders' documents, <see cref="IndexFields.Sender"/>) and one for <c>has=file</c>
/// (the documents holding <see cref="IndexFields.FileTerm"/>, M4). Every result satisfies
/// all of them: they are supersets of what the clauses and the sender filter accept, so a walk may look only at documents
/// in all of them and still offer every document that could be a result. They decide nothing on their own: every
/// document they let through passes the same checks as before (<see cref="QueryWalk"/>'s scan).
/// </summary>
internal sealed class Requirements
{
    private readonly CompiledQuery _query;
    private Requirement[] _items;
    private long[]? _counts;

    private Requirements(Requirement[] items, CompiledQuery query)
    {
        _items = items;
        _query = query;
    }

    /// <summary>The requirements; rarest first once <see cref="LeadCount"/> has run.</summary>
    public IReadOnlyList<Requirement> Items => _items;

    /// <summary>No requirement at all: every document is a candidate (no text, no <c>from</c>, no <c>has</c>).</summary>
    public bool None => _items.Length == 0;

    /// <summary>The requirements of <paramref name="query"/> (its typo alternatives included when it runs typo-tolerant).</summary>
    public static Requirements Of(CompiledQuery query) => Of(query, onlyAlternatives: -1);

    /// <summary>
    /// For a typo-tolerant list whose strict results are all known (<see cref="QueryWalk.Run"/>'s <c>strict</c>): per
    /// clause with alternatives, its requirements with that clause's stem left out (its alternatives only). A result of the
    /// list that is not a strict result matches some clause only by a typo alternative, so it satisfies one of them.
    /// </summary>
    public static Requirements[] AlternativesOnly(CompiledQuery query) =>
        [.. Enumerable.Range(0, query.Text.Clauses.Count).Where(i => query.TypoAlternatives(i).Count > 0).Select(i => Of(query, i))];

    /// <summary>
    /// Documents of the rarest requirement in the whole index (deleted ones included), the term form's leading postings;
    /// the live documents when there is none. Orders <see cref="Items"/> rarest first, which the walk's segments follow
    /// (a segment's own counts would cost a dictionary lookup per term and segment). A typo alternative's count comes from
    /// the expansion that found it; a stem's is looked up once per query (<see cref="CompiledQuery.DocumentCount"/>).
    /// </summary>
    public long LeadCount(IndexReader reader)
    {
        if (_counts is null)
        {
            long[] counts = new long[_items.Length];
            for (int i = 0; i < _items.Length; i++)
            {
                Requirement item = _items[i];
                long sum = 0;
                foreach (BytesRef term in item.Terms)
                {
                    sum += _query.DocumentCount(reader, item.Field, term);
                }

                counts[i] = sum;
            }

            Array.Sort(counts, _items);
            _counts = counts;
        }

        return _counts.Length == 0 ? reader.NumDocs : _counts[0];
    }

    /// <summary>
    /// The share of the index expected to satisfy every requirement, as if they were independent: the product of their
    /// shares (1 without any). After <see cref="LeadCount"/>.
    /// </summary>
    public double Joint(IndexReader reader)
    {
        _ = LeadCount(reader);
        double n = Math.Max(1, reader.NumDocs);
        double joint = 1;
        foreach (long count in _counts!)
        {
            joint *= Math.Min(1, count / n);
        }

        return joint;
    }

    private static Requirements Of(CompiledQuery query, int onlyAlternatives)
    {
        var items = new List<Requirement>();
        for (int i = 0; i < query.Text.Clauses.Count; i++)
        {
            QueryClause clause = query.Text.Clauses[i];
            if (clause.IsPhrase)
            {
                // A phrase matches its tokens' exact forms or their stems at adjacent positions: every token's stem is
                // in the document either way (the stem field holds the stem of every exact token).
                foreach (QueryToken token in clause.Tokens)
                {
                    items.Add(new Requirement(IndexFields.Stem, [new BytesRef(token.Stem)]));
                }
            }
            else if (clause.Quoted)
            {
                items.Add(new Requirement(IndexFields.Exact, [new BytesRef(clause.Tokens[0].Exact)]));
            }
            else if (i == onlyAlternatives)
            {
                items.Add(new Requirement(IndexFields.Stem, [.. query.TypoAlternatives(i).Select(t => new BytesRef(t))]));
            }
            else
            {
                // Exact, stem or typo: an exact match holds the stem too.
                items.Add(new Requirement(IndexFields.Stem, [new BytesRef(clause.Tokens[0].Stem), .. query.TypoAlternatives(i).Select(t => new BytesRef(t))]));
            }
        }

        if (query.SenderTerms is { } senders)
        {
            items.Add(new Requirement(IndexFields.Sender, senders));
        }

        if (query.HasFile)
        {
            items.Add(new Requirement(IndexFields.HasFile, [new BytesRef(IndexFields.FileTerm)]));
        }

        return new Requirements([.. items], query);
    }
}

/// <summary>
/// One segment's postings for <see cref="Requirements"/>, in the query's order (rarest first). A requirement's terms are
/// looked up in the segment when it is first needed and their term states kept, so a backward window opens fresh
/// iterators without seeking again, and a requirement the walk never needs is never looked up (in the conversation form
/// most windows test their candidates against one or two). The order changes as the windows learn which requirement
/// rejects most (<see cref="Conjunction"/>); the lead of the term form stays first.
/// </summary>
internal sealed class SegmentRequirements
{
    private readonly AtomicReader _leaf;
    private readonly Part[] _parts;
    private readonly QueryWork _work;

    private SegmentRequirements(AtomicReader leaf, Part[] parts, QueryWork work)
    {
        _leaf = leaf;
        _parts = parts;
        _work = work;
    }

    /// <summary>No requirement: every document of the segment is a candidate.</summary>
    public bool Unconstrained => _parts.Length == 0;

    /// <summary>The leading requirement has no document in the segment: nothing in it can be a result (looks it up).</summary>
    public bool Impossible => _parts.Length > 0 && _parts[0].Count(_leaf, _work) == 0;

    /// <summary>Documents of the leading requirement in the segment (deleted ones included); the segment's size when unconstrained.</summary>
    public long LeadCount => _parts.Length == 0 ? _leaf.MaxDoc : _parts[0].Count(_leaf, _work);

    /// <summary>
    /// Some requirement has no document in the segment: nothing in it can be a result (m3-search-skew). Looks the
    /// requirements up in order until one is empty, a dictionary lookup per term; no posting is read. The walk asks only
    /// where the scope scan would otherwise read many documents of the segment (<see cref="QueryWalk"/>); elsewhere it
    /// asks <see cref="Impossible"/>, which looks up the lead alone.
    /// </summary>
    public bool AnyEmpty
    {
        get
        {
            foreach (Part part in _parts)
            {
                if (part.Count(_leaf, _work) == 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The requirements of one segment; nothing is looked up yet.</summary>
    public static SegmentRequirements Create(AtomicReader leaf, Requirements requirements, QueryWork work) =>
        new(leaf, [.. requirements.Items.Select(r => new Part(r))], work);

    /// <summary>
    /// A copy with what was looked up so far and an order of its own, for a second conjunction over the same segment
    /// at the same time (<see cref="Conjunction"/> reorders the requirements it reads).
    /// </summary>
    public SegmentRequirements Fork() => new(_leaf, [.. _parts.Select(p => p.Clone())], _work);

    /// <summary>
    /// The documents satisfying every requirement, from fresh iterators (a backward window calls it once); null when
    /// <see cref="Unconstrained"/>. <paramref name="leads"/>: the first requirement leads a leapfrog (the term form) and
    /// stays first.
    /// </summary>
    public Conjunction? Open(QueryWork work, bool leads) =>
        _parts.Length == 0 ? null : new Conjunction(this, work, leads);

    /// <summary>A fresh iterator over requirement <paramref name="i"/> (in the current order).</summary>
    internal DocIdSetIterator Iterator(int i) => _parts[i].Open(_leaf, _work);

    /// <summary>Swaps two requirements in the order.</summary>
    internal void Swap(int i, int j) => (_parts[i], _parts[j]) = (_parts[j], _parts[i]);

    /// <summary>The number of requirements.</summary>
    internal int Length => _parts.Length;

    private sealed class Part(Requirement requirement)
    {
        private (BytesRef Term, TermState State)[]? _terms;
        private long _count;

        public long Count(AtomicReader leaf, QueryWork work)
        {
            Resolve(leaf, work);
            return _count;
        }

        public Part Clone() => new(requirement) { _terms = _terms, _count = _count };

        public DocIdSetIterator Open(AtomicReader leaf, QueryWork work)
        {
            (BytesRef Term, TermState State)[] terms = Resolve(leaf, work);
            if (terms.Length == 0)
            {
                return DocIdSetIterator.GetEmpty();
            }

            TermsEnum termsEnum = leaf.GetTerms(requirement.Field)!.GetEnumerator();
            var iterators = new DocIdSetIterator[terms.Length];
            for (int i = 0; i < terms.Length; i++)
            {
                termsEnum.SeekExact(terms[i].Term, terms[i].State);
                iterators[i] = termsEnum.Docs(leaf.LiveDocs, null, DocsFlags.NONE);
            }

            return iterators.Length == 1 ? iterators[0] : DocUnion.Of(iterators)!;
        }

        private (BytesRef Term, TermState State)[] Resolve(AtomicReader leaf, QueryWork work)
        {
            if (_terms is not null)
            {
                return _terms;
            }

            TermsEnum? terms = leaf.GetTerms(requirement.Field)?.GetEnumerator();
            var states = new List<(BytesRef Term, TermState State)>(requirement.Terms.Length);
            foreach (BytesRef term in requirement.Terms)
            {
                work.Seeks++;
                work.Check();
                if (terms is not null && terms.SeekExact(term))
                {
                    states.Add((term, terms.GetTermState()));
                    _count += terms.DocFreq;
                }
            }

            _terms = [.. states];
            return _terms;
        }
    }
}

/// <summary>
/// The documents in every requirement of a segment, read two ways. <see cref="Next"/> walks them ascending (leapfrog): the
/// first requirement (the rarest) leads, each other one is advanced to the lead's document, and one that lands beyond it
/// moves the lead there; it stops at the window's end instead of looking for the next match beyond it. <see cref="Check"/>
/// tests one given document and, when it fails, says where the next match can start at the earliest, so a caller with its
/// own ascending candidates skips to there. A requirement that rejected a document is tried first next time, in this and
/// the segment's later windows (the most selective one is rarely the rarest one's neighbour in document count: two common
/// words of different languages almost never meet). Iterators are made when first needed. Counts the lead's documents as
/// postings when it leads the walk (the term form) and every other move as an advance, and each step of a loop towards the
/// cancellation check, so a conjunction that matches nothing still stops within bounded work.
/// </summary>
internal sealed class Conjunction
{
    private readonly SegmentRequirements _parts;
    private readonly DocIdSetIterator?[] _iterators;
    private readonly QueryWork _work;
    private readonly bool _leads;

    public Conjunction(SegmentRequirements parts, QueryWork work, bool leads)
    {
        _parts = parts;
        _iterators = new DocIdSetIterator?[parts.Length];
        _work = work;
        _leads = leads;
    }

    /// <summary>Returned by <see cref="Next"/> when the work reached its stop first: the same call again goes on from there.</summary>
    public const int Paused = -1;

    /// <summary>
    /// The first document at or after <paramref name="target"/> in every requirement, or a document at or after
    /// <paramref name="limit"/> (possibly <see cref="DocIdSetIterator.NO_MORE_DOCS"/>) when there is none before it, or
    /// <see cref="Paused"/> once the work has reached <paramref name="stop"/> (m3-search-skew: a window whose conjunction
    /// matches nothing is read in turns like any other, so the scan beside it gets its turns). <paramref name="target"/>
    /// is beyond the document returned last.
    /// </summary>
    public int Next(int target, int limit, long stop = long.MaxValue)
    {
        DocIdSetIterator lead = Iterator(0);
        int doc = lead.DocID < target ? lead.Advance(target) : lead.DocID;
        while (doc < limit)
        {
            if (_work.Units >= stop)
            {
                return Paused; // The lead stays on doc, which the next call reads first.
            }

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
    /// <paramref name="doc"/> when every requirement holds it; else a document beyond it before which none can match.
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
        for (int i = first; i < _iterators.Length; i++)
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
                    (_iterators[first], _iterators[i]) = (_iterators[i], _iterators[first]);
                    _parts.Swap(first, i);
                }

                return d;
            }
        }

        return doc;
    }

    private DocIdSetIterator Iterator(int i) => _iterators[i] ??= _parts.Iterator(i);
}
