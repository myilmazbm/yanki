using Yanki.Core.Conversations;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// A <c>MessageAppended</c> on its way through a conversation's sequencer: a live frame already encoded
/// (local sink or mesh) or a row read from SQL (gap fill, catch-up), encoded only when it is delivered.
/// </summary>
internal sealed class SequencedMessage
{
    private SequencedMessage(long seq, long membersRev, DeliveryPath path, EncodedFrame? frame, ChatMessageRecord? record, long startTimestamp)
    {
        Seq = seq;
        MembersRev = membersRev;
        Path = path;
        Frame = frame;
        Record = record;
        StartTimestamp = startTimestamp;
    }

    public long Seq { get; }

    public long MembersRev { get; }

    public DeliveryPath Path { get; }

    /// <summary>The live frame; null for a row from SQL until it is encoded.</summary>
    public EncodedFrame? Frame { get; private set; }

    /// <summary>The row of a SQL path; null for a live frame.</summary>
    public ChatMessageRecord? Record { get; }

    /// <summary>When the event was accepted (Stopwatch timestamp), for the fan-out histogram.</summary>
    public long StartTimestamp { get; }

    /// <summary>The local sink's re-broadcast (T3 ii): always delivered, even when this node delivered the seq.</summary>
    public bool IsLocalRebroadcast => Path == DeliveryPath.Rebroadcast;

    public static SequencedMessage Live(long seq, long membersRev, EncodedFrame frame, DeliveryPath path, long startTimestamp) =>
        new(seq, membersRev, path, frame, null, startTimestamp);

    public static SequencedMessage FromSql(ChatMessageRecord record, long membersRev, DeliveryPath path, long startTimestamp) =>
        new(record.Seq, membersRev, path, null, record, startTimestamp);

    /// <summary>The frame, encoding the SQL row once on first use.</summary>
    public EncodedFrame GetFrame(Func<ChatMessageRecord, DeliveryPath, EncodedFrame> encode) =>
        Frame ??= encode(Record!, Path);
}

/// <summary>
/// The per-conversation sequencer of one node (plan T2), as pure state: no I/O, no clock, one caller at a time
/// (the conversation's pipeline). It decides what to deliver now, what waits for a missing seq, and what is a
/// duplicate.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>It drops only a seq it delivered itself (<see cref="SeqRanges"/>); everything it is not sure of is
/// delivered, a newly created sequencer's first events included, and the client de-duplicates.</item>
/// <item>A seq above the expected one waits in a bounded buffer; the pipeline fills the gap from SQL after
/// <c>SequencerGapFillDelayMs</c>, or at once when the buffer is full, and on failure gives the buffered
/// events up to delivery anyway (<see cref="GiveUp"/>), so nothing waits forever.</item>
/// <item>A seq that was skipped (fill failed, gap too large) is not marked delivered: if it arrives late it
/// is delivered.</item>
/// </list>
/// </remarks>
internal sealed class Sequencer(int bufferCapacity)
{
    private readonly SeqRanges _delivered = new();
    private readonly SortedDictionary<long, SequencedMessage> _pending = [];
    private long _next;

    /// <summary>The next expected seq; 0 before the first event.</summary>
    public long Next => _next;

    /// <summary>Messages waiting for a missing seq.</summary>
    public int PendingCount => _pending.Count;

    /// <summary>The buffer is over capacity: fill now.</summary>
    public bool IsFull => _pending.Count > bufferCapacity;

    /// <summary>The highest waiting seq; 0 when none wait.</summary>
    public long MaxPending => _pending.Count == 0 ? 0 : _pending.Keys.Max();

    /// <summary>Whether this sequencer delivered <paramref name="seq"/>.</summary>
    public bool HasDelivered(long seq) => _delivered.Contains(seq);

    /// <summary>
    /// Offers one message. Messages to deliver now are appended to <paramref name="ready"/> in delivery order;
    /// a message that waits for a missing seq, or that this sequencer delivered already, adds nothing.
    /// </summary>
    public void Offer(SequencedMessage message, List<SequencedMessage> ready)
    {
        long seq = message.Seq;
        if (message.IsLocalRebroadcast)
        {
            // Always delivered (T3 ii); never sets the expected seq of a fresh sequencer (it may be old).
            _pending.Remove(seq);
            ready.Add(message);
            _delivered.Add(seq);
            if (_next != 0 && seq == _next)
            {
                Advance(ready);
            }

            return;
        }

        if (_next == 0)
        {
            ready.Add(message);
            _delivered.Add(seq);
            _next = seq + 1;
            return;
        }

        if (_delivered.Contains(seq))
        {
            return;
        }

        if (seq < _next)
        {
            // Late and not delivered by this sequencer (before it existed, or skipped): deliver.
            ready.Add(message);
            _delivered.Add(seq);
            return;
        }

        if (seq == _next)
        {
            ready.Add(message);
            _delivered.Add(seq);
            Advance(ready);
            return;
        }

        _pending.TryAdd(seq, message);
    }

    /// <summary>
    /// Forgets that <paramref name="seq"/> was delivered: it was handed out for delivery but never fanned out
    /// (the member list could not be read, or the fan-out failed). A later catch-up row, re-broadcast or gap
    /// fill of it is then delivered instead of being dropped as a duplicate.
    /// </summary>
    public void Forget(long seq) => _delivered.Remove(seq);

    /// <summary>The seq range a gap fill must read: <c>afterSeq &lt; seq &lt;= throughSeq</c>. False when nothing waits.</summary>
    public bool TryGetGap(out long afterSeq, out long throughSeq)
    {
        if (_pending.Count == 0)
        {
            afterSeq = throughSeq = 0;
            return false;
        }

        afterSeq = _next - 1;
        throughSeq = MaxPending - 1;
        return true;
    }

    /// <summary>
    /// Applies a gap fill: every seq from the expected one to the highest waiting one is delivered in order,
    /// the waiting live frame where there is one, else the row read from SQL. Returns the number of seqs that
    /// were neither waiting nor read (they are skipped, not marked delivered).
    /// </summary>
    public long ApplyFill(IReadOnlyDictionary<long, SequencedMessage> rows, List<SequencedMessage> ready)
    {
        long missing = 0;
        long through = MaxPending;
        for (long seq = _next; seq <= through; seq++)
        {
            if (_delivered.Contains(seq))
            {
                _pending.Remove(seq);
                continue;
            }

            if (_pending.Remove(seq, out SequencedMessage? waiting))
            {
                ready.Add(waiting);
            }
            else if (rows.TryGetValue(seq, out SequencedMessage? row))
            {
                ready.Add(row);
            }
            else
            {
                missing++;
                continue;
            }

            _delivered.Add(seq);
        }

        _next = Math.Max(_next, through + 1);
        Advance(ready);
        return missing;
    }

    /// <summary>
    /// The gap cannot be filled: every waiting message is delivered in seq order and the expected seq moves past
    /// them; the missing seqs are skipped (the caller sends <c>ResyncRequired{[C]}</c>).
    /// </summary>
    public void GiveUp(List<SequencedMessage> ready) => ApplyFill(EmptyRows, ready);

    private static readonly IReadOnlyDictionary<long, SequencedMessage> EmptyRows = new Dictionary<long, SequencedMessage>();

    private void Advance(List<SequencedMessage> ready)
    {
        _next = Math.Max(_next, _delivered.UpperOf(_next - 1) + 1);
        while (_pending.Count > 0)
        {
            long first = _pending.Keys.First();
            if (first > _next)
            {
                return;
            }

            _pending.Remove(first, out SequencedMessage? message);
            if (first == _next && !_delivered.Contains(first))
            {
                ready.Add(message!);
                _delivered.Add(first);
            }

            _next = Math.Max(_next, _delivered.UpperOf(_next - 1) + 1);
        }
    }
}

/// <summary>
/// A set of seqs as disjoint, sorted, closed intervals (usually one). Bounded: past
/// <see cref="MaxIntervals"/> the lowest interval is forgotten, so memory never grows with gaps; a forgotten seq
/// that arrives again is delivered again, which the client de-duplicates.
/// </summary>
internal sealed class SeqRanges
{
    public const int MaxIntervals = 64;

    private readonly List<(long From, long To)> _intervals = [];

    public int IntervalCount => _intervals.Count;

    public bool Contains(long seq) => IndexOf(seq) >= 0;

    /// <summary>The upper end of the interval containing <paramref name="seq"/>; <paramref name="seq"/> itself when none does.</summary>
    public long UpperOf(long seq)
    {
        int index = IndexOf(seq);
        return index >= 0 ? _intervals[index].To : seq;
    }

    public void Add(long seq)
    {
        // Find the first interval whose upper end is at least seq - 1.
        int index = 0;
        while (index < _intervals.Count && _intervals[index].To < seq - 1)
        {
            index++;
        }

        if (index == _intervals.Count || _intervals[index].From > seq + 1)
        {
            _intervals.Insert(index, (seq, seq));
        }
        else
        {
            (long from, long to) = _intervals[index];
            if (seq >= from && seq <= to)
            {
                return;
            }

            _intervals[index] = (Math.Min(from, seq), Math.Max(to, seq));
            if (index + 1 < _intervals.Count && _intervals[index + 1].From <= _intervals[index].To + 1)
            {
                _intervals[index] = (_intervals[index].From, Math.Max(_intervals[index].To, _intervals[index + 1].To));
                _intervals.RemoveAt(index + 1);
            }
        }

        if (_intervals.Count > MaxIntervals)
        {
            _intervals.RemoveAt(0);
        }
    }

    public void Remove(long seq)
    {
        int index = IndexOf(seq);
        if (index < 0)
        {
            return;
        }

        (long from, long to) = _intervals[index];
        if (from == to)
        {
            _intervals.RemoveAt(index);
        }
        else if (seq == from)
        {
            _intervals[index] = (from + 1, to);
        }
        else if (seq == to)
        {
            _intervals[index] = (from, to - 1);
        }
        else
        {
            _intervals[index] = (from, seq - 1);
            _intervals.Insert(index + 1, (seq + 1, to));
            if (_intervals.Count > MaxIntervals)
            {
                _intervals.RemoveAt(0);
            }
        }
    }

    private int IndexOf(long seq)
    {
        // Search from the top: the hot case is the newest interval.
        for (int i = _intervals.Count - 1; i >= 0; i--)
        {
            (long from, long to) = _intervals[i];
            if (seq > to)
            {
                return -1;
            }

            if (seq >= from)
            {
                return i;
            }
        }

        return -1;
    }
}
