using System.Collections.Concurrent;
using Yanki.Core.Search;

namespace Yanki.Search.Index;

/// <summary>
/// What this node has made searchable of one conversation (P20 (es)): the highest seq it has applied, and the seqs below
/// it that no read has applied yet (the open gaps; few and short-lived). A request sees a message of the conversation when
/// frontier ≤ seq ≤ the smaller of the request's last seq and <see cref="High"/>, and the seq is in no gap. Immutable: a
/// query reads one instance per conversation, so the high seq and the gaps it sees belong together.
/// </summary>
internal sealed class SearchableSeqs
{
    private readonly long[]? _gaps;

    /// <summary>Creates the value.</summary>
    /// <param name="high">The highest seq applied (0: none).</param>
    /// <param name="gaps">The open gaps as ascending, disjoint <c>[from, through]</c> pairs, flattened; null or empty: none.</param>
    public SearchableSeqs(long high, long[]? gaps = null)
    {
        if (gaps is { Length: > 0 } && (gaps.Length % 2 != 0))
        {
            throw new ArgumentException("Gaps come as [from, through] pairs.", nameof(gaps));
        }

        High = high;
        _gaps = gaps is { Length: > 0 } ? gaps : null;
    }

    /// <summary>The highest seq applied.</summary>
    public long High { get; }

    /// <summary>Whether a seq below <see cref="High"/> is still missing.</summary>
    public bool HasGaps => _gaps is not null;

    /// <summary>The open gaps, as <c>[from, through]</c> pairs (tests and logs).</summary>
    public IEnumerable<(long From, long Through)> Gaps
    {
        get
        {
            if (_gaps is null)
            {
                yield break;
            }

            for (int i = 0; i < _gaps.Length; i += 2)
            {
                yield return (_gaps[i], _gaps[i + 1]);
            }
        }
    }

    /// <summary>Whether <paramref name="seq"/> lies in an open gap.</summary>
    public bool InGap(long seq)
    {
        long[]? gaps = _gaps;
        if (gaps is null)
        {
            return false;
        }

        for (int i = 0; i < gaps.Length; i += 2)
        {
            if (seq < gaps[i])
            {
                return false;
            }

            if (seq <= gaps[i + 1])
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>How many seqs of [<paramref name="from"/>, <paramref name="through"/>] lie in open gaps.</summary>
    public long GapSeqsWithin(long from, long through)
    {
        long[]? gaps = _gaps;
        long count = 0;
        if (gaps is null || through < from)
        {
            return 0;
        }

        for (int i = 0; i < gaps.Length; i += 2)
        {
            long a = Math.Max(from, gaps[i]);
            long b = Math.Min(through, gaps[i + 1]);
            if (b >= a)
            {
                count += b - a + 1;
            }
        }

        return count;
    }

    /// <inheritdoc />
    public override string ToString() =>
        _gaps is null ? $"{High}" : $"{High} without {string.Join(",", Gaps.Select(g => g.From == g.Through ? $"{g.From}" : $"{g.From}-{g.Through}"))}";
}

/// <summary>A change of one conversation's published value: the new value, or null when the node no longer knows it.</summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="Seqs">The value; null withdraws it (the query then uses the request's last seq and assumes no gap).</param>
internal readonly record struct SearchableUpdate(Guid ConversationId, SearchableSeqs? Seqs);

/// <summary>
/// The <see cref="SearchableSeqs"/> an index handle has published, per conversation the feed applied rows for since the
/// handle was opened (P20 (es)). Read by a query for its scopes before it acquires its reader; see <see cref="Read"/> for
/// what that guarantees.
/// </summary>
/// <remarks>
/// <para><b>Publishing.</b> The feed computes the values before it asks for a refresh (every seq a value calls applied
/// was applied before the refresh started), the handle refreshes the reader, and only then stores them
/// (<see cref="Publish"/>). So nothing the feed made searchable stays hidden for longer than one refresh.</para>
/// <para><b>What a query may rely on.</b> A value read before <c>Acquire</c> was published after the refresh that made its
/// rows searchable completed, and readers only move forward, so the reader acquired afterwards holds every seq the value
/// calls applied (up to <see cref="SearchableSeqs.High"/>, outside the gaps). The reader may be newer than the value: it
/// may already hold a seq above the high seq or a row that fills a gap. Such a document is not visible to that query
/// (it is at the next refresh), and it is not counted either, so the counting stop's target (the seqs the value calls
/// applied) is exactly what the reader holds of the visible range. A conversation absent from the map has no value:
/// the query uses the request's last seq and assumes no gap.</para>
/// <para><b>Size.</b> One entry per conversation the feed's tracker holds or keeps the highest seq of (at most twice its
/// capacity, <see cref="Feed.SearchFeedSettings.TrackerCapacity"/>): a conversation the tracker forgets is withdrawn.
/// Dropped with the handle.</para>
/// </remarks>
internal sealed class SearchableMap
{
    private readonly ConcurrentDictionary<Guid, SearchableSeqs> _values = new();

    /// <summary>Conversations with a value.</summary>
    public int Count => _values.Count;

    /// <summary>
    /// Stores values computed before the refresh that has just completed (call only after that refresh); a null value
    /// removes the conversation's entry (the feed forgot it: the query then uses the request's last seq rather than an old
    /// value that would hide its newer messages).
    /// </summary>
    public void Publish(IReadOnlyList<SearchableUpdate> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (SearchableUpdate value in values)
        {
            if (value.Seqs is null)
            {
                _values.TryRemove(value.ConversationId, out _);
            }
            else
            {
                _values[value.ConversationId] = value.Seqs;
            }
        }
    }

    /// <summary>The value of one conversation, or null.</summary>
    public SearchableSeqs? Get(Guid conversationId) => _values.TryGetValue(conversationId, out SearchableSeqs? seqs) ? seqs : null;

    /// <summary>
    /// Fills <paramref name="values"/> with the value of each scope, in scope order (null for a conversation without one).
    /// Call it before acquiring the query's reader. Lock-free; one dictionary lookup per scope (about 0.5 ms for 20,000
    /// scopes).
    /// </summary>
    public void Read(IReadOnlyList<SearchScope> scopes, Span<SearchableSeqs?> values)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        if (values.Length < scopes.Count)
        {
            throw new ArgumentException("The span is shorter than the scopes.", nameof(values));
        }

        for (int i = 0; i < scopes.Count; i++)
        {
            values[i] = _values.TryGetValue(scopes[i].ConversationId, out SearchableSeqs? seqs) ? seqs : null;
        }
    }
}
