namespace Yanki.Core.Media;

/// <summary>
/// M5 (T4, T5, T6): what the media side tells the call code. Every event names the node and LiveKit's room id it came
/// from; an event of another node or another room than the call's placement is ignored (the same room name on two
/// nodes is two rooms), and a participant event whose LiveKit session id is not the one holding the seat is ignored (an
/// old connection's leave cannot close a new one). Both checks are the state machine's (the call events carry the
/// source as a <c>CallPlacement</c>), and <c>ICallStore.ApplyAsync</c> writes only while the call's version and placement
/// are the ones decided on: a move that commits between the read and the write makes the write lose, and the decision
/// made again on the moved call ignores the event.
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-calls (it decides with <c>Yanki.Core.Calls.CallStateMachine</c>, writes with
/// <c>ICallStore</c>, then publishes with <c>ICallHints</c> and calls <see cref="IMediaRooms"/> for the decision's
/// effects, after the commit). <b>Called by</b> m5-livekit's webhook endpoint (after the signature and body-hash check)
/// and m5-calls-jobs' reconciliation (for each difference it finds between SQL and the node's listing).</para>
/// <para><b>Promises.</b> Idempotent: webhooks are retried and may arrive twice or late; a repeated or stale event changes
/// nothing and answers <see cref="MediaEventOutcome.Ignored"/>. Never throws for an unknown call or room (answers
/// <see cref="MediaEventOutcome.UnknownCall"/>): the webhook answers 200 either way so LiveKit stops retrying.
/// <b>What it may log</b>: the outcome, the node, the call id; never a user id together with the call.</para>
/// </remarks>
public interface IMediaEvents
{
    /// <summary>LiveKit says the participant connected (<c>participant_joined</c>, or seen in the reconciliation's listing).</summary>
    Task<MediaEventOutcome> ParticipantJoinedAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken);

    /// <summary>LiveKit says the connection with this session id ended (<c>participant_left</c>); ignored unless that connection holds the seat.</summary>
    Task<MediaEventOutcome> ParticipantLeftAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken);

    /// <summary>
    /// The reconciliation found the node's listing without a person SQL seats in this room (a lost <c>participant_left</c>).
    /// A seat taken so recently that its client may still be connecting is left alone (<c>CallRules.SeatConnectGrace</c>).
    /// </summary>
    /// <param name="source">The room.</param>
    /// <param name="userId">The person.</param>
    /// <param name="expectedMediaSessionId">
    /// The seat's LiveKit session id in the SQL row the listing was compared with (<c>LiveSeat.MediaSessionId</c>; null when
    /// none was reported). Ignored when the seat's session id is another one now: a join reported after the listing, or a
    /// seat that moved, is not taken out by a stale listing.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<MediaEventOutcome> ParticipantAbsentAsync(MediaEventSource source, Guid userId, string? expectedMediaSessionId, CancellationToken cancellationToken);

    /// <summary>
    /// LiveKit says the room is gone (<c>room_finished</c>, or the room missing from a reachable node's listing). The caller
    /// passes no verdict: the outcome is decided from SQL (someone still seated, or the call still ringing: <c>failed</c>;
    /// otherwise <c>completed</c>).
    /// </summary>
    Task<MediaEventOutcome> RoomFinishedAsync(MediaEventSource source, CancellationToken cancellationToken);
}

/// <summary>Where a media event came from.</summary>
/// <param name="NodeName">The configured media node that sent it (the webhook's key identifies it).</param>
/// <param name="RoomId">LiveKit's room id in the event.</param>
/// <param name="CallId">The call, parsed from the room's name.</param>
public sealed record MediaEventSource(string NodeName, string RoomId, Guid CallId);

/// <summary>What the call code did with a media event.</summary>
public enum MediaEventOutcome
{
    /// <summary>The event changed the call (and hints went out).</summary>
    Applied = 0,

    /// <summary>Stale, repeated, or from another node or room than the call's placement: nothing changed.</summary>
    Ignored = 1,

    /// <summary>No call with that id (or the room's name is not a call id).</summary>
    UnknownCall = 2,
}
