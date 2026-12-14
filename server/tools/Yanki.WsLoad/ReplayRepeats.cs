namespace Yanki.WsLoad;

/// <summary>What a wire duplicate is (docs/load-tools.md "Teslim sayımı", "oynatma sınırının altında bir kez daha").</summary>
internal enum RepeatVerdict
{
    /// <summary>A server duplicate the protocol does not allow: it fails the run (<c>serverDuplicates</c>).</summary>
    Failure = 0,

    /// <summary>At or below the bound this connection's own <c>ReplayComplete</c> announced: counted apart, fails nothing.</summary>
    Expected = 1,

    /// <summary>Arrived before this connection's <c>ReplayComplete</c>, above what its replay sent: decided when it comes, or a failure when it never does.</summary>
    Pending = 2,
}

/// <summary>A repeat decided later, with its path and arrival time (for the counters and the timelines).</summary>
internal readonly record struct DecidedRepeat(int Path, long At, RepeatVerdict Verdict);

/// <summary>
/// Tells a repeat the protocol allows from one it does not (docs/protocol.md "Kapı ve tampon": after a conversation's gate
/// opened, a live event at or below its replay bound may arrive once more). One instance per virtual client; the caller
/// holds the client's lock.
/// </summary>
/// <remarks>
/// <para>Expected is only: a WebSocket copy on a path other than the replay, the rebroadcast and HTTP (live, live during
/// replay, gap fill, catch-up); of a seq at or below the <c>throughSeq</c> that the connection it arrived on announced for
/// that conversation in its own <c>ReplayComplete</c>; and the first such repeat of that seq on that connection. A conversation named by a
/// <c>ResyncRequired</c> before the <c>ReplayComplete</c> has no bound (the client does not apply its cursor), and neither
/// has a conversation outside the Hello's resume set. Everything else stays a failure: above the bound, without a
/// replay, a third delivery.</para>
/// <para>A conversation's gate opens before the connection's <c>ReplayComplete</c> (the other conversations may still be
/// replaying), so a repeat can arrive before the bound is known. It is decided on arrival when its seq is at or below the
/// highest seq this connection received for that conversation on the replay path while the conversation still replays:
/// the replay sends only <c>from &lt; seq &lt;= throughSeq</c>, and a live frame of a still-replaying conversation passed
/// a gate that <c>Complete</c> opened (every other opening puts a <c>ResyncRequired</c> naming it on the wire first), so
/// the seq is at or below the bound whatever comes later on the connection. Any other early repeat waits and is decided by
/// the <c>ReplayComplete</c>, or is a failure when none applies its bound (the connection ends, a later
/// <c>ResyncRequired</c>).</para>
/// <para>The one allowed repeat is per connection (each connection opens its own gates): a seq's marks are dropped when
/// the next connection is welcomed, and a later copy on the same connection stays a failure.</para>
/// </remarks>
internal sealed class ReplayRepeats
{
    private readonly Dictionary<Guid, long> _bounds = [];
    private readonly Dictionary<Guid, long> _replayed = [];
    private readonly HashSet<(Guid Conversation, long Seq)> _repeated = [];
    private readonly List<(Guid Conversation, long Seq, int Path, long At)> _pending = [];
    private bool _replayOpen;

    /// <summary>Repeats waiting for this connection's <c>ReplayComplete</c> (tests).</summary>
    public int PendingCount => _pending.Count;

    /// <summary>Whether a repeat on <paramref name="path"/> can be the expected one.</summary>
    public static bool Classifies(int path) =>
        path is DeliveryPaths.Live or DeliveryPaths.LiveDuringReplay or DeliveryPaths.GapFill or DeliveryPaths.CatchUp;

    /// <summary>A new connection was welcomed; <paramref name="resumed"/>: its Hello carried a resume set (a <c>ReplayComplete</c> is owed).</summary>
    public void Welcome(bool resumed)
    {
        _bounds.Clear();
        _replayed.Clear();
        _repeated.Clear();
        _replayOpen = resumed;
    }

    /// <summary>A <c>REPLAY</c> frame of <paramref name="conversation"/> with <paramref name="seq"/> arrived on this connection.</summary>
    public void Replayed(Guid conversation, long seq)
    {
        if (!_replayed.TryGetValue(conversation, out long highest) || seq > highest)
        {
            _replayed[conversation] = seq;
        }
    }

    /// <summary>
    /// A server duplicate (a WebSocket copy of a seq whose first arrival was not the client's own HTTP fill) arrived.
    /// <paramref name="replaying"/>: the conversation is still in this connection's replay (in the resume set, no
    /// <c>ResyncRequired</c> named it, no <c>ReplayComplete</c> yet).
    /// </summary>
    public RepeatVerdict Repeat(Guid conversation, long seq, int path, long at, bool replaying)
    {
        // Every server duplicate uses up the seq's one repeat, whatever its path.
        bool firstRepeat = _repeated.Add((conversation, seq));
        if (!Classifies(path) || !firstRepeat)
        {
            // Not a live-path copy, or the seq already had its repeat: a third delivery.
            return RepeatVerdict.Failure;
        }

        if (_bounds.TryGetValue(conversation, out long bound))
        {
            return seq <= bound ? RepeatVerdict.Expected : RepeatVerdict.Failure;
        }

        if (_replayOpen && replaying)
        {
            if (_replayed.TryGetValue(conversation, out long replayedThrough) && seq <= replayedThrough)
            {
                // At or below a seq this connection's replay sent, so at or below the bound Complete opened the gate with.
                return RepeatVerdict.Expected;
            }

            _pending.Add((conversation, seq, path, at));
            return RepeatVerdict.Pending;
        }

        return RepeatVerdict.Failure;
    }

    /// <summary>
    /// This connection's <c>ReplayComplete</c>: the bounds of the conversations whose cursor the client applies
    /// (<paramref name="applies"/>), then the waiting repeats decided into <paramref name="decided"/>.
    /// </summary>
    public void ReplayComplete(IEnumerable<(Guid Conversation, long? ThroughSeq)> cursors, Func<Guid, bool> applies, List<DecidedRepeat> decided)
    {
        foreach ((Guid conversation, long? through) in cursors)
        {
            if (through is { } bound && applies(conversation))
            {
                _bounds[conversation] = bound;
            }
        }

        _replayOpen = false;
        foreach ((Guid conversation, long seq, int path, long at) in _pending)
        {
            bool expected = _bounds.TryGetValue(conversation, out long bound) && seq <= bound;
            decided.Add(new DecidedRepeat(path, at, expected ? RepeatVerdict.Expected : RepeatVerdict.Failure));
        }

        _pending.Clear();
    }

    /// <summary>The connection ended: a repeat still waiting had no <c>ReplayComplete</c> to allow it.</summary>
    public void End(List<DecidedRepeat> decided)
    {
        foreach ((_, _, int path, long at) in _pending)
        {
            decided.Add(new DecidedRepeat(path, at, RepeatVerdict.Failure));
        }

        _pending.Clear();
        _replayOpen = false;
        _bounds.Clear();
        _replayed.Clear();
    }
}
