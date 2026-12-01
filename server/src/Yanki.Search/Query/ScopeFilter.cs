using Lucene.Net.Util;
using Yanki.Core.Search;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The authorization filter of one query (T10) and its visibility rule (P20 (ea), (es)): the caller's conversations, each
/// with its range frontier ≤ seq ≤ effective last less the seqs the node has not received yet, built from the request's
/// scopes and the node's published <see cref="SearchableSeqs"/> and nothing else. <see cref="Allows"/> is the one check every hit passes, whichever filter form found it: the forms
/// decide only which documents are looked at, never which are accepted. The conversation key is the id's two exact halves
/// (no hash of it), so no other conversation can collide.
/// </summary>
/// <remarks>
/// <para><b>Effective last.</b> The smaller of the request's last seq (read by the api node with the frontier, in the
/// same statement) and the highest seq the node has applied for the conversation when it knows one
/// (<see cref="SearchableMap"/>). A request's last seq of 0 means unknown: it bounds nothing, and the scope is not counted
/// (<see cref="Countable"/>).</para>
/// <para><b>Open gaps.</b> A seq below the node's highest that no read has applied yet is not visible, even when the
/// query's reader already holds a document for it (the reader may be newer than the published value; the document is
/// visible after the next refresh). A gap hides only its own seqs: the newer messages of the conversation stay visible.</para>
/// <para><b>Counting</b> (P20 (dz), (es)). Every seq of a conversation the index was fed has exactly one live document
/// (a deleted message's is a placeholder), and the reader holds every seq the published value calls applied, so a
/// countable scope has exactly <see cref="CountOf"/> documents in its visible range: the range less its gap seqs, which
/// count as seen. The conversation-driven walk stops looking for a scope once it has seen that many distinct visible
/// seqs. A missing document only keeps the count from completing (the scope is read to the end: slower, never
/// wrong).</para>
/// </remarks>
internal sealed class ScopeFilter
{
    /// <summary>The effective last of a scope without an upper bound.</summary>
    public const long NoUpperBound = long.MaxValue;

    private readonly Dictionary<(long, long), int> _index;
    private readonly (long High, long Low)[] _keys;
    private readonly long[] _frontier;
    private readonly long[] _last;
    private readonly bool[] _countable;
    private readonly SearchableSeqs?[] _gaps;
    private BytesRef[]? _sortedTerms;
    private int[]? _sortedOrder;

    private ScopeFilter(Dictionary<(long, long), int> index, (long, long)[] keys, long[] frontier, long[] last, bool[] countable, SearchableSeqs?[] gaps)
    {
        _index = index;
        _keys = keys;
        _frontier = frontier;
        _last = last;
        _countable = countable;
        _gaps = gaps;
        long visible = 0;
        for (int i = 0; i < keys.Length && visible >= 0; i++)
        {
            visible = countable[i] ? visible + CountOf(i) : -1;
        }

        VisibleDocuments = visible;
    }

    /// <summary>The number of conversations (a conversation named twice is one).</summary>
    public int Count => _keys.Length;

    /// <summary>
    /// Σ <see cref="CountOf"/> over the scopes: what the caller can see at most; −1 when a scope's last seq is unknown.
    /// Only the form selection reads it.
    /// </summary>
    public long VisibleDocuments { get; }

    /// <summary>
    /// The conversations' index terms, ascending (the conversation-driven walk's seek order). Built on first use: only that
    /// form reads it. A filter serves one query on one thread.
    /// </summary>
    public BytesRef[] SortedTerms
    {
        get
        {
            Sort();
            return _sortedTerms!;
        }
    }

    /// <summary>The scope index of each entry of <see cref="SortedTerms"/>.</summary>
    public int[] SortedOrder
    {
        get
        {
            Sort();
            return _sortedOrder!;
        }
    }

    /// <summary>
    /// Builds the filter. <paramref name="searchable"/> holds the node's published value per request scope, in request
    /// order (null: none), or is empty when the node has none at all. A conversation named twice keeps the narrower of
    /// each bound (the larger frontier, the smaller known last seq).
    /// </summary>
    public static ScopeFilter Create(IReadOnlyList<SearchScope> scopes, ReadOnlySpan<SearchableSeqs?> searchable)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (!searchable.IsEmpty && searchable.Length < scopes.Count)
        {
            throw new ArgumentException("One published value per scope, or none.", nameof(searchable));
        }

        var index = new Dictionary<(long, long), int>(scopes.Count);
        var keys = new List<(long, long)>(scopes.Count);
        var frontier = new List<long>(scopes.Count);
        var requestLast = new List<long>(scopes.Count);
        var values = new List<SearchableSeqs?>(scopes.Count);
        for (int j = 0; j < scopes.Count; j++)
        {
            SearchScope scope = scopes[j];
            (long, long) key = IndexFields.Split(scope.ConversationId);
            SearchableSeqs? value = searchable.IsEmpty ? null : searchable[j];
            if (index.TryGetValue(key, out int i))
            {
                frontier[i] = Math.Max(frontier[i], scope.VisibleFromSeq);
                requestLast[i] = requestLast[i] <= 0 ? scope.LastSeq : scope.LastSeq <= 0 ? requestLast[i] : Math.Min(requestLast[i], scope.LastSeq);
                continue;
            }

            index[key] = keys.Count;
            keys.Add(key);
            frontier.Add(scope.VisibleFromSeq);
            requestLast.Add(scope.LastSeq);
            values.Add(value);
        }

        long[] last = new long[keys.Count];
        bool[] countable = new bool[keys.Count];
        var gaps = new SearchableSeqs?[keys.Count];
        for (int i = 0; i < last.Length; i++)
        {
            long bound = requestLast[i] > 0 ? requestLast[i] : NoUpperBound;
            last[i] = values[i] is { } known ? Math.Min(bound, known.High) : bound;
            countable[i] = requestLast[i] > 0;
            gaps[i] = values[i] is { HasGaps: true } withGaps ? withGaps : null;
        }

        return new ScopeFilter(index, [.. keys], [.. frontier], last, countable, gaps);
    }

    /// <summary>
    /// The access check: the conversation is a scope and <paramref name="seq"/> is visible in it (<see cref="Visible"/>).
    /// Placeholders pass it too (they are counted); they are never results because the walk drops them before the text.
    /// </summary>
    public bool Allows(long conversationHigh, long conversationLow, long seq) =>
        _index.TryGetValue((conversationHigh, conversationLow), out int i) && Visible(i, seq);

    /// <summary>The visibility rule of scope <paramref name="scope"/>: frontier ≤ <paramref name="seq"/> ≤ effective last, outside the open gaps.</summary>
    public bool Visible(int scope, long seq) =>
        seq >= _frontier[scope] && seq <= _last[scope] && _gaps[scope]?.InGap(seq) != true;

    /// <summary>The node's open gaps of scope <paramref name="scope"/>; null when it has none.</summary>
    public SearchableSeqs? GapsOf(int scope) => _gaps[scope];

    /// <summary>The frontier of scope <paramref name="scope"/>.</summary>
    public long FrontierOf(int scope) => _frontier[scope];

    /// <summary>The effective last of scope <paramref name="scope"/> (<see cref="NoUpperBound"/>: none).</summary>
    public long LastOf(int scope) => _last[scope];

    /// <summary>Whether the request knew the scope's last seq: only then may a walk stop by counting it.</summary>
    public bool Countable(int scope) => _countable[scope];

    /// <summary>The first seq a countable scope counts (seqs start at 1).</summary>
    public long CountFrom(int scope) => Math.Max(1, _frontier[scope]);

    /// <summary>The seqs of a countable scope's range: effective last − frontier + 1, at least 0, gap seqs included.</summary>
    public long SpanOf(int scope) => _countable[scope] ? Math.Max(0, _last[scope] - CountFrom(scope) + 1) : 0;

    /// <summary>
    /// The documents a countable scope has in its visible range: <see cref="SpanOf"/> less the seqs of the node's open gaps
    /// in it (those count as seen).
    /// </summary>
    public long CountOf(int scope)
    {
        long span = SpanOf(scope);
        return span == 0 || _gaps[scope] is not { } gaps ? span : span - gaps.GapSeqsWithin(CountFrom(scope), _last[scope]);
    }

    /// <summary>
    /// Σ max(1, min(<paramref name="segments"/>, <see cref="CountOf"/>)): the conversation lookups the conversation form
    /// makes if no time stop comes first (a scope is looked up in each segment until its count is complete).
    /// </summary>
    public long Spread(int segments)
    {
        long sum = 0;
        for (int i = 0; i < _keys.Length; i++)
        {
            sum += Math.Max(1, Math.Min(segments, CountOf(i)));
        }

        return sum;
    }

    private void Sort()
    {
        if (_sortedTerms is not null)
        {
            return;
        }

        var terms = new BytesRef[_keys.Length];
        int[] order = new int[_keys.Length];
        for (int i = 0; i < _keys.Length; i++)
        {
            terms[i] = IndexFields.ConversationTerm(IndexFields.Join(_keys[i].High, _keys[i].Low));
            order[i] = i;
        }

        Array.Sort(terms, order, Comparer<BytesRef>.Create(static (a, b) => a.CompareTo(b)));
        _sortedOrder = order;
        _sortedTerms = terms;
    }
}
