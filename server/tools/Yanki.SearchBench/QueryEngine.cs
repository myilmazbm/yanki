using Lucene.Net.Index;
using Lucene.Net.Queries;
using Lucene.Net.Search;
using Lucene.Net.Util;

namespace Yanki.SearchBench;

/// <summary>
/// The query forms under test. Every form answers: the newest <c>k</c> messages that contain the term, belong to
/// one of the user's conversations and have <c>seq &gt;= visible_from_seq</c> of that conversation.
/// <list type="bullet">
/// <item><c>dv</c>: the term's postings drive; each posting is checked against the access list through doc values
/// (conversation id as two 64-bit halves, seq) and a hash map built per query. Segments are visited newest first
/// by their time range and skipped when they cannot beat the k-th result; inside a newest-first segment the scan
/// stops at the first posting older than the k-th result; any other segment is read in windows from its end
/// backwards and stops once nothing before the window can be newer than the k-th result (exact for any order,
/// early when the order is close to time order).</item>
/// <item><c>bitset</c>: the access list drives: a <see cref="TermsFilter"/> over the conversation term gives a bit
/// set per segment (always over the whole segment), intersected with the term's postings by leapfrog; the seq
/// bound through doc values; the same segment order, windows and stops as <c>dv</c>.</item>
/// <item><c>dv-full</c>: <c>dv</c> without any stop or skip (what the layouts' order buys is the difference).</item>
/// <item><c>builtin</c>: Lucene's own sorted search, <see cref="IndexSearcher.Search(Query, Filter, int, Sort)"/>
/// with a FilteredQuery(TermQuery, TermsFilter) and a sort on time; it cannot express the seq bound, so it is a
/// lower bound of its form's cost, and its result can differ.</item>
/// </list>
/// </summary>
internal sealed class QueryEngine(DirectoryReader reader, IReadOnlyList<LeafInfo> leaves)
{
    public static readonly string[] Forms = ["dv", "bitset", "dv-full", "builtin"];

    private readonly LeafInfo[] _newestFirst = [.. leaves.OrderByDescending(l => l.MaxTime)];
    private readonly IndexSearcher _searcher = new(reader);

    public QueryResult Run(string form, string term, AccessProfile access, int k) => form switch
    {
        "dv" => Postings(term, access, k, early: true),
        "dv-full" => Postings(term, access, k, early: false),
        "bitset" => Bitset(term, access, k),
        "builtin" => Builtin(term, access, k),
        _ => throw new ArgumentException($"Unknown form '{form}'."),
    };

    private QueryResult Postings(string term, AccessProfile access, int k, bool early)
    {
        Dictionary<(long, long), long> acl = BuildMap(access);
        var top = new TopTimes(k);
        var counters = new Counters();
        var text = new BytesRef(term);
        foreach (LeafInfo info in early ? _newestFirst : leaves)
        {
            if (early && top.Full && info.MaxTime <= top.Min)
            {
                break;
            }

            counters.Leaves++;
            AtomicReader leaf = reader.Leaves[info.Ord].AtomicReader;
            var scan = new LeafScan(leaf, acl, top, counters);
            if (!early)
            {
                scan.Range(text, 0, leaf.MaxDoc, stopWhenOlder: false, skipOlder: false);
                continue;
            }

            Walk(info, leaf, text, top, counters, (from, to, stopWhenOlder) => scan.Range(text, from, to, stopWhenOlder, skipOlder: true));
        }

        return new QueryResult(top.Sorted(), counters);
    }

    /// <summary>
    /// The early-stopping walk over one segment, shared by both exact forms. A newest-first segment (or one where
    /// the term has few postings) is read forward once; a newest-first read stops at the first posting older than
    /// the k-th result. Any other segment is read in windows from its end backwards: each window seeks the
    /// postings again and jumps to its start with the skip list, and the walk stops once the k-th result is at
    /// least as new as the largest time before the window (<see cref="LeafInfo.MaxTimeBefore"/>). That test is
    /// exact for any order inside the segment; how early it fires depends on how close the order is to time order.
    /// </summary>
    private static void Walk(LeafInfo info, AtomicReader leaf, BytesRef text, TopTimes top, Counters counters, Action<int, int, bool> range)
    {
        if (info.NewestFirst || DocFreq(leaf, text) <= SmallPostings)
        {
            range(0, leaf.MaxDoc, info.NewestFirst);
            return;
        }

        int end = leaf.MaxDoc;
        long window = Math.Max(4_096, leaf.MaxDoc / 4_096);
        while (end > 0)
        {
            int start = (int)Math.Max(0, (end - window) / LeafInfo.Block * LeafInfo.Block);
            counters.Windows++;
            range(start, end, false);
            if (top.Full && info.MaxTimeBefore(start) <= top.Min)
            {
                break;
            }

            end = start;
            window = Math.Min(2 * window, int.MaxValue);
        }
    }

    /// <summary>Reads one segment's postings of a term over a doc id range and offers accepted documents.</summary>
    private sealed class LeafScan(AtomicReader leaf, Dictionary<(long, long), long> acl, TopTimes top, Counters counters)
    {
        private readonly NumericDocValues _high = leaf.GetNumericDocValues(Fields.ConversationHigh);
        private readonly NumericDocValues _low = leaf.GetNumericDocValues(Fields.ConversationLow);
        private readonly NumericDocValues _seq = leaf.GetNumericDocValues(Fields.Seq);
        private readonly NumericDocValues _time = leaf.GetNumericDocValues(Fields.Time);

        public void Range(BytesRef text, int from, int to, bool stopWhenOlder, bool skipOlder)
        {
            DocsEnum? docs = Docs(leaf, text);
            if (docs is null)
            {
                return;
            }

            int doc = from == 0 ? docs.NextDoc() : docs.Advance(from);
            for (; doc < to; doc = docs.NextDoc())
            {
                counters.Postings++;
                long t = _time.Get(doc);
                if (skipOlder && top.Full && t <= top.Min)
                {
                    if (stopWhenOlder)
                    {
                        return;
                    }

                    continue;
                }

                if (!acl.TryGetValue((_high.Get(doc), _low.Get(doc)), out long bound) || _seq.Get(doc) < bound)
                {
                    continue;
                }

                counters.Accepted++;
                top.Offer(t);
            }
        }
    }

    private QueryResult Bitset(string term, AccessProfile access, int k)
    {
        Dictionary<(long, long), long> acl = BuildMap(access);
        var filter = new TermsFilter(Fields.Conversation, [.. access.Conversations.Select(c => new BytesRef(Fields.Hex(c)))]);
        var top = new TopTimes(k);
        var counters = new Counters();
        var text = new BytesRef(term);
        foreach (LeafInfo info in _newestFirst)
        {
            if (top.Full && info.MaxTime <= top.Min)
            {
                break;
            }

            counters.Leaves++;
            AtomicReaderContext context = reader.Leaves[info.Ord];
            AtomicReader leaf = context.AtomicReader;
            if (Docs(leaf, text) is null)
            {
                continue;
            }

            // The filter's bit set covers the whole segment (TermsFilter cannot build part of one); the walk then
            // reads it window by window like the dv form.
            DocIdSet? allowedSet = filter.GetDocIdSet(context, leaf.LiveDocs);
            if (allowedSet is null)
            {
                continue;
            }

            var scan = new BitsetScan(leaf, allowedSet, acl, top, counters);
            Walk(info, leaf, text, top, counters, (from, to, stopWhenOlder) => scan.Range(text, from, to, stopWhenOlder));
        }

        return new QueryResult(top.Sorted(), counters);
    }

    /// <summary>Leapfrogs one segment's postings of a term with the filter's bit set over a doc id range.</summary>
    private sealed class BitsetScan(AtomicReader leaf, DocIdSet allowedSet, Dictionary<(long, long), long> acl, TopTimes top, Counters counters)
    {
        private readonly NumericDocValues _high = leaf.GetNumericDocValues(Fields.ConversationHigh);
        private readonly NumericDocValues _low = leaf.GetNumericDocValues(Fields.ConversationLow);
        private readonly NumericDocValues _seq = leaf.GetNumericDocValues(Fields.Seq);
        private readonly NumericDocValues _time = leaf.GetNumericDocValues(Fields.Time);

        public void Range(BytesRef text, int from, int to, bool stopWhenOlder)
        {
            DocsEnum? docs = Docs(leaf, text);
            DocIdSetIterator? allowed = allowedSet.GetIterator();
            if (docs is null || allowed is null)
            {
                return;
            }

            int doc = from == 0 ? docs.NextDoc() : docs.Advance(from);
            int other = -1;
            while (doc < to)
            {
                counters.Postings++;
                if (other < doc)
                {
                    other = allowed.Advance(doc);
                    if (other >= to)
                    {
                        return;
                    }
                }

                if (other > doc)
                {
                    doc = docs.Advance(other);
                    continue;
                }

                long t = _time.Get(doc);
                if (top.Full && t <= top.Min)
                {
                    if (stopWhenOlder)
                    {
                        return;
                    }

                    doc = docs.NextDoc();
                    continue;
                }

                if (acl.TryGetValue((_high.Get(doc), _low.Get(doc)), out long bound) && _seq.Get(doc) >= bound)
                {
                    counters.Accepted++;
                    top.Offer(t);
                }

                doc = docs.NextDoc();
            }
        }
    }

    private QueryResult Builtin(string term, AccessProfile access, int k)
    {
        var filter = new TermsFilter(Fields.Conversation, [.. access.Conversations.Select(c => new BytesRef(Fields.Hex(c)))]);
        var query = new FilteredQuery(new TermQuery(new Term(Fields.Body, term)), filter);
        TopFieldDocs hits = _searcher.Search(query, null, k, Fields.NewestFirst());
        long[] times = [.. hits.ScoreDocs.Select(d => ((J2N.Numerics.Number)((FieldDoc)d).Fields[0]).ToInt64())];
        return new QueryResult(times, new Counters { Accepted = hits.TotalHits, Leaves = reader.Leaves.Count });
    }

    /// <summary>Below this many postings in a segment, one forward read is cheaper than seeking windows.</summary>
    private const int SmallPostings = 4_096;

    private static int DocFreq(AtomicReader leaf, BytesRef text)
    {
        TermsEnum? termsEnum = leaf.GetTerms(Fields.Body)?.GetEnumerator();
        return termsEnum is not null && termsEnum.SeekExact(text) ? termsEnum.DocFreq : 0;
    }

    private static DocsEnum? Docs(AtomicReader leaf, BytesRef text)
    {
        Terms? terms = leaf.GetTerms(Fields.Body);
        if (terms is null)
        {
            return null;
        }

        TermsEnum termsEnum = terms.GetEnumerator();
        return termsEnum.SeekExact(text) ? termsEnum.Docs(leaf.LiveDocs, null, DocsFlags.NONE) : null;
    }

    private static Dictionary<(long, long), long> BuildMap(AccessProfile access)
    {
        var map = new Dictionary<(long, long), long>(access.Conversations.Length);
        for (int i = 0; i < access.Conversations.Length; i++)
        {
            map[Fields.Split(access.Conversations[i])] = access.FromSeq[i];
        }

        return map;
    }
}

internal sealed class Counters
{
    public long Leaves { get; set; }

    public long Postings { get; set; }

    public long Windows { get; set; }

    public long Accepted { get; set; }
}

internal sealed record QueryResult(long[] Times, Counters Counters)
{
    /// <summary>A short fingerprint of the result list (times are unique per message in this corpus).</summary>
    public string Signature()
    {
        ulong h = 1469598103934665603UL;
        foreach (long t in Times)
        {
            h = (h ^ (ulong)t) * 1099511628211UL;
        }

        return $"{Times.Length}:{h:x16}";
    }
}

/// <summary>The k largest times seen, as a min-heap.</summary>
internal sealed class TopTimes(int k)
{
    private readonly long[] _heap = new long[k];
    private int _count;

    public bool Full => _count == _heap.Length;

    public long Min => _heap[0];

    public void Offer(long value)
    {
        if (_count < _heap.Length)
        {
            int i = _count++;
            _heap[i] = value;
            while (i > 0 && _heap[(i - 1) / 2] > _heap[i])
            {
                (_heap[(i - 1) / 2], _heap[i]) = (_heap[i], _heap[(i - 1) / 2]);
                i = (i - 1) / 2;
            }

            return;
        }

        if (value <= _heap[0])
        {
            return;
        }

        _heap[0] = value;
        int at = 0;
        while (true)
        {
            int left = (2 * at) + 1;
            int right = left + 1;
            int smallest = at;
            if (left < _count && _heap[left] < _heap[smallest])
            {
                smallest = left;
            }

            if (right < _count && _heap[right] < _heap[smallest])
            {
                smallest = right;
            }

            if (smallest == at)
            {
                break;
            }

            (_heap[at], _heap[smallest]) = (_heap[smallest], _heap[at]);
            at = smallest;
        }
    }

    public long[] Sorted() => [.. _heap.Take(_count).OrderByDescending(t => t)];
}
