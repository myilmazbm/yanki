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
/// <remarks>
/// <para><b>Which documents are looked at</b> (m3-search-speed). A document is offered to the scan's checks only when it
/// satisfies the query's <see cref="Requirements"/>: it holds every clause's stem (or a typo alternative, or for a quoted
/// word its exact form) and, with <c>from</c>, one of the senders. The term form reads them as a leapfrog
/// <see cref="Conjunction"/> led by the rarest requirement; the conversation form reads a window's visible documents of
/// the scopes (counting them) and keeps those the conjunction holds. Every result satisfies every requirement, and every
/// offered document passes the same checks as before (the scopes and the visibility rule, the placeholder, the time and
/// sender filters, the clause matcher, the cursor), so the set a window offers is a superset of its results and the
/// collected top is the same as when every document was offered.</para>
/// <para><b>Windows.</b> The conversation form collects a window's scope postings when it reads the window, not the whole
/// segment first, so a page that fills in the newest window of a segment stops there however many visible documents the
/// segment holds. Counting reads only what it has read: a scope's count completes only once every seq of its range was
/// seen, wherever the walk stopped before.</para>
/// <para><b>Side by side.</b> A term-form walk that has done <see cref="QueryPolicy.ParallelAfter"/> units of work without
/// stopping is reading most of the index (rare matches, or a conjunction that matches nothing, which only reading every
/// lead posting can prove); it reads its next segments in batches of <see cref="QueryPolicy.Parallelism"/> on several
/// threads (<see cref="WalkSideBySide"/>). The conversation form stays on one thread (its count is shared).</para>
/// </remarks>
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
    private readonly Requirements _requirements;
    private readonly Requirements[]? _alternatives;

    private QueryWalk(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy, QueryWork work, IReadOnlyList<Collected>? strict, Requirements? requirements)
    {
        _reader = reader;
        _query = query;
        _form = form;
        _policy = policy;
        _work = work;
        _top = new TopResults(query.Limit + 1);
        _cursor = query.Cursor?.After;
        _upper = query.UpperTicks;
        _requirements = requirements ?? Requirements.Of(query);
        _ = _requirements.LeadCount(reader); // orders them rarest first
        if (strict is not null)
        {
            if (!query.Typo || query.Cursor is not null || strict.Count > query.Limit)
            {
                throw new ArgumentException("Known strict results seed only the first page of a typo-tolerant list, from a strict walk that ran to the end.", nameof(strict));
            }

            _alternatives = Requirements.AlternativesOnly(query);
            foreach (Requirements alternative in _alternatives)
            {
                _ = alternative.LeadCount(reader);
            }

            foreach (Collected known in strict)
            {
                _top.Offer(known);
            }
        }
    }

    /// <summary>
    /// Runs the walk and returns up to <c>Limit + 1</c> results in order (one more than a page: whether a next page
    /// exists). Its work is added to <paramref name="work"/>, which also carries the cancellation.
    /// </summary>
    /// <param name="reader">The reader.</param>
    /// <param name="query">The query.</param>
    /// <param name="form">The filter form.</param>
    /// <param name="policy">The windows.</param>
    /// <param name="work">The work counters and the cancellation.</param>
    /// <param name="strict">
    /// For the first page of a typo-tolerant list (K9: asked only when the strict list had fewer results than a page):
    /// the strict walk's results on the same reader, which are then all its results, since a walk that collects fewer
    /// than a page never stops early. They are the list's results of the exact and stemmed classes (a document whose
    /// every clause matches exactly or by stem gets the same class in both lists), so the walk only looks for the
    /// others, the documents matching some clause only by a typo alternative: in the term form it reads, per clause with
    /// alternatives, the conjunction led by those alternatives instead of the clause's stem.
    /// </param>
    /// <param name="requirements">The query's requirements when the caller has made and ordered them already (the form selection reads their counts).</param>
    public static IReadOnlyList<Collected> Run(IndexReader reader, CompiledQuery query, FilterForm form, QueryPolicy policy, QueryWork work, IReadOnlyList<Collected>? strict = null, Requirements? requirements = null)
    {
        var walk = new QueryWalk(reader, query, form, policy, work, strict, requirements);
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
        var batch = new List<(AtomicReaderContext Context, LeafTimeInfo Info)>();
        for (int i = 0; i < leaves.Count; i++)
        {
            (AtomicReaderContext context, LeafTimeInfo info) = leaves[i];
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
                    _ = counter.Enter(context.AtomicReader, _work)?.Collect(0, context.AtomicReader.MaxDoc, _work);
                }

                continue;
            }

            // A term-form walk that has already done a lot of work without filling its page is reading most of the
            // index (rare matches, or none: a conjunction of common words): its next segments are walked side by side.
            if (counter is null && _policy.Parallelism > 1 && _work.Postings + _work.Advances >= _policy.ParallelAfter)
            {
                batch.Clear();
                for (; i < leaves.Count && batch.Count < _policy.Parallelism; i++)
                {
                    if (leaves[i].Info.MaxTicks < _query.AfterTicks || _top.Beats(ResultKey.BestAt(Math.Min(leaves[i].Info.MaxTicks, _upper))))
                    {
                        break;
                    }

                    if (leaves[i].Info.MinTicks <= _upper)
                    {
                        batch.Add(leaves[i]);
                    }
                }

                WalkSideBySide(batch);
                i--;
                continue;
            }

            WalkLeaf(context, info, counter, _top, _work);
        }
    }

    /// <summary>
    /// Walks <paramref name="batch"/>'s segments on several threads, each into its own copy of the collected results (so
    /// each stops as early as the results so far allow) and with its own work counters, then merges what each found in
    /// its segment. Every result of a segment is in its copy's top or beaten there by results that also reach the merged
    /// top, so the merged top is the one a walk of the segments one after the other would collect.
    /// </summary>
    private void WalkSideBySide(List<(AtomicReaderContext Context, LeafTimeInfo Info)> batch)
    {
        var tops = new TopResults[batch.Count];
        var works = new QueryWork[batch.Count];
        for (int b = 0; b < batch.Count; b++)
        {
            tops[b] = _top.Copy();
            works[b] = _work.Fork();
        }

        try
        {
            Parallel.For(0, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = _policy.Parallelism }, b =>
                WalkLeaf(batch[b].Context, batch[b].Info, null, tops[b], works[b]));
        }
        catch (AggregateException failed) when (failed.InnerExceptions.Count > 0)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed.InnerExceptions[0]).Throw();
        }
        finally
        {
            foreach (QueryWork work in works)
            {
                _work.Join(work);
            }
        }

        for (int b = 0; b < batch.Count; b++)
        {
            // What the copy held already (results of earlier segments, and the known strict results of a typo list,
            // which can lie in this segment) is in the merged top or was beaten there.
            int ord = batch[b].Context.Ord;
            foreach (Collected found in tops[b].Items)
            {
                if (found.Leaf == ord && !_top.Items.Any(held => held.Leaf == ord && held.Doc == found.Doc))
                {
                    _top.Offer(found);
                }
            }
        }
    }

    private void WalkLeaf(AtomicReaderContext context, LeafTimeInfo info, ScopeCounter? counter, TopResults top, QueryWork work)
    {
        AtomicReader leaf = context.AtomicReader;
        work.Segments++;
        var requirements = SegmentRequirements.Create(leaf, _requirements, work);
        ScopeCounter.SegmentScopes? scopes = null;
        SegmentRequirements[]? alternatives = null;
        long count;
        if (counter is null)
        {
            if (requirements.Impossible)
            {
                return;
            }

            count = requirements.LeadCount;
            if (_alternatives is not null)
            {
                alternatives = [.. _alternatives.Select(a => SegmentRequirements.Create(leaf, a, work)).Where(a => !a.Impossible)];
                if (alternatives.Length == 0)
                {
                    return;
                }

                count = alternatives.Sum(a => a.LeadCount);
            }
        }
        else
        {
            scopes = counter.Enter(leaf, work);
            if (scopes is null)
            {
                return;
            }

            count = scopes.Count;
        }

        var scan = new LeafScan(this, leaf, context.Ord, requirements, scopes, alternatives, top, work);
        int maxDoc = leaf.MaxDoc;
        if (count <= _policy.SinglePass)
        {
            scan.Window(0, maxDoc);
            return;
        }

        int end = maxDoc;
        long window = Math.Max(_policy.MinWindow, maxDoc / 4_096);
        while (end > 0)
        {
            work.Check();
            int start = (int)(Math.Max(0, end - window) / LeafTimeInfo.Block * LeafTimeInfo.Block);
            scan.Window(start, end);
            if (start == 0 || counter is { Done: true })
            {
                break;
            }

            long before = info.MaxTicksBefore(start);
            if (before < _query.AfterTicks || top.Beats(ResultKey.BestAt(Math.Min(before, _upper))))
            {
                break;
            }

            end = start;
            window = Math.Min(2 * window, int.MaxValue);
        }
    }

    /// <summary>Offers one segment's documents of a doc id range: the filters, the access check, the text, the cursor.</summary>
    private sealed class LeafScan
    {
        private readonly QueryWalk _walk;
        private readonly AtomicReader _leaf;
        private readonly int _ord;
        private readonly SegmentRequirements _requirements;
        private readonly ScopeCounter.SegmentScopes? _scopes;
        private readonly SegmentRequirements[]? _alternatives;
        private readonly List<int> _union = [];
        private readonly TopResults _top;
        private readonly QueryWork _work;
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
        private ClauseMatcher? _matcher;

        public LeafScan(QueryWalk walk, AtomicReader leaf, int ord, SegmentRequirements requirements, ScopeCounter.SegmentScopes? scopes, SegmentRequirements[]? alternatives, TopResults top, QueryWork work)
        {
            _top = top;
            _work = work;
            _walk = walk;
            _leaf = leaf;
            _ord = ord;
            _requirements = requirements;
            _scopes = scopes;
            _alternatives = alternatives;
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

        /// <summary>Reads the window [<paramref name="from"/>, <paramref name="to"/>) and offers its candidates.</summary>
        public void Window(int from, int to)
        {
            QueryWork work = _work;
            _matcher = null; // forward-only iterators: a window before the last one needs new ones
            if (_scopes is not null)
            {
                // The conversation form: the window's visible documents of the scopes (counted), then those the
                // requirements hold, by leapfrog over the two ascending lists.
                List<int> candidates = _scopes.Collect(from, to, work);
                if (candidates.Count == 0 || _requirements.Impossible)
                {
                    return;
                }

                Conjunction? required = _requirements.Open(work, leads: false);
                if (required is null)
                {
                    foreach (int doc in candidates)
                    {
                        Offer(doc);
                    }

                    return;
                }

                int i = 0;
                while (i < candidates.Count)
                {
                    int doc = candidates[i];
                    int at = required.Check(doc);
                    if (at == doc)
                    {
                        Offer(doc);
                        i++;
                    }
                    else if (at == DocIdSetIterator.NO_MORE_DOCS)
                    {
                        return;
                    }
                    else
                    {
                        i = Next(candidates, i + 1, at);
                    }
                }

                return;
            }

            if (_alternatives is not null)
            {
                // The typo-tolerant list's documents outside the known strict ones: the union of the conjunctions led
                // by each clause's alternatives, ascending and each document once.
                _union.Clear();
                foreach (SegmentRequirements alternative in _alternatives)
                {
                    Conjunction led = alternative.Open(work, leads: true)!;
                    for (int doc = led.Next(from, to); doc < to; doc = led.Next(doc + 1, to))
                    {
                        _union.Add(doc);
                    }
                }

                _union.Sort();
                int last = -1;
                foreach (int doc in _union)
                {
                    if (doc != last)
                    {
                        Offer(doc);
                        last = doc;
                    }
                }

                return;
            }

            Conjunction? conjunction = _requirements.Open(work, leads: true);
            if (conjunction is null)
            {
                for (int doc = from; doc < to; doc++)
                {
                    work.Postings++;
                    work.Step();
                    Offer(doc);
                }

                return;
            }

            for (int doc = conjunction.Next(from, to); doc < to; doc = conjunction.Next(doc + 1, to))
            {
                Offer(doc);
            }
        }

        /// <summary>The first index at or after <paramref name="i"/> whose doc id is at least <paramref name="target"/>.</summary>
        private static int Next(List<int> sorted, int i, int target)
        {
            int index = sorted.BinarySearch(i, sorted.Count - i, target, null);
            return index < 0 ? ~index : index;
        }

        private void Offer(int doc)
        {
            CompiledQuery query = _walk._query;
            TopResults top = _top;
            QueryWork work = _work;
            work.Candidates++;
            work.Step();
            if (_live is not null && !_live.Get(doc))
            {
                return;
            }

            long t = _ticks.Get(doc);
            if (t < query.AfterTicks || t > _walk._upper || top.Beats(ResultKey.BestAt(t)))
            {
                return;
            }

            // The authorization check and the visibility rule (T10, P20 (ea)): every form's candidates pass it, so no
            // form can return a document outside the scopes, below a frontier or above an effective last.
            if (!query.Scopes.Allows(_convHigh.Get(doc), _convLow.Get(doc), _seq.Get(doc)))
            {
                return;
            }

            // A deleted message's placeholder is never a result, whatever the query's shape (it has no text, but a
            // query without text would otherwise accept it).
            if (_placeholder.Get(doc) != 0)
            {
                return;
            }

            if (query.Senders is not null && !query.Senders.Contains((_senderHigh.Get(doc), _senderLow.Get(doc))))
            {
                return;
            }

            _matcher ??= new ClauseMatcher(_leaf, query);
            int matchClass = _matcher.Match(doc);
            if (matchClass == MatchClass.None)
            {
                return;
            }

            // With the strict results known and collected, only the typo class is looked for.
            if (_walk._alternatives is not null && matchClass != MatchClass.Typo)
            {
                return;
            }

            var key = new ResultKey(t, matchClass, _idHigh.Get(doc), _idLow.Get(doc));
            if (_walk._cursor is ResultKey cursor && ResultKey.Compare(key, cursor) <= 0)
            {
                return;
            }

            top.Offer(new Collected(key, _ord, doc));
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

    /// <summary>
    /// Moves of the requirements' iterators that do not lead the walk: the followers of the term form's conjunction, and
    /// the whole conjunction in the conversation form (m3-search-speed).
    /// </summary>
    public long Advances { get; set; }

    /// <summary>Counters of their own for a part of the walk on another thread, with the same cancellation.</summary>
    public QueryWork Fork() => new(cancellationToken, probe);

    /// <summary>Adds a fork's counters.</summary>
    public void Join(QueryWork fork)
    {
        Segments += fork.Segments;
        Seeks += fork.Seeks;
        Postings += fork.Postings;
        Candidates += fork.Candidates;
        Advances += fork.Advances;
    }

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

/// <summary>
/// The conversation-driven form (P20 (dz); the measured form, <c>server/tools/Yanki.SearchBench/QueryEngine.cs</c>
/// <c>ConversationDriven</c>): per segment, newest first, each scope still open is looked up once in the segment's
/// conversation terms (<see cref="Enter"/>), and the walk's backward windows read its postings window by window
/// (<see cref="SegmentScopes.Collect"/>); every document the scope's visibility rule admits (<see cref="ScopeFilter.Visible"/>:
/// its seq range less the node's open gaps) is a candidate and, for a countable scope, counts its seq once. A gap seq is
/// neither a candidate nor counted: the target (<see cref="ScopeFilter.CountOf"/>) leaves it out. A scope whose count is
/// complete has had every seq of its range read, so it is not read again in older windows or segments; the walk ends
/// when no scope is open.
/// </summary>
/// <remarks>
/// <para><b>Exact whatever the order.</b> Nothing here assumes that doc id order is seq order: an edit or a deletion
/// re-adds a document at the newest end, the feed may deliver two rows of a conversation out of seq order. The count is
/// of distinct seqs (a bit per seq of the range), so it completes only once every seq of the range has been seen, in
/// whatever order and whatever part of a segment the walk read before it stopped; a document outside the visible range
/// is never counted. When the index lacks a seq of the range (the invariant is broken), the scope's count never
/// completes and it is read to the end of every visited segment, as an uncountable scope is: slower, never wrong. Two
/// live documents with the same seq count once: both are candidates when read, but the count may complete before the
/// second is read. That needs a fault (the index then disagrees with SQL, which holds one message per seq), or a seq
/// placeholder beside a real row: a placeholder the repair wrote for a seq SQL had no row for
/// (<see cref="IndexFields.SeqPlaceholder"/>) cannot meet a real row later, because SQL never gains a row with an old seq
/// (the seq is taken under the conversation's lock in the transaction that inserts the row, and the repair reads after a
/// later seq of the conversation was committed).</para>
/// <para><b>Memory.</b> The seq bits come from one pooled array, at most <see cref="MaxWords"/> words for a query
/// (16.7 million seqs): a scope that does not fit is read like an uncountable one. The conversation form is chosen for
/// few visible documents, so the budget is far above what a chosen query needs.</para>
/// </remarks>
internal sealed class ScopeCounter : IDisposable
{
    /// <summary>Most 64-bit words of seq bits one query uses (2 MiB).</summary>
    public const int MaxWords = 1 << 18;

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

    /// <summary>Looks the open scopes up in one segment; null when none of them has a document there.</summary>
    public SegmentScopes? Enter(AtomicReader leaf, QueryWork work)
    {
        Terms? terms = leaf.GetTerms(IndexFields.Conversation);
        if (terms is null)
        {
            return null;
        }

        TermsEnum termsEnum = terms.GetEnumerator();
        BytesRef[] sorted = _scopes.SortedTerms;
        var present = new List<(int Position, TermState State)>();
        long count = 0;
        foreach (int p in _open)
        {
            work.Check();
            work.Seeks++;
            if (termsEnum.SeekExact(sorted[p]))
            {
                present.Add((p, termsEnum.GetTermState()));
                count += termsEnum.DocFreq;
            }
        }

        return present.Count == 0 ? null : new SegmentScopes(this, leaf, termsEnum, present, count);
    }

    public void Dispose()
    {
        if (_bits is not null)
        {
            System.Buffers.ArrayPool<long>.Shared.Return(_bits);
            _bits = null;
        }
    }

    /// <summary>The open scopes of one segment (<see cref="Enter"/>), read window by window.</summary>
    internal sealed class SegmentScopes
    {
        private readonly ScopeCounter _counter;
        private readonly AtomicReader _leaf;
        private readonly TermsEnum _terms;
        private readonly List<(int Position, TermState State)> _present;
        private readonly NumericDocValues _seq;
        private DocsEnum? _reuse;

        public SegmentScopes(ScopeCounter counter, AtomicReader leaf, TermsEnum terms, List<(int Position, TermState State)> present, long count)
        {
            _counter = counter;
            _leaf = leaf;
            _terms = terms;
            _present = present;
            _seq = LeafValues.Required(leaf, IndexFields.Seq);
            Count = count;
        }

        /// <summary>Postings of the scopes in the segment (deleted documents included).</summary>
        public long Count { get; }

        /// <summary>
        /// The visible documents of the still open scopes in [<paramref name="from"/>, <paramref name="to"/>), ascending,
        /// counted; a scope whose count completes is closed for this and every older window and segment. The list is
        /// reused by the next call.
        /// </summary>
        public List<int> Collect(int from, int to, QueryWork work)
        {
            ScopeCounter counter = _counter;
            List<int> candidates = counter._candidates;
            candidates.Clear();
            int[] order = counter._scopes.SortedOrder;
            BytesRef[] sorted = counter._scopes.SortedTerms;
            IBits? live = _leaf.LiveDocs;
            bool closed = false;
            foreach ((int p, TermState state) in _present)
            {
                int scope = order[p];
                if (counter._remaining[scope] == 0)
                {
                    continue;
                }

                work.Check();
                _terms.SeekExact(sorted[p], state);
                _reuse = _terms.Docs(live, _reuse, DocsFlags.NONE);
                if (counter.Read(_reuse, scope, _seq, from, to, work))
                {
                    closed = true;
                }
            }

            if (closed)
            {
                counter._open.RemoveAll(p => counter._remaining[order[p]] == 0);
            }

            candidates.Sort();
            return candidates;
        }
    }

    /// <summary>Reads one scope's postings in [<paramref name="from"/>, <paramref name="to"/>); true when its count completes.</summary>
    private bool Read(DocsEnum docs, int scope, NumericDocValues seq, int from, int to, QueryWork work)
    {
        long first = _scopes.CountFrom(scope);
        long last = _scopes.LastOf(scope);
        SearchableSeqs? gaps = _scopes.GapsOf(scope);
        bool counted = _remaining[scope] > 0;
        long[]? bits = _bits;
        int offset = _offset[scope];
        for (int doc = from == 0 ? docs.NextDoc() : docs.Advance(from); doc < to; doc = docs.NextDoc())
        {
            work.Postings++;
            work.Step();
            long q = seq.Get(doc);
            if (q < first || q > last || gaps?.InGap(q) == true)
            {
                continue; // Not visible: neither a candidate nor counted (a gap seq is left out of the target).
            }

            _candidates.Add(doc);
            if (!counted)
            {
                continue; // Not counted: read to the end of every visited segment.
            }

            long bit = q - first;
            ref long word = ref bits![offset + (int)(bit >> 6)];
            long mask = 1L << (int)(bit & 63);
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

        return false;
    }
}
