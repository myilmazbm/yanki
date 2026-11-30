using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>One unit of work for a conversation's pipeline.</summary>
internal abstract class PipelineWork
{
    protected PipelineWork(long startTimestamp) => StartTimestamp = startTimestamp;

    /// <summary>When the event was accepted (Stopwatch timestamp).</summary>
    public long StartTimestamp { get; }
}

/// <summary>A <c>MessageAppended</c> for the sequencer.</summary>
internal sealed class MessageWork(SequencedMessage message) : PipelineWork(message.StartTimestamp)
{
    public SequencedMessage Message { get; } = message;
}

/// <summary>
/// A <c>MessageChanged</c> (state-based, no sequencer). <see cref="VisibleSeq"/> is the changed message's seq
/// when known (local events); a peer event carries none, see <see cref="LocalDelivery.OnPeerEvent"/>.
/// </summary>
internal sealed class ChangedWork(EncodedFrame frame, long rev, long visibleSeq, long membersRev, long startTimestamp) : PipelineWork(startTimestamp)
{
    public EncodedFrame Frame { get; } = frame;

    public long Rev { get; } = rev;

    public long VisibleSeq { get; } = visibleSeq;

    public long MembersRev { get; } = membersRev;
}

/// <summary>A membership hint: to every member after the change and to <see cref="ExtraRecipients"/>.</summary>
internal sealed class MembershipWork(EncodedFrame frame, long membersRev, IReadOnlyList<Guid> extraRecipients, IReadOnlyList<Guid>? initialMembers, long startTimestamp)
    : PipelineWork(startTimestamp)
{
    public EncodedFrame Frame { get; } = frame;

    public long MembersRev { get; } = membersRev;

    /// <summary>Removed users (they get the hint too).</summary>
    public IReadOnlyList<Guid> ExtraRecipients { get; } = extraRecipients;

    /// <summary>A local <c>ConversationCreated</c>: the initial members, so no member read is needed.</summary>
    public IReadOnlyList<Guid>? InitialMembers { get; } = initialMembers;
}

/// <summary>
/// M3: a conversation-scoped hint (<c>ConversationUpdated</c>, or <c>TeamUpdated</c> routed through the team's General
/// channel): to every member of the conversation at <see cref="MembersRev"/> or later, whatever their visibility
/// frontier (a hint names no message), and to <see cref="ExtraRecipients"/> that are not members. Never through the
/// sequencer or the replay gate.
/// </summary>
internal sealed class HintWork(EncodedFrame frame, long membersRev, IReadOnlyList<Guid> extraRecipients, Guid overflowScope, string kind, long startTimestamp)
    : PipelineWork(startTimestamp)
{
    public EncodedFrame Frame { get; } = frame;

    public long MembersRev { get; } = membersRev;

    /// <summary>Users that get the hint besides the members (a team's users whose own membership changed).</summary>
    public IReadOnlyList<Guid> ExtraRecipients { get; } = extraRecipients;

    /// <summary>The conversation that scopes an overflow on the outbound queues (empty for an ephemeral hint).</summary>
    public Guid OverflowScope { get; } = overflowScope;

    /// <summary>The <c>kind</c> metric tag.</summary>
    public string Kind { get; } = kind;
}

/// <summary>A <c>TypingIndicator</c> to the connections focused on the conversation.</summary>
internal sealed class TypingWork(EncodedFrame frame, Guid senderUserId, bool fromPeer, long startTimestamp) : PipelineWork(startTimestamp)
{
    public EncodedFrame Frame { get; } = frame;

    public Guid SenderUserId { get; } = senderUserId;

    public bool FromPeer { get; } = fromPeer;
}

/// <summary>The gap timer fired.</summary>
internal sealed class GapTimerWork() : PipelineWork(0)
{
    public static GapTimerWork Instance { get; } = new();
}

/// <summary>
/// The serial pipeline of one conversation on this node: every event of the conversation passes it in arrival
/// order, one at a time, so a member-cache reload or a gap fill holds the conversation's later events behind
/// it (plan T4) without holding any other conversation. Runs on the thread pool only while it has work.
/// </summary>
/// <remarks>
/// <para>Owns the conversation's <see cref="Sequencer"/> (T2). A missing seq is waited for
/// <c>SequencerGapFillDelayMs</c>; then, or at once when the buffer is full, it is read from SQL
/// (<see cref="IDeliveryReader.ReadForwardAsync"/>, membership applied through
/// <see cref="IConversationMembership.GetAtLeastAsync"/> with the page's <c>members_rev</c>). A failed fill
/// sends <c>ResyncRequired{[C]}</c> to the local members and delivers what it holds; it never waits again for
/// the same seqs.</para>
/// <para>A pipeline with nothing pending is retired after <c>SequencerIdleTimeoutMs</c> without events.</para>
/// </remarks>
internal sealed class ConversationPipeline : IThreadPoolWorkItem
{
    /// <summary>A gap larger than this is not read from SQL: the local members resync instead.</summary>
    internal const int MaxFillRows = 1_000;

    private const int FillPageSize = 500;

    private readonly LocalDelivery _owner;
    private readonly Lock _gate = new();
    private readonly Queue<PipelineWork> _inbox = new();
    private readonly Sequencer _sequencer;
    private readonly List<SequencedMessage> _ready = [];
    private bool _running;
    private bool _retired;
    private long _lastActivityTicks;
    private ITimer? _gapTimer;
    private DateTimeOffset _gapDeadline;

    public ConversationPipeline(LocalDelivery owner, Guid conversationId)
    {
        _owner = owner;
        ConversationId = conversationId;
        _sequencer = new Sequencer(owner.Options.SequencerBufferCapacity);
        _lastActivityTicks = owner.TimeProvider.GetUtcNow().UtcTicks;
    }

    public Guid ConversationId { get; }

    /// <summary>The sequencer (tests).</summary>
    internal Sequencer Sequencer => _sequencer;

    /// <summary>Work is queued or running (tests).</summary>
    internal bool IsBusy
    {
        get
        {
            lock (_gate)
            {
                return _running || _inbox.Count > 0;
            }
        }
    }

    /// <summary>Queues work; false when the pipeline was retired (the caller makes a new one).</summary>
    public bool TryPost(PipelineWork work)
    {
        lock (_gate)
        {
            if (_retired)
            {
                return false;
            }

            _inbox.Enqueue(work);
            _lastActivityTicks = _owner.TimeProvider.GetUtcNow().UtcTicks;
            if (_running)
            {
                return true;
            }

            _running = true;
        }

        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        return true;
    }

    /// <summary>
    /// Retires the pipeline when it has been idle since <paramref name="idleBeforeTicks"/> and holds nothing.
    /// With <paramref name="dropPending"/> (the node has no live target, so a waiting message has nobody to go
    /// to) messages waiting for a gap do not keep it alive.
    /// </summary>
    public bool TryRetire(long idleBeforeTicks, bool dropPending = false)
    {
        lock (_gate)
        {
            if (_running || _inbox.Count > 0 || (!dropPending && _sequencer.PendingCount > 0) || _lastActivityTicks > idleBeforeTicks)
            {
                return false;
            }

            _retired = true;
        }

        _gapTimer?.Dispose();
        return true;
    }

    void IThreadPoolWorkItem.Execute() => _ = RunAsync();

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One failing event must not stop the conversation's pipeline; the failure is logged and the next event runs.")]
    private async Task RunAsync()
    {
        while (true)
        {
            PipelineWork? work;
            lock (_gate)
            {
                if (!_inbox.TryDequeue(out work))
                {
                    _running = false;
                    return;
                }
            }

            try
            {
                await ProcessAsync(work);
            }
            catch (OperationCanceledException) when (_owner.Stopping.IsCancellationRequested)
            {
                lock (_gate)
                {
                    _inbox.Clear();
                    _running = false;
                }

                return;
            }
            catch (Exception ex)
            {
                ForgetReady();
                DeliveryLog.DeliveryFailure(_owner.Logger, ex);
            }
        }
    }

    private ValueTask ProcessAsync(PipelineWork work) => work switch
    {
        MessageWork message => OnMessageAsync(message.Message),
        GapTimerWork => OnGapTimerAsync(),
        ChangedWork changed => OnChangedAsync(changed),
        MembershipWork membership => OnMembershipAsync(membership),
        HintWork hint => OnHintAsync(hint),
        TypingWork typing => OnTypingAsync(typing),
        _ => ValueTask.CompletedTask,
    };

    private async ValueTask OnMessageAsync(SequencedMessage message)
    {
        _sequencer.Offer(message, _ready);
        if (_ready.Count > 0)
        {
            await DeliverReadyAsync(0);
        }

        if (_sequencer.PendingCount == 0)
        {
            _gapDeadline = default;
            return;
        }

        if (_sequencer.IsFull)
        {
            await FillAsync();
            return;
        }

        ArmGapTimer();
    }

    private async ValueTask OnGapTimerAsync()
    {
        if (_sequencer.PendingCount == 0 || _gapDeadline == default)
        {
            return;
        }

        if (_owner.TimeProvider.GetUtcNow() < _gapDeadline)
        {
            // A stale tick from an earlier arming: wait for the rest.
            _gapTimer?.Change(_gapDeadline - _owner.TimeProvider.GetUtcNow(), Timeout.InfiniteTimeSpan);
            return;
        }

        await FillAsync();
    }

    private void ArmGapTimer()
    {
        if (_gapDeadline != default)
        {
            return;
        }

        TimeSpan delay = TimeSpan.FromMilliseconds(_owner.Options.SequencerGapFillDelayMs);
        _gapDeadline = _owner.TimeProvider.GetUtcNow() + delay;
        _gapTimer ??= _owner.TimeProvider.CreateTimer(
            static state => ((ConversationPipeline)state!).TryPost(GapTimerWork.Instance),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _gapTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any failure of the fill read ends the wait the same way (T2): resync and deliver what is held.")]
    private async ValueTask FillAsync()
    {
        _gapDeadline = default;
        _gapTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (!_sequencer.TryGetGap(out long afterSeq, out long throughSeq))
        {
            return;
        }

        long missing = throughSeq - afterSeq;
        if (missing > MaxFillRows)
        {
            _owner.LogGapTooLarge(missing);
            _sequencer.GiveUp(_ready);
            await _owner.SendConversationResyncAsync(ConversationId, DeliveryMetrics.Values.GapTooLarge);
            await DeliverReadyAsync(0);
            return;
        }

        var rows = new Dictionary<long, SequencedMessage>();
        long membersRev = 0;
        bool ok = true;
        Exception? failure = null;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            long cursor = afterSeq;
            while (cursor < throughSeq)
            {
                ForwardPage? page = await _owner.Readers.Delivery.ReadForwardAsync(
                    ConversationId, cursor, throughSeq, (int)Math.Min(FillPageSize, throughSeq - cursor), _owner.Stopping);
                if (page is null)
                {
                    ok = false;
                    break;
                }

                membersRev = Math.Max(membersRev, page.MembersRev);
                if (page.Messages.Count == 0)
                {
                    break;
                }

                foreach (ChatMessageRecord row in page.Messages)
                {
                    rows[row.Seq] = SequencedMessage.FromSql(row, page.MembersRev, DeliveryPath.GapFill, start);
                }

                cursor = page.Messages[^1].Seq;
            }
        }
        catch (OperationCanceledException) when (_owner.Stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ok = false;
            failure = ex;
        }

        if (ok && _sequencer.ApplyFill(rows, _ready) == 0)
        {
            _owner.Metrics.GapFill(ok: true);
            await DeliverReadyAsync(membersRev);
            return;
        }

        // Read failed, or rows the waiting seqs imply were not there: never wait again for them.
        _owner.Metrics.GapFill(ok: false);
        DeliveryLog.GapFillFailed(_owner.Logger, failure);
        if (!ok)
        {
            _sequencer.GiveUp(_ready);
        }

        await _owner.SendConversationResyncAsync(ConversationId, DeliveryMetrics.Values.GapFillFailed);
        await DeliverReadyAsync(membersRev);
    }

    /// <summary>Delivers <see cref="_ready"/> with a membership at least as new as every message's write.</summary>
    private async ValueTask DeliverReadyAsync(long minMembersRev)
    {
        long membersRev = minMembersRev;
        foreach (SequencedMessage message in _ready)
        {
            membersRev = Math.Max(membersRev, message.MembersRev);
        }

        ConversationMembership? membership = await _owner.LoadMembershipAsync(ConversationId, membersRev);
        if (membership is null)
        {
            // No such conversation, or the member list could not be read (the members were asked to resync when
            // a cached list named them). Not fanned out, so not delivered: a later catch-up row, re-broadcast or
            // gap fill of these seqs is delivered (T2).
            ForgetReady();
            return;
        }

        foreach (SequencedMessage message in _ready)
        {
            EncodedFrame frame = message.GetFrame(_owner.EncodeMessage);
            int delivered = _owner.FanOutMessage(membership, frame, ConversationId, GatedKind.Appended, message.Seq, 0, message.Seq);
            string path = DeliveryMetrics.Values.Path(message.Path);
            _owner.Metrics.Delivered(DeliveryMetrics.Values.MessageAppended, path, delivered);
            _owner.Metrics.FanOutFinished(DeliveryMetrics.Values.MessageAppended, message.StartTimestamp);
        }

        _ready.Clear();
    }

    /// <summary>Drops <see cref="_ready"/> without delivering it, so the sequencer does not count it as delivered.</summary>
    private void ForgetReady()
    {
        foreach (SequencedMessage message in _ready)
        {
            _sequencer.Forget(message.Seq);
        }

        _ready.Clear();
    }

    private async ValueTask OnChangedAsync(ChangedWork work)
    {
        ConversationMembership? membership = await _owner.LoadMembershipAsync(ConversationId, work.MembersRev);
        if (membership is null)
        {
            return;
        }

        int delivered = _owner.FanOutMessage(membership, work.Frame, ConversationId, GatedKind.Changed, 0, work.Rev, work.VisibleSeq);
        _owner.Metrics.Delivered(DeliveryMetrics.Values.MessageChanged, DeliveryMetrics.Values.Live, delivered);
        _owner.Metrics.FanOutFinished(DeliveryMetrics.Values.MessageChanged, work.StartTimestamp);
    }

    private async ValueTask OnMembershipAsync(MembershipWork work)
    {
        int delivered = 0;
        if (work.InitialMembers is { } initial)
        {
            foreach (Guid user in initial)
            {
                delivered += _owner.DeliverToUser(user, work.Frame, ConversationId);
            }
        }
        else
        {
            ConversationMembership? membership = await _owner.LoadMembershipAsync(ConversationId, work.MembersRev);
            if (membership is not null)
            {
                IReadOnlyList<MemberRecord> members = membership.Members;
                for (int i = 0; i < members.Count; i++)
                {
                    delivered += _owner.DeliverToUser(members[i].UserId, work.Frame, ConversationId);
                }

                _owner.RevalidateFocus(ConversationId, membership);
            }

            foreach (Guid removed in work.ExtraRecipients)
            {
                if (membership is null || !membership.IsMember(removed))
                {
                    delivered += _owner.DeliverToUser(removed, work.Frame, ConversationId);
                }
            }
        }

        _owner.Metrics.Delivered(DeliveryMetrics.Values.MembershipChanged, DeliveryMetrics.Values.Live, delivered);
        _owner.Metrics.FanOutFinished(DeliveryMetrics.Values.MembershipChanged, work.StartTimestamp);
    }

    private async ValueTask OnHintAsync(HintWork work)
    {
        int delivered = 0;
        ConversationMembership? membership = await _owner.LoadMembershipAsync(ConversationId, work.MembersRev, resyncOnFailure: !work.Frame.Ephemeral);
        if (membership is not null)
        {
            // Every member, whatever the visibility frontier; the smaller of the member list and the local users is walked.
            delivered = _owner.FanOutMessage(membership, work.Frame, work.OverflowScope, GatedKind.None, 0, 0, long.MaxValue);
        }

        IReadOnlyList<Guid> extra = work.ExtraRecipients;
        for (int i = 0; i < extra.Count; i++)
        {
            if (membership is null || !membership.IsMember(extra[i]))
            {
                delivered += _owner.DeliverToUser(extra[i], work.Frame, work.OverflowScope);
            }
        }

        _owner.Metrics.Delivered(work.Kind, DeliveryMetrics.Values.Live, delivered);
        _owner.Metrics.FanOutFinished(work.Kind, work.StartTimestamp);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Typing is ephemeral: when the member list cannot be read it is dropped.")]
    private async ValueTask OnTypingAsync(TypingWork work)
    {
        DeliveryTarget[] focused = _owner.Targets.FocusedOn(ConversationId);
        if (focused.Length == 0)
        {
            return;
        }

        ConversationMembership? membership;
        try
        {
            membership = await _owner.Membership.GetAsync(ConversationId, _owner.Stopping);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }

        if (membership is null || (work.FromPeer && !membership.IsMember(work.SenderUserId)))
        {
            return;
        }

        int delivered = 0;
        foreach (DeliveryTarget target in focused)
        {
            if (target.UserId != work.SenderUserId && membership.IsMember(target.UserId)
                && target.Connection.EnqueueShared(work.Frame, ConversationId))
            {
                delivered++;
            }
        }

        _owner.Metrics.Delivered(DeliveryMetrics.Values.Typing, DeliveryMetrics.Values.Live, delivered);
    }
}
