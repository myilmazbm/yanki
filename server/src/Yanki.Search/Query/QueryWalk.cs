using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The newest-first walk (docs/m3-measurements.md §1.7, §1.10, §2.9 item 1; P18 (e)): segments by their newest time,
/// each read from its end backwards in doubling windows, stopping as soon as the collected k-th result is better than
/// anything not yet read could be (<see cref="LeafTimeInfo"/>, <see cref="ResultKey.BestAt"/>). The stop is exact for
/// any doc id order; how early it comes depends on how close the order is to time order. The conversation-driven form
/// stops a second way, by counting (<see cref="ScopeCounter"/>, P20 (dz)). Provisional by design (P18 (g)): the window
/// sizes and the single-pass threshold sit in <see cref="QueryPolicy"/>, the form choice in <see cref="FormSelection"/>.
/// </summary>
internal sealed class QueryWalk
{
    private readonly IndexReader _reader;
    private readonly CompiledQuery _query;
    private readonly FilterForm _form;
    private readonly QueryPolicy _policy;
    private readonly QueryWork _work;
    private readonly TopResults _top;
    private readonly ResultKey? _cursor;
    private readonly long _upper;

    private QueryWalk(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy, QueryWork work)
    {
        _reader = reader;
        _query = query;
        _form = form;
        _policy = policy;
        _work = work;
        _top = new TopResults(query.Limit + 1);
        _cursor = query.Cursor?.After;
        _upper = query.UpperTicks;
    }

    /// <summary>
    /// Runs the walk and returns up to <c>Limit + 1</c> results in order (one more than a page: whether a next page
    /// exists). Its work is added to <paramref name="work"/>, which also carries the cancellation.
    /// </summary>
    public static IReadOnlyList<Collected> Run(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy, QueryWork work)
    {
        var walk = new QueryWalk(reader, query, form, policy, work);
        walk.Execute();
        return walk._top.Items;
    }

    private void Execute()
    {
        _work.Check();
        if (_query.Text.MatchesNothing || _query.AfterTicks > _upper)
        {
            return;
        }

        var leaves = _reader.Leaves
            .Where(context => context.AtomicReader.NumDocs > 0)
            .Select(context => (Context: context, Info: LeafTimeInfo.Of(context.AtomicReader)))
            .OrderByDescending(l => l.Info.MaxTicks)
            .ToList();
        using ScopeCounter? counter = _form == FilterForm.ConversationDriven ? new ScopeCounter(_query.Scopes) : null;
        foreach ((AtomicReaderContext context, LeafTimeInfo info) in leaves)
        {
            _work.Check();
            if (info.MaxTicks < _query.AfterTicks || _top.Beats(ResultKey.BestAt(Math.Min(info.MaxTicks, _upper))))
            {
                break;
            }

            // Every visible document of every scope has been read (in this or a newer segment): older segments hold
            // none of them.
            if (counter is { Done: true })
            {
                break;
            }

            // A segment newer than anything that can still be a result (a later page's cursor day, a `before` bound):
            // none of its documents is offered, but the conversation form still counts them, since a scope's visible
            // range is a range of seqs, not of times. A recent message, or an edit or a placeholder re-added at the
            // newest end, would otherwise keep its scope's count from completing and the scope would be read to the
            // end of every older segment.
            if (info.MinTicks > _upper)
            {
                if (counter is not null)
                {
                    _work.Segments++;
                    _ = counter.Collect(context.AtomicReader, _work);
                }

                continue;
            }

            WalkLeaf(context, info, counter);
        }
    }

    private void WalkLeaf(AtomicReaderContext context, LeafTimeInfo info, ScopeCounter? counter)
    {
        AtomicReader leaf = context.AtomicReader;
        _work.Segments++;
        ICandidates? candidates = counter is not null
            ? counter.Collect(leaf, _work)
            : TermCandidates.Create(leaf, _query, _work);
        if (candidates is null)
        {
            return;
        }

        var scan = new LeafScan(this, leaf, context.Ord);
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
            _work.Check();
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
            _ticks = LeafValues.Required(leaf, IndexFields.Ticks);
            _convHigh = LeafValues.Required(leaf, IndexFields.ConversationHigh);
            _convLow = LeafValues.Required(leaf, IndexFields.ConversationLow);
            _seq = LeafValues.Required(leaf, IndexFields.Seq);

            // A segment of placeholders only (deleted messages, P20 (dz)) has no sender values: they read as 0.
            _senderHigh = leaf.GetNumericDocValues(IndexFields.SenderHigh) ?? DocValues.EMPTY_NUMERIC;
            _senderLow = leaf.GetNumericDocValues(IndexFields.SenderLow) ?? DocValues.EMPTY_NUMERIC;
            _idHigh = LeafValues.Required(leaf, IndexFields.IdHigh);
            _idLow = LeafValues.Required(leaf, IndexFields.IdLow);
            _placeholder = IndexFields.PlaceholderMarks(leaf);
        }

        public void Range(ICandidates candidates, int from, int to)
        {
            CompiledQuery query = _walk._query;
            TopResults top = _walk._top;
            QueryWork work = _walk._work;
            var matcher = new ClauseMatcher(_leaf, query);
            foreach (int doc in candidates.Range(from, to))
            {
                work.Candidates++;
                work.Step();
                if (_live is not null && !_live.Get(doc))
                {
                    continue;
                }

                long t = _ticks.Get(doc);
                if (t < query.AfterTicks || t > _walk._upper || top.Beats(ResultKey.BestAt(t)))
                {
                    continue;
                }

                // The authorization check and the visibility rule (T10, P20 (ea)): every form's candidates pass it, so no
                // form can return a document outside the scopes, below a frontier or above an effective last.
                if (!query.Scopes.Allows(_convHigh.Get(doc), _convLow.Get(doc), _seq.Get(doc)))
                {
                    continue;
                }

                // A deleted message's placeholder is never a result, whatever the query's shape (it has no text, but a
                // query without text would otherwise accept it).
                if (_placeholder.Get(doc) != 0)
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
    }
}

/// <summary>
/// A query's work and its cancellation (P20 (ed)): the counters the walk's log line reports, and a check of the token
/// every <see cref="CheckEvery"/> units of work, so a query the api node gave up on stops within a bounded amount of
/// work in every loop (both forms, the candidate collection, the typo expansion). One query, one thread.
/// </summary>
internal sealed class QueryWork(CancellationToken cancellationToken, Action? probe = null)
{
    /// <summary>Units of work (postings, candidates, dictionary terms) between two checks of the token.</summary>
    public const int CheckEvery = 1_024;

    private int _sinceCheck;

    /// <summary>Segments visited.</summary>
    public long Segments { get; set; }

    /// <summary>Term dictionary lookups (driving stems or conversation terms).</summary>
    public long Seeks { get; set; }

    /// <summary>Postings read (driving postings, or the scopes' conversation postings).</summary>
    public long Postings { get; set; }

    /// <summary>Candidates checked (offered to the access check, the filters and the text).</summary>
    public long Candidates { get; set; }

    /// <summary>One unit of work; checks the token every <see cref="CheckEvery"/> units.</summary>
    public void Step()
    {
        if (++_sinceCheck >= CheckEvery)
        {
            Check();
        }
    }

    /// <summary>Checks the token now (between segments, windows and scopes).</summary>
    public void Check()
    {
        _sinceCheck = 0;
        probe?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
    }
}

/// <summary>A segment's doc values the walk cannot do without.</summary>
internal static class LeafValues
{
    public static NumericDocValues Required(AtomicReader leaf, string field) =>
        leaf.GetNumericDocValues(field) ?? throw new InvalidOperationException($"The index segment has no '{field}' doc values.");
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
    private readonly QueryWork _work;

    private TermCandidates(AtomicReader leaf, string[]? driving, long count, QueryWork work)
    {
        _leaf = leaf;
        _driving = driving;
        _work = work;
        Count = count;
    }

    public long Count { get; }

    public static TermCandidates? Create(AtomicReader leaf, CompiledQuery query, QueryWork work)
    {
        if (query.Text.IsEmpty)
        {
            return new TermCandidates(leaf, null, leaf.MaxDoc, work);
        }

        var lookup = new TermLookup(leaf, IndexFields.Stem);
        string[]? best = null;
        long bestCount = long.MaxValue;
        foreach (string[] stems in DrivingChoices(query))
        {
            work.Seeks += stems.Length;
            long count = stems.Sum(s => (long)lookup.DocFreq(s));
            if (count < bestCount)
            {
                best = stems;
                bestCount = count;
            }
        }

        return bestCount == 0 || best is null ? null : new TermCandidates(leaf, best, bestCount, work);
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
                _work.Postings++;
                yield return doc;
            }

            yield break;
        }

        var lookup = new TermLookup(_leaf, IndexFields.Stem);
        _work.Seeks += _driving.Length;
        DocIdSetIterator? docs = DocUnion.Of(_driving.Select(lookup.Docs));
        if (docs is null)
        {
            yield break;
        }

        for (int doc = docs.Advance(from); doc < to; doc = docs.NextDoc())
        {
            _work.Postings++;
            yield return doc;
        }
    }
}

/// <summary>A segment's candidates collected beforehand, ascending (the conversation-driven form's).</summary>
internal sealed class SortedCandidates(List<int> docs) : ICandidates
{
    public long Count => docs.Count;

    public IEnumerable<int> Range(int from, int to)
    {
        int i = docs.BinarySearch(from);
        for (i = i < 0 ? ~i : i; i < docs.Count && docs[i] < to; i++)
        {
            yield return docs[i];
        }
    }
}

/// <summary>
/// The conversation-driven form (P20 (dz); the measured form, <c>server/tools/Yanki.SearchBench/QueryEngine.cs</c>
/// <c>ConversationDriven</c>): per segment, newest first, each scope still open is looked up in the segment's
/// conversation terms and its postings are read from the segment's end backwards in growing windows; every document the
/// scope's visibility rule admits (<see cref="ScopeFilter.Visible"/>: its seq range less the node's open gaps) is a
/// candidate and, for a countable scope, counts its seq once. A gap seq is neither a candidate nor counted: the target
/// (<see cref="ScopeFilter.CountOf"/>) leaves it out. A scope whose count is complete has had every seq of its range read, so it is not looked up again in
/// older segments; the walk ends when no scope is open.
/// </summary>
/// <remarks>
/// <para><b>Exact whatever the order.</b> Nothing here assumes that doc id order is seq order: an edit or a deletion
/// re-adds a document at the newest end, the feed may deliver two rows of a conversation out of seq order. The count is
/// of distinct seqs (a bit per seq of the range), so it completes only once every seq of the range has been seen, in
/// whatever order; a document outside the visible range is never counted. When the index lacks a seq of the range (the
/// invariant is broken), the scope's count never completes and it is read to the end of every visited segment, as an
/// uncountable scope is: slower, never wrong. Two live documents with the same seq count once: both are candidates when
/// read, but the count may complete before the second is read. That needs a fault (the index then disagrees with SQL,
/// which holds one message per seq), or a seq placeholder beside a real row: a placeholder the repair wrote for a seq SQL
/// had no row for (<see cref="IndexFields.SeqPlaceholder"/>) cannot meet a real row later, because SQL never gains
/// a row with an old seq (the seq is taken under the conversation's lock in the transaction that inserts the row, and
/// the repair reads after a later seq of the conversation was committed).</para>
/// <para><b>Memory.</b> The seq bits come from one pooled array, at most <see cref="MaxWords"/> words for a query
/// (16.7 million seqs): a scope that does not fit is read like an uncountable one. The conversation form is chosen for
/// few visible documents, so the budget is far above what a chosen query needs.</para>
/// </remarks>
internal sealed class ScopeCounter : IDisposable
{
    /// <summary>Most 64-bit words of seq bits one query uses (2 MiB).</summary>
    public const int MaxWords = 1 << 18;

    /// <summary>Below this many postings of a scope in a segment, they are read forward once instead of in windows.</summary>
    private const int SmallConversation = 256;

    private readonly ScopeFilter _scopes;
    private readonly long[] _remaining;
    private readonly int[] _offset;
    private readonly List<int> _open;
    private readonly List<int> _candidates = [];
    private long[]? _bits;

    public ScopeCounter(ScopeFilter scopes)
    {
        _scopes = scopes;
        _remaining = new long[scopes.Count];
        _offset = new int[scopes.Count];
        _open = new List<int>(scopes.Count);
        int[] order = scopes.SortedOrder;
        long words = 0;
        for (int p = 0; p < order.Length; p++)
        {
            int scope = order[p];
            long count = scopes.CountOf(scope);
            long need = (scopes.SpanOf(scope) / 64) + 1; // Not (span + 63) / 64: a last seq near long.MaxValue would overflow.
            if (scopes.Countable(scope) && count == 0)
            {
                continue; // Nothing visible: done before the first segment.
            }

            if (scopes.Countable(scope) && words + need <= MaxWords)
            {
                _remaining[scope] = count;
                _offset[scope] = (int)words;
                words += need;
            }
            else
            {
                _remaining[scope] = -1; // Not counted: read to the end of every visited segment.
            }

            _open.Add(p);
        }

        if (words > 0)
        {
            _bits = System.Buffers.ArrayPool<long>.Shared.Rent((int)words);
            Array.Clear(_bits, 0, (int)words);
        }
    }

    /// <summary>Every scope has had its whole range read: no older segment can hold a visible document.</summary>
    public bool Done => _open.Count == 0;

    /// <summary>Collects one segment's candidates of the open scopes; null when it has none.</summary>
    public SortedCandidates? Collect(AtomicReader leaf, QueryWork work)
    {
        _candidates.Clear();
        Terms? terms = leaf.GetTerms(IndexFields.Conversation);
        if (terms is null)
        {
            return null;
        }

        NumericDocValues seq = LeafValues.Required(leaf, IndexFields.Seq);
        TermsEnum termsEnum = terms.GetEnumerator();
        BytesRef[] sorted = _scopes.SortedTerms;
        int[] order = _scopes.SortedOrder;
        IBits? live = leaf.LiveDocs;
        DocsEnum? reuse = null;
        int kept = 0;
        for (int i = 0; i < _open.Count; i++)
        {
            int p = _open[i];
            work.Check();
            work.Seeks++;
            if (!termsEnum.SeekExact(sorted[p]) || !Read(termsEnum, order[p], seq, live, leaf.MaxDoc, ref reuse, work))
            {
                _open[kept++] = p;
            }
        }

        _open.RemoveRange(kept, _open.Count - kept);
        if (_candidates.Count == 0)
        {
            return null;
        }

        _candidates.Sort();
        return new SortedCandidates(_candidates);
    }

    public void Dispose()
    {
        if (_bits is not null)
        {
            System.Buffers.ArrayPool<long>.Shared.Return(_bits);
            _bits = null;
        }
    }

    /// <summary>Reads one scope's postings of the segment; true when its count is complete.</summary>
    private bool Read(TermsEnum termsEnum, int scope, NumericDocValues seq, IBits? live, int maxDoc, ref DocsEnum? reuse, QueryWork work)
    {
        long from = _scopes.CountFrom(scope);
        long last = _scopes.LastOf(scope);
        SearchableSeqs? gaps = _scopes.GapsOf(scope);
        if (_remaining[scope] < 0)
        {
            reuse = termsEnum.Docs(live, reuse, DocsFlags.NONE);
            for (int doc = reuse.NextDoc(); doc != DocIdSetIterator.NO_MORE_DOCS; doc = reuse.NextDoc())
            {
                work.Postings++;
                work.Step();
                long q = seq.Get(doc);
                if (q >= from && q <= last && gaps?.InGap(q) != true)
                {
                    _candidates.Add(doc);
                }
            }

            return false;
        }

        int docFreq = termsEnum.DocFreq;
        int end = maxDoc;
        long window = docFreq <= SmallConversation ? end : Math.Max(LeafTimeInfo.Block * 4L, (long)end / docFreq * 64);
        long[] bits = _bits!;
        int offset = _offset[scope];
        while (end > 0)
        {
            int start = (int)Math.Max(0, end - window);
            reuse = termsEnum.Docs(live, reuse, DocsFlags.NONE);
            for (int doc = start == 0 ? reuse.NextDoc() : reuse.Advance(start); doc < end; doc = reuse.NextDoc())
            {
                work.Postings++;
                work.Step();
                long q = seq.Get(doc);
                if (q < from || q > last || gaps?.InGap(q) == true)
                {
                    continue; // Not visible: neither a candidate nor counted (a gap seq is left out of the target).
                }

                long bit = q - from;
                ref long word = ref bits[offset + (int)(bit >> 6)];
                long mask = 1L << (int)(bit & 63);
                _candidates.Add(doc);
                if ((word & mask) != 0)
                {
                    continue; // A second live document of one seq (a fault): a candidate, not counted again.
                }

                word |= mask;
                if (--_remaining[scope] == 0)
                {
                    return true;
                }
            }

            end = start;
            window = Math.Min(2 * window, int.MaxValue);
        }

        return false;
    }
}
