using Lucene.Net.Index;
using Lucene.Net.Queries;
using Lucene.Net.Search;
using Lucene.Net.Util;

namespace Yanki.SearchBench;

internal enum ClauseKind
{
    Term,
    AnyOf,
    Phrase,
}

/// <summary>
/// One part of a query; a query is the AND of its clauses (P10: plain terms and quoted phrases, at most 16 terms).
/// <c>Term</c>: one term of a field (<c>body</c>: folded, unstemmed; <c>stem</c>: stemmed), with the folded surface
/// form as <see cref="ExactTerm"/> when it is a stem (K9 (a): exact matches first among results of the same day).
/// <c>AnyOf</c>: any of several terms (the typo-tolerant second query's expansions). <c>Phrase</c>: body terms at
/// consecutive positions.
/// </summary>
internal sealed record Clause(ClauseKind Kind, string Field, string[] Terms, string? ExactTerm = null)
{
    public static Clause Term(string field, string term, string? exact = null) => new(ClauseKind.Term, field, [term], exact);

    public static Clause AnyOf(string field, string[] terms) => new(ClauseKind.AnyOf, field, terms);

    public static Clause Phrase(string[] terms) => new(ClauseKind.Phrase, Fields.Body, terms);

    public override string ToString() => Kind switch
    {
        ClauseKind.Phrase => "\"" + string.Join(' ', Terms) + "\"",
        ClauseKind.AnyOf => Field + ":(" + string.Join('|', Terms.Take(6)) + (Terms.Length > 6 ? $"|+{Terms.Length - 6}" : string.Empty) + ")",
        _ => Field + ":" + Terms[0] + (ExactTerm is null ? string.Empty : "~" + ExactTerm),
    };
}

/// <summary>
/// The order of results: newest first, ties broken by (conversation number, seq), which is unique per message.
/// With exact-first ordering (K9 (a)) the primary part is the UTC day and the exact flag, so among results of the
/// same day the exact ones come first, each group newest first.
/// </summary>
internal readonly record struct Key(long Primary, long Time, long Tie) : IComparable<Key>
{
    public int CompareTo(Key other) =>
        Primary != other.Primary ? Primary.CompareTo(other.Primary)
        : Time != other.Time ? Time.CompareTo(other.Time)
        : Tie.CompareTo(other.Tie);

    public static bool operator <(Key a, Key b) => a.CompareTo(b) < 0;

    public static bool operator >(Key a, Key b) => a.CompareTo(b) > 0;

    public static bool operator <=(Key a, Key b) => a.CompareTo(b) <= 0;

    public static bool operator >=(Key a, Key b) => a.CompareTo(b) >= 0;
}

/// <summary>
/// One search: clauses, the access list, the page size, the ordering and, for a later page, the cursor (the key of
/// the previous page's last result; results are strictly after it in the order).
/// </summary>
internal sealed record SearchRequest(Clause[] Clauses, AccessProfile Access, int K, bool ExactFirst = false, Key? After = null)
{
    public Key KeyOf(long time, bool exact, long tie) =>
        ExactFirst ? new((time / Fields.DayMs * 2) + (exact ? 1 : 0), time, tie) : new(time, time, tie);

    /// <summary>The largest key a document with this time can have.</summary>
    public Key MaxKey(long time) => ExactFirst ? new((time / Fields.DayMs * 2) + 1, time, long.MaxValue) : new(time, time, long.MaxValue);

    /// <summary>The smallest key a document with this time can have.</summary>
    public Key MinKey(long time) => ExactFirst ? new(time / Fields.DayMs * 2, time, long.MinValue) : new(time, time, long.MinValue);
}

/// <summary>
/// The query forms under test. Every form answers the same question exactly: the first k documents, in the
/// order of <see cref="Key"/>, that match every clause, belong to a scope of the access list with
/// bound &lt;= seq &lt;= last, and (for a later page) come after the cursor.
/// <list type="bullet">
/// <item><c>ref</c>: the reference. The rarest clause's postings drive over every segment, no stop and no skip;
/// every other form must return the same list.</item>
/// <item><c>dv</c>: the term's postings drive (P18 (f), first form). Segments are visited newest first and
/// skipped when they cannot beat the k-th result; a segment is read in windows from its end backwards and the walk
/// stops once nothing before the window can beat the k-th result (per 1,024-document block, the largest time before
/// it). Each posting is checked against the access list through doc values (conversation id as two 64-bit halves,
/// seq) and a hash map built per query.</item>
/// <item><c>dvn</c>: <c>dv</c> with the conversation's dense number as one doc value and an integer map (the
/// search node would keep a conversation id to number map; its lookups are part of the query).</item>
/// <item><c>bitset</c>: the filter drives (second form): a <see cref="TermsFilter"/> over the scopes' conversation
/// terms builds a bit set per segment, intersected with the term's postings by leapfrog; same walk as <c>dv</c>.</item>
/// <item><c>conv</c>: the conversations' postings drive (third form): per segment, newest first, each scope's
/// conversation term is looked up and its visible documents collected (a scope with many documents in the segment
/// is read in backward windows); a scope is done once it has yielded last - bound + 1 visible documents (at most one
/// live document per seq, so none can be left); the collected documents are then checked against the clauses. The
/// count assumes every seq of the visible range has a live document; a deleted message breaks it (see
/// <see cref="GapShare"/>).</item>
/// </list>
/// </summary>
internal sealed class QueryEngine(DirectoryReader reader, IReadOnlyList<LeafInfo> leaves, IReadOnlyDictionary<Guid, int> numbers)
{
    public static readonly string[] Forms = ["dv", "dvn", "bitset", "conv"];

    /// <summary>Below this many postings of the lead clause in a segment, one forward read replaces the windows.</summary>
    private const int SmallPostings = 4_096;

    /// <summary>Below this many documents of a conversation in a segment, the conversation form reads them forward.</summary>
    private const int SmallConversation = 256;

    private readonly LeafInfo[] _newestFirst = [.. leaves.OrderByDescending(l => l.MaxTime)];

    public DirectoryReader Reader => reader;

    /// <summary>
    /// Simulated deletions for the conversation form's counting stop (0: none). The protocol keeps a deleted
    /// message's seq while the index drops its document, so a scope whose visible range holds a deleted message
    /// never reaches last - bound + 1 live documents and is read to the start of every segment. With share x, a
    /// scope with v visible messages counts as holding a deleted one with probability 1 - (1 - x)^v (fixed per
    /// conversation): its expected count is one higher than it can reach. Results do not change, only the work.
    /// </summary>
    public double GapShare { get; init; }

    private bool Gapped(int conversation, long visible)
    {
        if (GapShare <= 0)
        {
            return false;
        }

        ulong z = unchecked(((ulong)conversation + 0x9E3779B97F4A7C15UL) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        z ^= z >> 31;
        double u = (z >> 11) * (1.0 / (1UL << 53));
        return u < 1 - Math.Pow(1 - GapShare, visible);
    }

    public QueryResult Run(string form, SearchRequest request) => form switch
    {
        "ref" => Driven(request, Acl.Halves, early: false),
        "dv" => Driven(request, Acl.Halves, early: true),
        "dvn" => Driven(request, Acl.Numbers, early: true),
        "bitset" => Driven(request, Acl.Bitset, early: true),
        "conv" => ConversationDriven(request),
        _ => throw new ArgumentException($"Unknown form '{form}'."),
    };

    /// <summary>
    /// The typo-tolerant expansion of a term (K9): the body terms within <paramref name="maxEdits"/> edits that
    /// share the first <paramref name="prefix"/> characters, at most <paramref name="maxExpansions"/> of them
    /// (Lucene's FuzzyQuery rewrite: the most frequent ones).
    /// </summary>
    public string[] Expand(string term, int maxEdits, int prefix, int maxExpansions)
    {
        var fuzzy = new FuzzyQuery(new Term(Fields.Body, term), maxEdits, prefix, maxExpansions, true);
        Query rewritten = fuzzy.Rewrite(reader);
        var terms = new HashSet<Term>();
        rewritten.ExtractTerms(terms);
        return [.. terms.Select(t => t.Text).Where(t => t != term).Order(StringComparer.Ordinal)];
    }

    private enum Acl
    {
        Halves,
        Numbers,
        Bitset,
    }

    private QueryResult Driven(SearchRequest request, Acl acl, bool early)
    {
        var counters = new Counters();
        var scopes = new ScopeMaps(request.Access, acl, numbers);
        TermsFilter? filter = acl == Acl.Bitset
            ? new TermsFilter(Fields.Conversation, [.. request.Access.Conversations.Select(c => new BytesRef(Fields.Hex(c)))])
            : null;
        var top = new TopKeys(request.K);
        var plan = new Plan(request);
        foreach (LeafInfo info in early ? _newestFirst : leaves)
        {
            if (early && top.Full && request.MaxKey(info.MaxTime) < top.Min)
            {
                break;
            }

            if (early && request.After is { } after && request.MinKey(info.MinTime) > after)
            {
                continue;
            }

            AtomicReaderContext context = reader.Leaves[info.Ord];
            AtomicReader leaf = context.AtomicReader;
            SegmentPlan? segment = plan.For(leaf, counters);
            if (segment is null)
            {
                continue;
            }

            DocIdSet? allowed = null;
            if (filter is not null)
            {
                allowed = filter.GetDocIdSet(context, leaf.LiveDocs);
                if (allowed is null)
                {
                    continue;
                }
            }

            counters.Leaves++;
            var check = new SegmentCheck(leaf, request, scopes, acl == Acl.Numbers);
            int end = early ? CursorEnd(info, request) : info.MaxDoc;
            void Range(int from, int to, bool stopWhenOlder) =>
                ScanRange(segment, check, allowed, request, top, counters, from, to, stopWhenOlder, early);

            if (!early)
            {
                Range(0, end, false);
                continue;
            }

            Walk(info, end, segment.LeadDocFreq, request, top, counters, Range);
        }

        return new QueryResult(top.Sorted(), counters);
    }

    /// <summary>
    /// Where a segment's read starts: past the trailing blocks whose documents all come before the cursor in the
    /// order (all newer than it), which are skipped unread. Without a cursor, the segment's end.
    /// </summary>
    private static int CursorEnd(LeafInfo info, SearchRequest request)
    {
        if (request.After is not { } after)
        {
            return info.MaxDoc;
        }

        int block = info.Blocks - 1;
        while (block >= 0 && request.MinKey(info.MinTimeFrom(block)) > after)
        {
            block--;
        }

        return Math.Min(info.MaxDoc, (block + 1) * LeafInfo.Block);
    }

    /// <summary>
    /// The early-stopping walk over one segment, shared by the driven forms. A newest-first segment (or one where
    /// the lead clause has few postings) is read forward once; a newest-first read stops at the first posting that
    /// cannot beat the k-th result. Any other segment is read in windows from <paramref name="end"/> backwards:
    /// each window seeks the postings again and jumps to its start with the skip list, and the walk stops once the
    /// largest time before the window (<see cref="LeafInfo.MaxTimeBefore"/>) cannot beat the k-th result. Exact for
    /// any order inside the segment; how early it fires depends on how close the order is to time order.
    /// </summary>
    private static void Walk(LeafInfo info, int end, int leadDocFreq, SearchRequest request, TopKeys top, Counters counters, Action<int, int, bool> range)
    {
        if (end == 0)
        {
            return;
        }

        if (info.NewestFirst || leadDocFreq <= SmallPostings)
        {
            range(0, end, info.NewestFirst);
            return;
        }

        long window = Math.Max(4_096, info.MaxDoc / 4_096);
        while (end > 0)
        {
            int start = (int)Math.Max(0, (end - window) / LeafInfo.Block * LeafInfo.Block);
            counters.Windows++;
            range(start, end, false);
            if (top.Full && request.MaxKey(info.MaxTimeBefore(start)) < top.Min)
            {
                break;
            }

            end = start;
            window = Math.Min(2 * window, int.MaxValue);
        }
    }

    private static void ScanRange(SegmentPlan segment, SegmentCheck check, DocIdSet? allowed, SearchRequest request, TopKeys top, Counters counters, int from, int to, bool stopWhenOlder, bool early)
    {
        DocIter[] iterators = segment.Open(counters);
        DocIter lead = iterators[segment.Lead];
        DocIdSetIterator? filter = allowed?.GetIterator();
        if (allowed is not null && filter is null)
        {
            return;
        }

        int doc = from == 0 ? lead.Next() : lead.Advance(from);
        int filterDoc = -1;
        while (doc < to)
        {
            counters.Postings++;
            int target = doc;
            for (int i = 0; i < segment.Required.Length && target == doc; i++)
            {
                DocIter other = iterators[segment.Required[i]];
                if (other == lead)
                {
                    continue;
                }

                if (other.Doc < doc)
                {
                    other.Advance(doc);
                }

                if (other.Doc > doc)
                {
                    target = other.Doc;
                }
            }

            if (target == doc && filter is not null)
            {
                if (filterDoc < doc)
                {
                    filterDoc = filter.Advance(doc);
                }

                if (filterDoc > doc)
                {
                    target = filterDoc;
                }
            }

            if (target != doc)
            {
                doc = target >= to ? to : lead.Advance(target);
                continue;
            }

            long time = check.Time(doc);
            if (early && top.Full && request.MaxKey(time) < top.Min)
            {
                if (stopWhenOlder)
                {
                    return;
                }

                doc = lead.Next();
                continue;
            }

            if ((request.After is not { } after || request.MinKey(time) < after) && check.Visible(doc))
            {
                Offer(segment, iterators, check, request, top, counters, doc, time);
            }

            doc = lead.Next();
        }
    }

    /// <summary>Phrase positions, the exact flag and the cursor; then the document enters the top k.</summary>
    private static void Offer(SegmentPlan segment, DocIter[] iterators, SegmentCheck check, SearchRequest request, TopKeys top, Counters counters, int doc, long time)
    {
        foreach (int[] phrase in segment.Phrases)
        {
            if (!PhraseMatches(iterators, phrase))
            {
                return;
            }
        }

        bool exact = false;
        if (request.ExactFirst)
        {
            exact = true;
            foreach (int probe in segment.ExactProbes)
            {
                if (probe < 0)
                {
                    exact = false;
                    break;
                }

                DocIter it = iterators[probe];
                if (it.Doc < doc)
                {
                    it.Advance(doc);
                }

                if (it.Doc != doc)
                {
                    exact = false;
                    break;
                }
            }
        }

        Key key = request.KeyOf(time, exact, check.Tie(doc));
        if (request.After is { } after && key >= after)
        {
            return;
        }

        counters.Accepted++;
        top.Offer(key);
    }

    private static bool PhraseMatches(DocIter[] iterators, int[] phrase)
    {
        var positions = new int[phrase.Length][];
        for (int j = 0; j < phrase.Length; j++)
        {
            var e = (DocsAndPositionsEnum)((EnumIter)iterators[phrase[j]]).Enum;
            int freq = e.Freq;
            int[] p = new int[freq];
            for (int i = 0; i < freq; i++)
            {
                p[i] = e.NextPosition();
            }

            positions[j] = p;
        }

        foreach (int start in positions[0])
        {
            bool all = true;
            for (int j = 1; j < phrase.Length && all; j++)
            {
                all = Array.IndexOf(positions[j], start + j) >= 0;
            }

            if (all)
            {
                return true;
            }
        }

        return false;
    }

    private QueryResult ConversationDriven(SearchRequest request)
    {
        var counters = new Counters();
        AccessProfile access = request.Access;
        int n = access.Conversations.Length;
        var hex = new string[n];
        for (int i = 0; i < n; i++)
        {
            hex[i] = Fields.Hex(access.Conversations[i]);
        }

        int[] order = [.. Enumerable.Range(0, n)];
        Array.Sort(hex, order, StringComparer.Ordinal);
        var terms = new BytesRef[n];
        long[] remaining = new long[n];
        for (int i = 0; i < n; i++)
        {
            terms[i] = new BytesRef(hex[i]);
            int s = order[i];
            remaining[i] = access.LastSeq[s] - access.FromSeq[s] + 1;
            if (Gapped(access.Numbers[s], remaining[i]))
            {
                remaining[i]++;
            }
        }

        var active = new List<int>(Enumerable.Range(0, n));
        var top = new TopKeys(request.K);
        var plan = new Plan(request);
        var candidates = new List<int>();
        foreach (LeafInfo info in _newestFirst)
        {
            if (active.Count == 0 || (top.Full && request.MaxKey(info.MaxTime) < top.Min))
            {
                break;
            }

            if (request.After is { } after && request.MinKey(info.MinTime) > after)
            {
                continue;
            }

            AtomicReader leaf = reader.Leaves[info.Ord].AtomicReader;
            SegmentPlan? segment = plan.For(leaf, counters);
            if (segment is null)
            {
                continue;
            }

            counters.Leaves++;
            TermsEnum conversations = leaf.GetTerms(Fields.Conversation).GetEnumerator();
            NumericDocValues seq = leaf.GetNumericDocValues(Fields.Seq);
            IBits? live = leaf.LiveDocs;
            candidates.Clear();
            var still = new List<int>(active.Count);
            DocsEnum? reuse = null;
            foreach (int i in active)
            {
                counters.Seeks++;
                if (!conversations.SeekExact(terms[i]))
                {
                    still.Add(i);
                    continue;
                }

                int s = order[i];
                long from = access.FromSeq[s];
                long last = access.LastSeq[s];
                int docFreq = conversations.DocFreq;
                int end = leaf.MaxDoc;
                long window = docFreq <= SmallConversation ? end : Math.Max(LeafInfo.Block * 4L, (long)end / docFreq * 64);
                while (end > 0 && remaining[i] > 0)
                {
                    int start = (int)Math.Max(0, end - window);
                    reuse = conversations.Docs(live, reuse, DocsFlags.NONE);
                    int doc = start == 0 ? reuse.NextDoc() : reuse.Advance(start);
                    for (; doc < end; doc = reuse.NextDoc())
                    {
                        counters.Postings++;
                        long q = seq.Get(doc);
                        if (q >= from && q <= last)
                        {
                            candidates.Add(doc);
                            remaining[i]--;
                        }
                    }

                    if (start > 0)
                    {
                        counters.Windows++;
                    }

                    end = start;
                    window = Math.Min(2 * window, int.MaxValue);
                }

                if (remaining[i] > 0)
                {
                    still.Add(i);
                }
            }

            active = still;
            if (candidates.Count == 0)
            {
                continue;
            }

            candidates.Sort();
            var check = new SegmentCheck(leaf, request, null, false);
            DocIter[] iterators = segment.Open(counters);
            foreach (int doc in candidates)
            {
                bool match = true;
                foreach (int r in segment.Required)
                {
                    DocIter it = iterators[r];
                    if (it.Doc < doc)
                    {
                        it.Advance(doc);
                    }

                    if (it.Doc != doc)
                    {
                        match = false;
                        break;
                    }
                }

                if (!match)
                {
                    continue;
                }

                long time = check.Time(doc);
                if (top.Full && request.MaxKey(time) < top.Min)
                {
                    continue;
                }

                if (request.After is { } after2 && !(request.MinKey(time) < after2))
                {
                    continue;
                }

                Offer(segment, iterators, check, request, top, counters, doc, time);
            }
        }

        return new QueryResult(top.Sorted(), counters);
    }

    /// <summary>The per-query access maps (built inside the timed query).</summary>
    private sealed class ScopeMaps
    {
        public ScopeMaps(AccessProfile access, Acl acl, IReadOnlyDictionary<Guid, int> numbers)
        {
            From = access.FromSeq;
            Last = access.LastSeq;
            if (acl == Acl.Numbers)
            {
                ByNumber = new Dictionary<long, int>(access.Conversations.Length);
                for (int i = 0; i < access.Conversations.Length; i++)
                {
                    ByNumber[numbers[access.Conversations[i]]] = i;
                }
            }
            else
            {
                ByHalves = new Dictionary<(long, long), int>(access.Conversations.Length);
                for (int i = 0; i < access.Conversations.Length; i++)
                {
                    ByHalves[Fields.Split(access.Conversations[i])] = i;
                }
            }
        }

        public Dictionary<(long, long), int>? ByHalves { get; }

        public Dictionary<long, int>? ByNumber { get; }

        public long[] From { get; }

        public long[] Last { get; }
    }

    /// <summary>Doc value readers of one segment: time, visibility, tie.</summary>
    private sealed class SegmentCheck(AtomicReader leaf, SearchRequest request, ScopeMaps? scopes, bool dense)
    {
        private readonly NumericDocValues _time = leaf.GetNumericDocValues(Fields.Time);
        private readonly NumericDocValues _seq = leaf.GetNumericDocValues(Fields.Seq);
        private readonly NumericDocValues _number = leaf.GetNumericDocValues(Fields.ConversationNumber);
        private readonly NumericDocValues? _high = dense ? null : leaf.GetNumericDocValues(Fields.ConversationHigh);
        private readonly NumericDocValues? _low = dense ? null : leaf.GetNumericDocValues(Fields.ConversationLow);

        public SearchRequest Request => request;

        public long Time(int doc) => _time.Get(doc);

        public bool Visible(int doc)
        {
            int scope;
            if (dense)
            {
                if (!scopes!.ByNumber!.TryGetValue(_number.Get(doc), out scope))
                {
                    return false;
                }
            }
            else if (!scopes!.ByHalves!.TryGetValue((_high!.Get(doc), _low!.Get(doc)), out scope))
            {
                return false;
            }

            long q = _seq.Get(doc);
            return q >= scopes.From[scope] && q <= scopes.Last[scope];
        }

        public long Tie(int doc) => (_number.Get(doc) << 32) | _seq.Get(doc);
    }

    /// <summary>The query's members (term enumerations) and phrases, resolved per segment.</summary>
    private sealed class Plan
    {
        private readonly List<(string Field, string[] Terms, bool Positions)> _members = [];
        private readonly List<int> _required = [];
        private readonly List<int[]> _phrases = [];
        private readonly List<int> _exactProbes = [];

        public Plan(SearchRequest request)
        {
            foreach (Clause clause in request.Clauses)
            {
                switch (clause.Kind)
                {
                    case ClauseKind.Term:
                        _required.Add(Add(clause.Field, [clause.Terms[0]], false));
                        if (request.ExactFirst && clause.ExactTerm is { } exact)
                        {
                            _exactProbes.Add(Add(Fields.Body, [exact], false));
                        }

                        break;
                    case ClauseKind.AnyOf:
                        _required.Add(Add(clause.Field, clause.Terms, false));
                        if (request.ExactFirst)
                        {
                            _exactProbes.Add(-1);
                        }

                        break;
                    case ClauseKind.Phrase:
                        int[] members = [.. clause.Terms.Select(t => Add(Fields.Body, [t], true))];
                        _required.AddRange(members);
                        _phrases.Add(members);
                        break;
                }
            }
        }

        private int Add(string field, string[] terms, bool positions)
        {
            _members.Add((field, terms, positions));
            return _members.Count - 1;
        }

        /// <summary>Null when a required member has no posting in the segment (nothing can match there).</summary>
        public SegmentPlan? For(AtomicReader leaf, Counters counters)
        {
            var specs = new MemberSpec[_members.Count];
            long[] freqs = new long[_members.Count];
            int lead = -1;
            long leadFreq = long.MaxValue;
            for (int m = 0; m < _members.Count; m++)
            {
                (string field, string[] terms, bool positions) = _members[m];
                Terms? fieldTerms = leaf.GetTerms(field);
                var present = new List<BytesRef>();
                long docFreq = 0;
                if (fieldTerms is not null)
                {
                    TermsEnum e = fieldTerms.GetEnumerator();
                    foreach (string t in terms)
                    {
                        counters.Seeks++;
                        var bytes = new BytesRef(t);
                        if (e.SeekExact(bytes))
                        {
                            present.Add(bytes);
                            docFreq += e.DocFreq;
                        }
                    }
                }

                specs[m] = new MemberSpec(leaf, field, [.. present], positions);
                freqs[m] = docFreq;
                if (_required.Contains(m))
                {
                    if (present.Count == 0)
                    {
                        return null;
                    }

                    if (docFreq < leadFreq)
                    {
                        leadFreq = docFreq;
                        lead = m;
                    }
                }
            }

            // The other required members are checked rarest first, so a document that cannot match fails early.
            int[] required = [.. _required.Distinct().OrderBy(m => freqs[m])];
            return new SegmentPlan(specs, lead, (int)Math.Min(int.MaxValue, leadFreq), required, [.. _phrases], [.. _exactProbes]);
        }
    }

    private sealed record MemberSpec(AtomicReader Leaf, string Field, BytesRef[] Terms, bool Positions)
    {
        public DocIter Open(Counters counters)
        {
            if (Terms.Length == 0)
            {
                return EmptyIter.Instance;
            }

            TermsEnum e = Leaf.GetTerms(Field).GetEnumerator();
            var subs = new List<DocIter>(Terms.Length);
            foreach (BytesRef t in Terms)
            {
                counters.Seeks++;
                if (!e.SeekExact(t))
                {
                    continue;
                }

                DocsEnum docs = Positions
                    ? e.DocsAndPositions(Leaf.LiveDocs, null, DocsAndPositionsFlags.NONE)
                    : e.Docs(Leaf.LiveDocs, null, DocsFlags.NONE);
                subs.Add(new EnumIter(docs));
            }

            return subs.Count switch
            {
                0 => EmptyIter.Instance,
                1 => subs[0],
                _ => new UnionIter([.. subs]),
            };
        }
    }

    private sealed record SegmentPlan(MemberSpec[] Members, int Lead, int LeadDocFreq, int[] Required, int[][] Phrases, int[] ExactProbes)
    {
        public DocIter[] Open(Counters counters) => [.. Members.Select(m => m.Open(counters))];
    }
}

internal abstract class DocIter
{
    public const int NoMoreDocs = DocIdSetIterator.NO_MORE_DOCS;

    public int Doc { get; protected set; } = -1;

    public abstract int Next();

    /// <summary>Moves to the first document at or after <paramref name="target"/> (which is past the current one).</summary>
    public abstract int Advance(int target);
}

internal sealed class EmptyIter : DocIter
{
    public static readonly EmptyIter Instance = new();

    private EmptyIter() => Doc = NoMoreDocs;

    public override int Next() => NoMoreDocs;

    public override int Advance(int target) => NoMoreDocs;
}

internal sealed class EnumIter(DocsEnum docs) : DocIter
{
    public DocsEnum Enum => docs;

    public override int Next() => Doc = docs.NextDoc();

    public override int Advance(int target) => Doc = docs.Advance(target);
}

/// <summary>Any of several postings lists (few: the typo-tolerant expansions), merged by doc id.</summary>
internal sealed class UnionIter(DocIter[] subs) : DocIter
{
    public override int Next()
    {
        if (Doc == -1)
        {
            foreach (DocIter s in subs)
            {
                s.Next();
            }
        }
        else
        {
            foreach (DocIter s in subs)
            {
                if (s.Doc == Doc)
                {
                    s.Next();
                }
            }
        }

        return Doc = Min();
    }

    public override int Advance(int target)
    {
        foreach (DocIter s in subs)
        {
            if (s.Doc < target)
            {
                s.Advance(target);
            }
        }

        return Doc = Min();
    }

    private int Min()
    {
        int min = NoMoreDocs;
        foreach (DocIter s in subs)
        {
            min = Math.Min(min, s.Doc);
        }

        return min;
    }
}

internal sealed class Counters
{
    public long Leaves { get; set; }

    public long Windows { get; set; }

    public long Seeks { get; set; }

    public long Postings { get; set; }

    public long Accepted { get; set; }
}

internal sealed record QueryResult(Key[] Keys, Counters Counters)
{
    /// <summary>A short fingerprint of the result list (time and tie are unique per message).</summary>
    public string Signature()
    {
        ulong h = 1469598103934665603UL;
        foreach (Key k in Keys)
        {
            h = (h ^ (ulong)k.Time) * 1099511628211UL;
            h = (h ^ (ulong)k.Tie) * 1099511628211UL;
        }

        return $"{Keys.Length}:{h:x16}";
    }
}

/// <summary>The k largest keys seen, as a min-heap.</summary>
internal sealed class TopKeys(int k)
{
    private readonly Key[] _heap = new Key[k];
    private int _count;

    public bool Full => _count == _heap.Length;

    public Key Min => _heap[0];

    public void Offer(Key value)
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

    public Key[] Sorted() => [.. _heap.Take(_count).OrderDescending()];
}
