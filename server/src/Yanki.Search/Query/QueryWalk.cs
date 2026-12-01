using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The newest-first walk (docs/m3-measurements.md §1.7, §1.10; P18 (e)): segments by their newest time, each read
/// from its end backwards in doubling windows, stopping as soon as the collected k-th result is better than anything
/// not yet read could be (<see cref="LeafTimeInfo"/>, <see cref="ResultKey.BestAt"/>). The stop is exact for any doc
/// id order; how early it comes depends on how close the order is to time order. Provisional by design (P18 (g)):
/// the window sizes and the single-pass threshold sit in <see cref="QueryPolicy"/>, the form choice behind
/// <see cref="IFilterFormSelector"/>.
/// </summary>
internal sealed class QueryWalk
{
    private readonly IndexReader _reader;
    private readonly CompiledQuery _query;
    private readonly FilterForm _form;
    private readonly QueryPolicy _policy;
    private readonly TopResults _top;
    private readonly ResultKey? _cursor;
    private readonly long _upper;

    private QueryWalk(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy)
    {
        _reader = reader;
        _query = query;
        _form = form;
        _policy = policy;
        _top = new TopResults(query.Limit + 1);
        _cursor = query.Cursor?.After;
        _upper = query.UpperTicks;
    }

    /// <summary>Candidates looked at (the walk's work; a test and diagnostics number).</summary>
    public long Candidates { get; private set; }

    /// <summary>
    /// Runs the walk and returns up to <c>Limit + 1</c> results in order (one more than a page: whether a next page
    /// exists).
    /// </summary>
    public static IReadOnlyList<Collected> Run(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy, CancellationToken cancellationToken, out long candidates)
    {
        var walk = new QueryWalk(reader, query, form, policy);
        walk.Execute(cancellationToken);
        candidates = walk.Candidates;
        return walk._top.Items;
    }

    private void Execute(CancellationToken cancellationToken)
    {
        if (_query.Text.MatchesNothing || _query.AfterTicks > _upper)
        {
            return;
        }

        var leaves = _reader.Leaves
            .Select(context => (Context: context, Info: LeafTimeInfo.Of(context.AtomicReader)))
            .Where(l => l.Context.AtomicReader.NumDocs > 0)
            .OrderByDescending(l => l.Info.MaxTicks)
            .ToList();
        foreach ((AtomicReaderContext context, LeafTimeInfo info) in leaves)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (info.MaxTicks < _query.AfterTicks || _top.Beats(ResultKey.BestAt(Math.Min(info.MaxTicks, _upper))))
            {
                break;
            }

            if (info.MinTicks > _upper)
            {
                continue;
            }

            WalkLeaf(context, info, cancellationToken);
        }
    }

    private void WalkLeaf(AtomicReaderContext context, LeafTimeInfo info, CancellationToken cancellationToken)
    {
        AtomicReader leaf = context.AtomicReader;
        var scan = new LeafScan(this, leaf, context.Ord);
        ICandidates? candidates = _form switch
        {
            FilterForm.FilterDriven => FilterCandidates.Create(leaf, _query),
            FilterForm.ConversationDriven => ConversationCandidates.Create(leaf, _query),
            _ => TermCandidates.Create(leaf, _query),
        };
        if (candidates is null)
        {
            return;
        }

        int maxDoc = leaf.MaxDoc;
        if (candidates.Count <= _policy.SinglePass)
        {
            scan.Range(candidates, 0, maxDoc);
            return;
        }

        int end = maxDoc;
        long window = Math.Max(_policy.MinWindow, maxDoc / 4_096);
        while (end > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = (int)(Math.Max(0, end - window) / LeafTimeInfo.Block * LeafTimeInfo.Block);
            scan.Range(candidates, start, end);
            if (start == 0)
            {
                break;
            }

            long before = info.MaxTicksBefore(start);
            if (before < _query.AfterTicks || _top.Beats(ResultKey.BestAt(Math.Min(before, _upper))))
            {
                break;
            }

            end = start;
            window = Math.Min(2 * window, int.MaxValue);
        }
    }

    /// <summary>Offers one segment's candidates of a doc id range: the filters, the access check, the text, the cursor.</summary>
    private sealed class LeafScan
    {
        private readonly QueryWalk _walk;
        private readonly AtomicReader _leaf;
        private readonly int _ord;
        private readonly IBits? _live;
        private readonly NumericDocValues _ticks;
        private readonly NumericDocValues _convHigh;
        private readonly NumericDocValues _convLow;
        private readonly NumericDocValues _seq;
        private readonly NumericDocValues _senderHigh;
        private readonly NumericDocValues _senderLow;
        private readonly NumericDocValues _idHigh;
        private readonly NumericDocValues _idLow;
        private readonly NumericDocValues _placeholder;

        public LeafScan(QueryWalk walk, AtomicReader leaf, int ord)
        {
            _walk = walk;
            _leaf = leaf;
            _ord = ord;
            _live = leaf.LiveDocs;
            _ticks = Values(leaf, IndexFields.Ticks);
            _convHigh = Values(leaf, IndexFields.ConversationHigh);
            _convLow = Values(leaf, IndexFields.ConversationLow);
            _seq = Values(leaf, IndexFields.Seq);
            // A segment of placeholders only (deleted messages, P20 (dz)) has no sender values: they read as 0.
            _senderHigh = leaf.GetNumericDocValues(IndexFields.SenderHigh) ?? DocValues.EMPTY_NUMERIC;
            _senderLow = leaf.GetNumericDocValues(IndexFields.SenderLow) ?? DocValues.EMPTY_NUMERIC;
            _idHigh = Values(leaf, IndexFields.IdHigh);
            _idLow = Values(leaf, IndexFields.IdLow);
            _placeholder = IndexFields.PlaceholderMarks(leaf);
        }

        public void Range(ICandidates candidates, int from, int to)
        {
            CompiledQuery query = _walk._query;
            TopResults top = _walk._top;
            var matcher = new ClauseMatcher(_leaf, query);
            foreach (int doc in candidates.Range(from, to))
            {
                _walk.Candidates++;
                if (_live is not null && !_live.Get(doc))
                {
                    continue;
                }

                // A deleted message's placeholder matches no text, but without text every document matches.
                if (query.Text.IsEmpty && _placeholder.Get(doc) != 0)
                {
                    continue;
                }

                long t = _ticks.Get(doc);
                if (t < query.AfterTicks || t > _walk._upper || top.Beats(ResultKey.BestAt(t)))
                {
                    continue;
                }

                // The authorization check (T10): every form's candidates pass it, so no form can return a document
                // outside the scopes or below a frontier.
                if (!query.Scopes.Allows(_convHigh.Get(doc), _convLow.Get(doc), _seq.Get(doc)))
                {
                    continue;
                }

                if (query.Senders is not null && !query.Senders.Contains((_senderHigh.Get(doc), _senderLow.Get(doc))))
                {
                    continue;
                }

                int matchClass = matcher.Match(doc);
                if (matchClass == MatchClass.None)
                {
                    continue;
                }

                var key = new ResultKey(t, matchClass, _idHigh.Get(doc), _idLow.Get(doc));
                if (_walk._cursor is ResultKey cursor && ResultKey.Compare(key, cursor) <= 0)
                {
                    continue;
                }

                top.Offer(new Collected(key, _ord, doc));
            }
        }

        private static NumericDocValues Values(AtomicReader leaf, string field) =>
            leaf.GetNumericDocValues(field) ?? throw new InvalidOperationException($"The index segment has no '{field}' doc values.");
    }
}

/// <summary>A segment's candidate documents for one form, readable range by range in ascending doc id order.</summary>
internal interface ICandidates
{
    /// <summary>About how many candidates the segment has (decides between one forward pass and backward windows).</summary>
    long Count { get; }

    /// <summary>The candidates in [<paramref name="from"/>, <paramref name="to"/>), ascending.</summary>
    IEnumerable<int> Range(int from, int to);
}

/// <summary>Term-driven: the rarest clause's stem postings (typo alternatives included), or every document without text.</summary>
internal sealed class TermCandidates : ICandidates
{
    private readonly AtomicReader _leaf;
    private readonly string[]? _driving;

    private TermCandidates(AtomicReader leaf, string[]? driving, long count)
    {
        _leaf = leaf;
        _driving = driving;
        Count = count;
    }

    public long Count { get; }

    public static TermCandidates? Create(AtomicReader leaf, CompiledQuery query)
    {
        if (query.Text.IsEmpty)
        {
            return new TermCandidates(leaf, null, leaf.MaxDoc);
        }

        var lookup = new TermLookup(leaf, IndexFields.Stem);
        string[]? best = null;
        long bestCount = long.MaxValue;
        foreach (string[] stems in DrivingChoices(query))
        {
            long count = stems.Sum(s => (long)lookup.DocFreq(s));
            if (count < bestCount)
            {
                best = stems;
                bestCount = count;
            }
        }

        return bestCount == 0 || best is null ? null : new TermCandidates(leaf, best, bestCount);
    }

    /// <summary>
    /// The stems each clause could drive with: a single token its stem and typo alternatives (a superset of its exact
    /// matches), a phrase each of its stems.
    /// </summary>
    internal static IEnumerable<string[]> DrivingChoices(CompiledQuery query)
    {
        for (int i = 0; i < query.Text.Clauses.Count; i++)
        {
            QueryClause clause = query.Text.Clauses[i];
            if (clause.IsPhrase)
            {
                foreach (QueryToken token in clause.Tokens)
                {
                    yield return [token.Stem];
                }
            }
            else
            {
                yield return [clause.Tokens[0].Stem, .. query.TypoAlternatives(i)];
            }
        }
    }

    public IEnumerable<int> Range(int from, int to)
    {
        if (_driving is null)
        {
            for (int doc = from; doc < to; doc++)
            {
                yield return doc;
            }

            yield break;
        }

        DocIdSetIterator? docs = Iterator();
        if (docs is null)
        {
            yield break;
        }

        for (int doc = docs.Advance(from); doc < to; doc = docs.NextDoc())
        {
            yield return doc;
        }
    }

    /// <summary>A fresh iterator over the driving postings (null without text or when the segment has none).</summary>
    public DocIdSetIterator? Iterator()
    {
        if (_driving is null)
        {
            return null;
        }

        var lookup = new TermLookup(_leaf, IndexFields.Stem);
        return DocUnion.Of(_driving.Select(lookup.Docs));
    }
}

/// <summary>Filter-driven: a set of the scopes' documents in the segment, leapfrogged with the term-driven candidates.</summary>
internal sealed class FilterCandidates : ICandidates
{
    private readonly FixedBitSet _scoped;
    private readonly TermCandidates? _terms;

    private FilterCandidates(FixedBitSet scoped, TermCandidates? terms, long count)
    {
        _scoped = scoped;
        _terms = terms;
        Count = count;
    }

    public long Count { get; }

    public static FilterCandidates? Create(AtomicReader leaf, CompiledQuery query)
    {
        TermCandidates? terms = query.Text.IsEmpty ? null : TermCandidates.Create(leaf, query);
        if (!query.Text.IsEmpty && terms is null)
        {
            return null;
        }

        var scoped = new FixedBitSet(Math.Max(1, leaf.MaxDoc));
        long count = 0;
        query.Scopes.ForEachConversation(leaf, (_, docs) =>
        {
            for (int doc = docs.NextDoc(); doc != DocIdSetIterator.NO_MORE_DOCS; doc = docs.NextDoc())
            {
                scoped.Set(doc);
                count++;
            }
        });
        return count == 0 ? null : new FilterCandidates(scoped, terms, Math.Min(count, terms?.Count ?? count));
    }

    public IEnumerable<int> Range(int from, int to)
    {
        if (_terms is null)
        {
            foreach (int bit in Bits(_scoped, from, to))
            {
                yield return bit;
            }

            yield break;
        }

        DocIdSetIterator? postings = _terms.Iterator();
        if (postings is null)
        {
            yield break;
        }

        int doc = postings.Advance(from);
        while (doc < to)
        {
            int bit = _scoped.NextSetBit(doc);
            if (bit < 0 || bit >= to)
            {
                yield break;
            }

            if (bit == doc)
            {
                yield return doc;
                doc = postings.NextDoc();
            }
            else
            {
                doc = postings.Advance(bit);
            }
        }
    }

    internal static IEnumerable<int> Bits(FixedBitSet bits, int from, int to)
    {
        int limit = Math.Min(to, bits.Length);
        int doc = from < limit ? bits.NextSetBit(from) : -1;
        while (doc >= 0 && doc < limit)
        {
            yield return doc;
            doc = doc + 1 < limit ? bits.NextSetBit(doc + 1) : -1;
        }
    }
}

/// <summary>
/// Conversation-driven: the scopes' own documents at or above their frontiers, collected once per segment (a doc
/// values read each); each is then checked against the text by the matcher.
/// </summary>
internal sealed class ConversationCandidates : ICandidates
{
    private readonly FixedBitSet _visible;

    private ConversationCandidates(FixedBitSet visible, long count)
    {
        _visible = visible;
        Count = count;
    }

    public long Count { get; }

    public static ConversationCandidates? Create(AtomicReader leaf, CompiledQuery query)
    {
        NumericDocValues? seq = leaf.GetNumericDocValues(IndexFields.Seq);
        if (seq is null)
        {
            return null;
        }

        var visible = new FixedBitSet(Math.Max(1, leaf.MaxDoc));
        long count = 0;
        query.Scopes.ForEachConversation(leaf, (scope, docs) =>
        {
            long frontier = query.Scopes.FrontierOf(query.Scopes.SortedKeys[scope]);
            for (int doc = docs.NextDoc(); doc != DocIdSetIterator.NO_MORE_DOCS; doc = docs.NextDoc())
            {
                if (seq.Get(doc) >= frontier)
                {
                    visible.Set(doc);
                    count++;
                }
            }
        });
        return count == 0 ? null : new ConversationCandidates(visible, count);
    }

    public IEnumerable<int> Range(int from, int to) => FilterCandidates.Bits(_visible, from, to);
}
