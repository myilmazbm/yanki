using Lucene.Net.Util;
using Yanki.Core.Search;
using Yanki.Search.Index;

namespace Yanki.Search.Query;

/// <summary>
/// The authorization filter of one query (T10) and its visibility rule (P20 (ea)): the caller's conversations, each with
/// its range frontier ≤ seq ≤ effective last, built from the request's scopes and the node's searchable-through values
/// and nothing else. <see cref="Allows"/> is the one check every hit passes, whichever filter form found it: the forms
/// decide only which documents are looked at, never which are accepted. The conversation key is the id's two exact halves
/// (no hash of it), so no other conversation can collide.
/// </summary>
/// <remarks>
/// <para><b>Effective last.</b> The smaller of the request's last seq (read by the api node with the frontier, in the
/// same statement) and the node's searchable-through value for the conversation when it has one
/// (<see cref="SearchableThroughMap"/>; every seq the feed applied up to it is in the query's reader). A request's last
/// seq of 0 means unknown: it bounds nothing, and the scope is not counted (<see cref="Countable"/>).</para>
/// <para><b>Counting</b> (P20 (dz)). Every seq of a conversation the index was fed has exactly one live document
/// (a deleted message's is a placeholder), so a countable scope has exactly <see cref="CountOf"/> documents in its
/// range once the index holds every seq up to its effective last. The conversation-driven walk stops looking for a
/// scope once it has seen that many distinct seqs. A missing document only keeps the count from completing (the scope
/// is read to the end: slower, never wrong).</para>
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
    private BytesRef[]? _sortedTerms;
    private int[]? _sortedOrder;

    private ScopeFilter(Dictionary<(long, long), int> index, (long, long)[] keys, long[] frontier, long[] last, bool[] countable)
    {
        _index = index;
        _keys = keys;
        _frontier = frontier;
        _last = last;
        _countable = countable;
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
    /// Builds the filter. <paramref name="through"/> holds the node's searchable-through value per request scope, in
    /// request order (<see cref="SearchableThroughMap.Unknown"/>: none), or is empty when the node has none at all. A
    /// conversation named twice keeps the narrower of each bound (the larger frontier, the smaller known last seq).
    /// </summary>
    public static ScopeFilter Create(IReadOnlyList<SearchScope> scopes, ReadOnlySpan<long> through)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (!through.IsEmpty && through.Length < scopes.Count)
        {
            throw new ArgumentException("One searchable-through value per scope, or none.", nameof(through));
        }

        var index = new Dictionary<(long, long), int>(scopes.Count);
        var keys = new List<(long, long)>(scopes.Count);
        var frontier = new List<long>(scopes.Count);
        var requestLast = new List<long>(scopes.Count);
        var searchable = new List<long>(scopes.Count);
        for (int j = 0; j < scopes.Count; j++)
        {
            SearchScope scope = scopes[j];
            (long, long) key = IndexFields.Split(scope.ConversationId);
            long value = through.IsEmpty ? SearchableThroughMap.Unknown : through[j];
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
            searchable.Add(value);
        }

        long[] last = new long[keys.Count];
        bool[] countable = new bool[keys.Count];
        for (int i = 0; i < last.Length; i++)
        {
            long bound = requestLast[i] > 0 ? requestLast[i] : NoUpperBound;
            last[i] = searchable[i] >= 0 ? Math.Min(bound, searchable[i]) : bound;
            countable[i] = requestLast[i] > 0;
        }

        return new ScopeFilter(index, [.. keys], [.. frontier], last, countable);
    }

    /// <summary>
    /// The access check: the conversation is a scope and frontier ≤ <paramref name="seq"/> ≤ effective last. Placeholders
    /// pass it too (they are counted); they are never results because the walk drops them before the text.
    /// </summary>
    public bool Allows(long conversationHigh, long conversationLow, long seq) =>
        _index.TryGetValue((conversationHigh, conversationLow), out int i) && seq >= _frontier[i] && seq <= _last[i];

    /// <summary>The frontier of scope <paramref name="scope"/>.</summary>
    public long FrontierOf(int scope) => _frontier[scope];

    /// <summary>The effective last of scope <paramref name="scope"/> (<see cref="NoUpperBound"/>: none).</summary>
    public long LastOf(int scope) => _last[scope];

    /// <summary>Whether the request knew the scope's last seq: only then may a walk stop by counting it.</summary>
    public bool Countable(int scope) => _countable[scope];

    /// <summary>The first seq a countable scope counts (seqs start at 1).</summary>
    public long CountFrom(int scope) => Math.Max(1, _frontier[scope]);

    /// <summary>The documents a countable scope has in its range: effective last − frontier + 1, at least 0.</summary>
    public long CountOf(int scope) => _countable[scope] ? Math.Max(0, _last[scope] - CountFrom(scope) + 1) : 0;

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
