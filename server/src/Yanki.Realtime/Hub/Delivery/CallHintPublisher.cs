using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Yanki.Cluster.V1;
using Yanki.Core.Calls;
using Yanki.Core.Ids;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using DomainSeatState = Yanki.Core.Domain.CallParticipantState;
using DomainState = Yanki.Core.Domain.CallState;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// M5 (m5-calls; T1, T11; docs/protocol.md "Arama ipucu (T1)"): <see cref="ICallHints"/> over the M3 hint publication. A
/// user hint (<c>USER_HINT</c>, one encode per person, every connection of that person on every <c>api</c> node) carries
/// the person's own state and, while a request holds their seat, its id; the conversation hint
/// (<c>CONVERSATION_HINT</c>, one encode, through the conversation's pipeline to its members) carries no person's field.
/// </summary>
/// <remarks>
/// <para><b>Who is told.</b> When the call's state changed in the write (created, became active, ended): every person
/// with a row, and the conversation's members; otherwise each person whose row changed. The state change is read from
/// the write itself, because the seam gives the call after the write: a created call has every row new; an ended call
/// never takes another write (the state machine answers without one), so a write that leaves it ended ended it; the
/// write that made a call active took a seat at the same instant the store wrote as <c>answered_at</c>.</para>
/// <para><b>Class.</b> A call of a conversation: persistent, overflow scope the conversation (a full outbound queue turns
/// it into <c>ResyncRequired{[C]}</c> by the queue's existing rule; the client then reads <c>GET /api/v1/calls</c>). A
/// link meeting: ephemeral (dropped first, no resync; it never rings).</para>
/// <para>Encoding and queuing only: nothing here awaits I/O; a failure is logged and the hint dropped (the client's read and
/// the server's re-announce and repair restore it).</para>
/// </remarks>
internal sealed class CallHintPublisher(LocalDelivery delivery, TimeProvider time, ILogger<CallHintPublisher> logger) : ICallHints, ICallLocalHints
{
    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "ICallHints never throws for a delivery failure; the read, the re-announce and the repair restore a lost hint.")]
    public ValueTask PublishAsync(CallSnapshot snapshot, IReadOnlyList<CallSeatChange> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(changes);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            long start = Stopwatch.GetTimestamp();
            DateTime now = time.GetUtcNow().UtcDateTime;
            if (!Announced(snapshot))
            {
                // P20: a call whose room was never placed was announced to nobody. While it lives nothing tells of it; its
                // end goes to its conversation only (a device that saw it through a read stops), and no person hint: a
                // person never rung must not be told of a missed call.
                if (snapshot.State == DomainState.Ended)
                {
                    PublishToConversation(snapshot, now, start);
                }

                return ValueTask.CompletedTask;
            }

            bool stateChanged = StateChanged(snapshot, changes);
            if (stateChanged)
            {
                foreach (CallSeat seat in snapshot.Participants)
                {
                    PublishToPerson(snapshot, seat, now, start, localOnly: false);
                }

                PublishToConversation(snapshot, now, start);
            }
            else
            {
                var told = new HashSet<Guid>();
                foreach (CallSeatChange change in changes)
                {
                    if (told.Add(change.UserId) && snapshot.SeatOf(change.UserId) is { } seat)
                    {
                        PublishToPerson(snapshot, seat, now, start, localOnly: false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CallHintLog.PublishFailed(logger, snapshot.CallId, ex);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    int ICallLocalHints.ConnectedUsers => delivery.Targets.UserCount;

    /// <inheritdoc />
    bool ICallLocalHints.IsConnected(Guid userId) => delivery.Targets.OfUser(userId).Length > 0;

    /// <inheritdoc />
    int ICallLocalHints.TellLocal(CallSnapshot snapshot, CallSeat seat, DateTime now)
    {
        if (!Announced(snapshot))
        {
            return 0;
        }

        return PublishToPerson(snapshot, seat, now, Stopwatch.GetTimestamp(), localOnly: true);
    }

    /// <summary>
    /// The repair after a mesh link returned (T1 d): the person hint of every live row of <paramref name="snapshot"/>
    /// whose person has a connection on this node, to those connections only (every node repairs its own). Returns the
    /// hints queued.
    /// </summary>
    internal int RepairLocal(CallSnapshot snapshot, DateTime now)
    {
        if (snapshot.State == DomainState.Ended || !Announced(snapshot))
        {
            return 0;
        }

        int sent = 0;
        long start = Stopwatch.GetTimestamp();
        foreach (CallSeat seat in snapshot.Participants)
        {
            if (seat.State is DomainSeatState.Ringing or DomainSeatState.Joined && delivery.Targets.OfUser(seat.UserId).Length > 0)
            {
                sent += PublishToPerson(snapshot, seat, now, start, localOnly: true);
            }
        }

        return sent;
    }

    /// <summary>The call hint of one person, encoded once (persistent for a call of a conversation, ephemeral otherwise).</summary>
    internal static EncodedFrame Encode(CallSnapshot snapshot, CallSeat? own, DateTime now) =>
        EncodedFrame.Encode(CallFrames.Hint(snapshot, own, now), ephemeral: snapshot.ConversationId is null);

    /// <summary>
    /// Whether the write that produced <paramref name="snapshot"/> changed the call's state (see the remarks): every row
    /// new (created), ended, or active with a seat taken at the instant the call became active.
    /// </summary>
    internal static bool StateChanged(CallSnapshot snapshot, IReadOnlyList<CallSeatChange> changes)
    {
        if (snapshot.State == DomainState.Ended)
        {
            return true;
        }

        if (changes.Count > 0 && changes.All(static c => c.From is null) && changes.Count >= snapshot.Participants.Count)
        {
            return true;
        }

        if (snapshot.State == DomainState.Active && snapshot.AnsweredAt is { } answered)
        {
            foreach (CallSeatChange change in changes)
            {
                if (change.SeatTaken && change.From != DomainSeatState.Joined && snapshot.SeatOf(change.UserId)?.JoinedAt == answered)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private int PublishToPerson(CallSnapshot snapshot, CallSeat seat, DateTime now, long start, bool localOnly)
    {
        if (RingOver(snapshot, seat, now))
        {
            // A row still RINGING in the snapshot whose deadline has passed (a repair, a re-announce or a write's hint
            // built a moment after the deadline): a hint would say RINGING with no time left. The server's clock has
            // decided it is missed; the write that records MISSED (the deadline job, or any event on the call) tells
            // the person. Nothing is sent, so no device rings past the deadline.
            return 0;
        }

        EncodedFrame encoded = Encode(snapshot, seat, now);
        Guid scope = encoded.Ephemeral ? Guid.Empty : snapshot.ConversationId ?? Guid.Empty;
        string kind = DeliveryMetrics.Values.HintKind(encoded.TypeTag);
        delivery.Metrics.Encoded(kind);
        if (!localOnly)
        {
            delivery.Bus.Publish(new ClusterEvent(
                EventKind.UserHint, UuidV7.Shared.Next(), snapshot.ConversationId ?? Guid.Empty, 0, 0, 0, [seat.UserId], null, encoded));
        }

        int delivered = delivery.DeliverToUser(seat.UserId, encoded, scope);
        delivery.Metrics.Delivered(kind, DeliveryMetrics.Values.Live, delivered);
        delivery.Metrics.FanOutFinished(kind, start);
        return delivered;
    }

    /// <summary>
    /// Whether the call may be told of (P20): its room is placed. A call is announced only after its placement, and a
    /// placement is never taken away, so a call without one (its start failed to place it, or the start's request died
    /// between the insert and the placement) was announced to nobody: no write's hint, re-announce or repair tells of it.
    /// </summary>
    internal static bool Announced(CallSnapshot snapshot) => snapshot.MediaNode is not null;

    /// <summary>Whether <paramref name="seat"/> rings in a live call whose ring deadline is at or before <paramref name="now"/>.</summary>
    internal static bool RingOver(CallSnapshot snapshot, CallSeat seat, DateTime now) =>
        seat.State == DomainSeatState.Ringing && snapshot.State != DomainState.Ended && CallFrames.RingRemainingMs(snapshot, now) == 0;

    private void PublishToConversation(CallSnapshot snapshot, DateTime now, long start)
    {
        if (snapshot.ConversationId is not { } conversationId)
        {
            return;
        }

        EncodedFrame encoded = Encode(snapshot, own: null, now);
        string kind = DeliveryMetrics.Values.HintKind(encoded.TypeTag);
        delivery.Metrics.Encoded(kind);
        delivery.Bus.Publish(new ClusterEvent(EventKind.ConversationHint, UuidV7.Shared.Next(), conversationId, 0, 0, 0, [], null, encoded));
        if (delivery.Targets.UserCount > 0)
        {
            delivery.Post(conversationId, new HintWork(encoded, 0, [], conversationId, kind, start));
        }
    }
}

/// <summary>Log lines of the call hints in <c>Yanki.Realtime</c> (5010–5019). Call ids and counts only.</summary>
internal static partial class CallHintLog
{
    [LoggerMessage(EventId = 5010, Level = LogLevel.Warning,
        Message = "Call {CallId}: a call hint could not be published; the clients' read and the re-announce restore it.")]
    public static partial void PublishFailed(ILogger logger, Guid callId, Exception exception);

    [LoggerMessage(EventId = 5011, Level = LogLevel.Debug,
        Message = "Call repair after a mesh link event: {Calls} live calls read, {Hints} hints queued to local connections in {ElapsedMs} ms.")]
    public static partial void RepairDone(ILogger logger, int calls, int hints, double elapsedMs);

    [LoggerMessage(EventId = 5012, Level = LogLevel.Warning,
        Message = "Call repair after a mesh link event failed; the clients' read and the re-announce restore the hints.")]
    public static partial void RepairFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5013, Level = LogLevel.Warning,
        Message = "The web push public key could not be read for the connection announcement; the last good key stays announced until the next read.")]
    public static partial void PushKeyReadFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5014, Level = LogLevel.Warning,
        Message = "The ring announcer's pass ran past its budget of {BudgetMs} ms after {Calls} ringing calls; the next pass starts with the calls it did not reach.")]
    public static partial void AnnounceOverran(ILogger logger, long budgetMs, int calls);

    [LoggerMessage(EventId = 5015, Level = LogLevel.Warning,
        Message = "The ring announcer's pass was cancelled at {LimitMs} ms; the next pass runs as usual.")]
    public static partial void AnnounceCancelled(ILogger logger, long limitMs);

    [LoggerMessage(EventId = 5016, Level = LogLevel.Warning,
        Message = "The ring announcer's pass failed; the next pass runs as usual and the clients' read restores a lost ring.")]
    public static partial void AnnounceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5017, Level = LogLevel.Debug,
        Message = "Ring announcer: {Calls} ringing calls read, {Hints} hints and {Stops} stops sent to local connections in {ElapsedMs} ms.")]
    public static partial void AnnouncePass(ILogger logger, int calls, int hints, int stops, double elapsedMs);
}
