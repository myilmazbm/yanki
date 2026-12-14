using Microsoft.Extensions.Logging;
using Yanki.Core.Domain;
using Yanki.Core.Push;
using Yanki.Push.Sender;

namespace Yanki.Push.Rule;

/// <summary>Where the rule hands a push it decided (the sender's queue; a test's list).</summary>
internal interface IPushQueue
{
    /// <summary>Queues <paramref name="work"/>; false when it was dropped.</summary>
    bool Queue(PushWork work);
}

/// <summary>
/// M5 (T15 a): the push rule, one pass at a time, on the <c>api</c> node that owns it (<see cref="PushRuleWorker"/>).
/// Candidates come from a time-ordered read of new messages (the search feed's pattern; the send path is not touched)
/// and from the call rows (a row that rings; a person's own row that ended missed, P13). Per device
/// (docs/protocol.md "Push kuralı (T15 a)"): a subscription of an ended session is never read; a session with an open
/// connection here gets nothing; while another device of the person is connected anywhere (<see cref="IPushPresence"/>),
/// a message waits <see cref="PushContract.OtherDeviceDelay"/> and is not pushed if read meanwhile; a ring is not delayed
/// and ignores mute and level; a missed call honours them. Not thread-safe: one pass at a time.
/// </summary>
internal sealed class PushRuleEngine(
    IPushRuleSource source,
    IPushSubscriptionStore subscriptions,
    IPushPresence presence,
    IPushQueue queue,
    PushMetrics metrics,
    TimeProvider time,
    ILogger<PushRuleEngine> logger)
{
    /// <summary>A message newer than SQL Server's clock less this is left for the next pass (ids are made before the commit).</summary>
    public static readonly TimeSpan SettleMargin = TimeSpan.FromSeconds(1);

    /// <summary>The oldest message a new owner still pushes (a cursor older than this starts here instead).</summary>
    public static readonly TimeSpan MaxReplay = TimeSpan.FromMinutes(1);

    /// <summary>Messages read per page.</summary>
    public const int PageSize = 500;

    /// <summary>Pages read per pass at most (a backlog drains over several passes).</summary>
    public const int MaxPagesPerPass = 20;

    /// <summary>Delayed pushes held at most; beyond it a push is dropped and counted.</summary>
    public const int MaxDelayed = 100_000;

    /// <summary>Ringing rows followed at most.</summary>
    public const int MaxTracked = 100_000;

    /// <summary>A row seen ringing whose state stays ringing past its deadline is followed this long, then forgotten.</summary>
    public static readonly TimeSpan MaxUnresolved = TimeSpan.FromMinutes(10);

    private readonly PriorityQueue<DelayedPush, DateTimeOffset> _delayed = new();
    private readonly Dictionary<(Guid CallId, Guid UserId), TrackedRing> _ringing = [];
    private long _delayOverflow;

    /// <summary>The message id the next read starts after; null before the first pass.</summary>
    public Guid? Cursor { get; private set; }

    /// <summary>Pushes waiting for the other-device delay (diagnostic, tests).</summary>
    public int DelayedCount => _delayed.Count;

    /// <summary>Starts over from <paramref name="cursor"/>: nothing delayed, no ringing row followed (a new ownership).</summary>
    public void Reset(Guid? cursor)
    {
        Cursor = cursor;
        _delayed.Clear();
        _ringing.Clear();
    }

    /// <summary>One pass: new messages, the delayed pushes that are due, the call rows. Returns the messages read.</summary>
    public async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        int read = await MessagesAsync(cancellationToken);
        await DueAsync(cancellationToken);
        await CallsAsync(cancellationToken);
        return read;
    }

    private async Task<int> MessagesAsync(CancellationToken cancellationToken)
    {
        Cursor ??= await source.ReadStartCursorAsync(SettleMargin, cancellationToken);
        int total = 0;
        for (int page = 0; page < MaxPagesPerPass; page++)
        {
            MessagePage read = await source.ReadMessagesAsync(Cursor, SettleMargin, MaxReplay, PageSize, cancellationToken);
            if (read.LastMessageId is not { } last)
            {
                break;
            }

            total += read.MessageCount;
            var reached = new List<MessageCandidate>();
            foreach (MessageCandidate row in read.Rows)
            {
                if (row.RecipientId is { } recipient
                    && PushRule.MessageReaches(row.Type, row.Level, muted: false, PushRule.Mentions(row.Mentions, recipient, out bool everyone), everyone))
                {
                    reached.Add(row);
                }
            }

            if (reached.Count > 0)
            {
                await DecideMessagesAsync(reached, cancellationToken);
            }

            // The cursor moves only once the page's pushes are decided: a failed pass reads the page again.
            Cursor = last;
            if (read.MessageCount < PageSize)
            {
                break;
            }
        }

        return total;
    }

    private async Task DecideMessagesAsync(List<MessageCandidate> reached, CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        ILookup<Guid, PushTarget> targets = await TargetsAsync(reached.Select(r => r.RecipientId!.Value), now, cancellationToken);
        foreach (MessageCandidate row in reached)
        {
            Guid user = row.RecipientId!.Value;
            DateTimeOffset origin = MessageTime(row.MessageId);
            foreach (PushTarget target in targets[user])
            {
                if (presence.IsSessionConnectedHere(target.SessionId))
                {
                    metrics.Decision(PushPayloadKind.Message, PushMetrics.Decisions.Connected);
                }
                else if (presence.IsUserOnline(user))
                {
                    metrics.Decision(PushPayloadKind.Message, PushMetrics.Decisions.Delayed);
                    Delay(new DelayedPush(user, target.SessionId, row.ConversationId, row.MessageId, row.Seq, origin), now + PushContract.OtherDeviceDelay);
                }
                else
                {
                    metrics.Decision(PushPayloadKind.Message, PushMetrics.Decisions.Now);
                    queue.Queue(new PushWork(target, WebPushPayload.ForMessage(row.ConversationId, row.MessageId), origin, origin + TimeSpan.FromDays(1)));
                }
            }
        }
    }

    private void Delay(DelayedPush push, DateTimeOffset due)
    {
        if (_delayed.Count >= MaxDelayed)
        {
            metrics.Attempt(PushPayloadKind.Message, PushMetrics.Outcomes.Overflow);
            if (++_delayOverflow % 1000 == 1)
            {
                PushLog.Overflow(logger, "delay", _delayOverflow);
            }

            return;
        }

        _delayed.Enqueue(push, due);
    }

    private async Task DueAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        var due = new List<DelayedPush>();
        while (_delayed.TryPeek(out DelayedPush? push, out DateTimeOffset at) && at <= now)
        {
            _delayed.Dequeue();
            due.Add(push);
        }

        if (due.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<(Guid ConversationId, Guid UserId), long> read =
            await source.ReadLastReadAsync([.. due.Select(d => (d.ConversationId, d.UserId)).Distinct()], cancellationToken);

        // The subscriptions are read again: a session that ended in the ten seconds (a sign-out on a shared computer)
        // is no longer among them, and its push does not go.
        ILookup<Guid, PushTarget> targets = await TargetsAsync(due.Select(d => d.UserId), now, cancellationToken);
        foreach (DelayedPush push in due)
        {
            if (!read.TryGetValue((push.ConversationId, push.UserId), out long lastRead) || lastRead >= push.Seq)
            {
                metrics.Decision(PushPayloadKind.Message, PushMetrics.Decisions.ReadMeanwhile);
                continue;
            }

            PushTarget? target = targets[push.UserId].FirstOrDefault(t => t.SessionId == push.SessionId);
            if (target is null)
            {
                metrics.Decision(PushPayloadKind.Message, PushMetrics.Decisions.SessionEnded);
            }
            else if (presence.IsSessionConnectedHere(target.SessionId))
            {
                metrics.Decision(PushPayloadKind.Message, PushMetrics.Decisions.Connected);
            }
            else
            {
                queue.Queue(new PushWork(target, WebPushPayload.ForMessage(push.ConversationId, push.MessageId), push.Origin, push.Origin + TimeSpan.FromDays(1)));
            }
        }
    }

    private async Task CallsAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        IReadOnlyList<RingingRow> rows = await source.ReadRingingAsync(cancellationToken);
        var current = new HashSet<(Guid, Guid)>();
        var fresh = new List<RingingRow>();
        foreach (RingingRow row in rows)
        {
            (Guid, Guid) key = (row.CallId, row.UserId);
            current.Add(key);
            if (!_ringing.ContainsKey(key) && _ringing.Count < MaxTracked)
            {
                _ringing[key] = new TrackedRing(row.ConversationId, now);
                fresh.Add(row);
            }
        }

        if (fresh.Count > 0)
        {
            ILookup<Guid, PushTarget> targets = await TargetsAsync(fresh.Select(r => r.UserId), now, cancellationToken);
            foreach (RingingRow row in fresh)
            {
                // A ring is a call rule: no delay, mute and level do not stop it (P16); only an open connection here does.
                foreach (PushTarget target in targets[row.UserId])
                {
                    if (presence.IsSessionConnectedHere(target.SessionId))
                    {
                        metrics.Decision(PushPayloadKind.IncomingCall, PushMetrics.Decisions.Connected);
                        continue;
                    }

                    metrics.Decision(PushPayloadKind.IncomingCall, PushMetrics.Decisions.Now);
                    queue.Queue(new PushWork(
                        target,
                        WebPushPayload.ForIncomingCall(row.ConversationId, row.CallId),
                        new DateTimeOffset(row.StartedAt, TimeSpan.Zero),
                        new DateTimeOffset(row.RingDeadline, TimeSpan.Zero)));
                }
            }
        }

        // Rows no longer ringing: those that ended missed are told (P13: the person's own row, never the card).
        List<(Guid CallId, Guid UserId)> left = [.. _ringing.Keys.Where(k => !current.Contains(k))];
        if (left.Count == 0)
        {
            return;
        }

        IReadOnlyList<ParticipantNow> states = await source.ReadParticipantsAsync(left, cancellationToken);
        var byKey = states.ToDictionary(s => (s.CallId, s.UserId));
        var missed = new List<ParticipantNow>();
        foreach ((Guid CallId, Guid UserId) key in left)
        {
            if (byKey.TryGetValue(key, out ParticipantNow? state) && state.State == CallParticipantState.Ringing)
            {
                // Past its deadline but not yet ended by the deadline job: followed until it does, for a while.
                if (now - _ringing[key].Since > MaxUnresolved)
                {
                    _ringing.Remove(key);
                }

                continue;
            }

            _ringing.Remove(key);
            if (state is { State: CallParticipantState.Missed, ConversationId: not null, Member: true }
                && PushRule.MissedCallReaches(state.Level, state.Muted))
            {
                missed.Add(state);
            }
        }

        if (missed.Count == 0)
        {
            return;
        }

        ILookup<Guid, PushTarget> missedTargets = await TargetsAsync(missed.Select(m => m.UserId), now, cancellationToken);
        foreach (ParticipantNow state in missed)
        {
            foreach (PushTarget target in missedTargets[state.UserId])
            {
                if (presence.IsSessionConnectedHere(target.SessionId))
                {
                    metrics.Decision(PushPayloadKind.MissedCall, PushMetrics.Decisions.Connected);
                    continue;
                }

                metrics.Decision(PushPayloadKind.MissedCall, PushMetrics.Decisions.Now);
                queue.Queue(new PushWork(target, WebPushPayload.ForMissedCall(state.ConversationId!.Value, state.CallId), now, now + TimeSpan.FromDays(1)));
            }
        }
    }

    private async Task<ILookup<Guid, PushTarget>> TargetsAsync(IEnumerable<Guid> users, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Guid[] distinct = [.. users.Distinct()];
        IReadOnlyList<PushTarget> targets = await subscriptions.ReadForUsersAsync(distinct, now.UtcDateTime, cancellationToken);
        return targets.ToLookup(t => t.UserId);
    }

    /// <summary>The write time of a message: its UUIDv7's 48-bit millisecond timestamp.</summary>
    internal static DateTimeOffset MessageTime(Guid messageId)
    {
        Span<byte> bytes = stackalloc byte[16];
        messageId.TryWriteBytes(bytes, bigEndian: true, out _);
        long ms = ((long)bytes[0] << 40) | ((long)bytes[1] << 32) | ((long)bytes[2] << 24) | ((long)bytes[3] << 16) | ((long)bytes[4] << 8) | bytes[5];
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    private sealed record DelayedPush(Guid UserId, Guid SessionId, Guid ConversationId, Guid MessageId, long Seq, DateTimeOffset Origin);

    private sealed record TrackedRing(Guid ConversationId, DateTimeOffset Since);
}
