using Yanki.Core.Domain;

namespace Yanki.Core.Calls;

/// <summary>
/// M5 (T1, T3): one call as the call code sees it: the <c>calls</c> row and every participant row, read in one
/// statement (<see cref="ICallStore.ReadAsync"/>) and handed to <see cref="CallStateMachine.Decide"/>. Immutable.
/// </summary>
/// <param name="CallId">The call (and the LiveKit room's name, <c>MediaNames.RoomName</c>).</param>
/// <param name="ConversationId">Null for a meeting opened by a link.</param>
/// <param name="Kind">Direct, group or meeting.</param>
/// <param name="State">Ringing, active or ended.</param>
/// <param name="Outcome"><see cref="CallOutcome.None"/> while the call lives.</param>
/// <param name="Version">Raised by every write; hints and reads carry it (T1).</param>
/// <param name="StartedBy">The caller, or the meeting's creator.</param>
/// <param name="StartedAt">When the call was created.</param>
/// <param name="AnsweredAt">When it first became active.</param>
/// <param name="EndedAt">When it ended.</param>
/// <param name="RingDeadline">
/// The instant the ring ends, kept exactly while a participant row rings (a ringing call, or an active group call whose
/// other members still ring); null once no row rings, and always for a meeting.
/// </param>
/// <param name="Webinar">A webinar (meetings only).</param>
/// <param name="Title">A meeting's optional title. User text: not logged.</param>
/// <param name="LinkSecret">A link meeting's secret; null otherwise. Never logged; given back only to people inside the meeting.</param>
/// <param name="MediaNode">The media node the room lives on; null until placed.</param>
/// <param name="MediaRoomId">LiveKit's room id; null until placed.</param>
/// <param name="CardMessageId">The call card's message id once written (T10).</param>
/// <param name="Participants">Every participant row, in no particular order.</param>
public sealed record CallSnapshot(
    Guid CallId,
    Guid? ConversationId,
    CallKind Kind,
    CallState State,
    CallOutcome Outcome,
    long Version,
    Guid StartedBy,
    DateTime StartedAt,
    DateTime? AnsweredAt,
    DateTime? EndedAt,
    DateTime? RingDeadline,
    bool Webinar,
    string? Title,
    byte[]? LinkSecret,
    string? MediaNode,
    string? MediaRoomId,
    Guid? CardMessageId,
    IReadOnlyList<CallSeat> Participants)
{
    /// <summary>The participant row of <paramref name="userId"/>, or null.</summary>
    public CallSeat? SeatOf(Guid userId)
    {
        foreach (CallSeat seat in Participants)
        {
            if (seat.UserId == userId)
            {
                return seat;
            }
        }

        return null;
    }

    /// <summary>The call lives (ringing or active).</summary>
    public bool IsLive => State != CallState.Ended;

    /// <summary>Ids, kind, state and version only: no title, no secret, no participant.</summary>
    public override string ToString() => $"CallSnapshot {{ CallId = {CallId}, Kind = {Kind}, State = {State}, Outcome = {Outcome}, Version = {Version} }}";
}

/// <summary>One participant row (T5: one seat per person per call).</summary>
/// <param name="UserId">The person.</param>
/// <param name="State">Ringing, joined, left, declined, missed or removed.</param>
/// <param name="Role">Participant, host, co-host or viewer.</param>
/// <param name="SeatRequestId">The accept or join request that holds the seat (while joined).</param>
/// <param name="SeatSessionId">The session that request came from (while joined; P1).</param>
/// <param name="MediaSessionId">LiveKit's session id of the connection holding the seat, once it reported.</param>
/// <param name="JoinedAt">The last time the person took the seat.</param>
/// <param name="RemovedBy">The host or co-host who removed the person (state removed; only a host's removal removes).</param>
/// <param name="MediaGoneAt">
/// P48: while joined, since when the seat has had no media session (the media server reported its session left, the
/// reconciliation found it absent, or the call's placement changed and everyone has to come to the new room); null while
/// its media is there. A new media session of the seat clears it; a seat still marked <see cref="CallRules.MediaGoneGrace"/>
/// after it is found left (<see cref="CallMediaGoneTimeoutEvent"/>).
/// </param>
public sealed record CallSeat(
    Guid UserId,
    CallParticipantState State,
    CallParticipantRole Role,
    Guid? SeatRequestId,
    Guid? SeatSessionId,
    string? MediaSessionId,
    DateTime? JoinedAt,
    Guid? RemovedBy,
    DateTime? MediaGoneAt = null);

/// <summary>The settings the state machine needs (from <c>Yanki:Media</c>).</summary>
/// <param name="ParticipantLimit">The most people joined at once (T9).</param>
/// <param name="SeatConnectGrace">
/// How long a freshly taken seat may stay without a media connection before the reconciliation counts it absent
/// (the client connects at once with a token meant to be used at once; this covers a slow start, not a stuck one).
/// </param>
public sealed record CallRules(int ParticipantLimit, TimeSpan SeatConnectGrace)
{
    /// <summary>The defaults: the vocabulary's participant limit and a 30-second grace.</summary>
    public static CallRules Default { get; } = new(CallContract.DefaultMaxParticipants, TimeSpan.FromSeconds(30));

    /// <summary>
    /// P48 (and P46, its special case): how long a seat whose media went stays joined, waiting for a new media session of
    /// the same seat, before it is found left. The media library's full reconnect, a reload and a call whose room was made
    /// again or moved all come back within it (P52 c: measured at most 27.9 s after the media server returned); a closed
    /// tab costs the person who stays this long. The one number of both rules.
    /// </summary>
    public static TimeSpan MediaGoneGrace { get; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Whether a seat marked "media gone since" <paramref name="goneAt"/> has waited the whole grace at
    /// <paramref name="now"/>. The mark is the writing api node's clock and <paramref name="now"/> the judging node's: a
    /// mark from a clock that runs ahead waits that much longer, and one a whole grace or more ahead of this clock (no clock
    /// within the cluster's skew writes it) is judged at once rather than kept for the whole skew.
    /// </summary>
    public static bool MediaGoneLongEnough(DateTime goneAt, DateTime now) =>
        now - goneAt >= MediaGoneGrace || goneAt - now >= MediaGoneGrace;
}

/// <summary>What happens to the call, base of every event the state machine takes.</summary>
public abstract record CallEvent;

/// <summary>
/// A rung person answers (a client request, idempotent by <paramref name="RequestId"/>). Takes a free seat; never takes a
/// held seat over (another request holding the person's seat: <see cref="CallAnswer.AnsweredElsewhere"/>). On a person
/// whose row does not ring (declined, missed, left, or no row) in a live call it is a join that takes no seat over.
/// </summary>
public sealed record CallAcceptEvent(Guid UserId, Guid RequestId, Guid SessionId) : CallEvent;

/// <summary>
/// A person takes a seat in a live call: joins a meeting, joins a live call through a start (T3), or moves the call to
/// this device (a different request id takes the seat over, T5). Idempotent by <paramref name="RequestId"/>. Whether the
/// person may join (membership, link secret) is the caller's check, made before.
/// </summary>
public sealed record CallJoinEvent(Guid UserId, Guid RequestId, Guid SessionId) : CallEvent;

/// <summary>A rung person declines (only a ringing row changes; in an active group call nothing else does).</summary>
public sealed record CallDeclineEvent(Guid UserId) : CallEvent;

/// <summary>The caller gives up while the call rings and nobody answered; once somebody answered it changes nothing.</summary>
public sealed record CallCancelEvent(Guid UserId) : CallEvent;

/// <summary>
/// A person leaves (hangs up). A seated row is left; a row that still rings is declined (hanging up on a ringing call
/// rejects it, docs/protocol.md "/leave" and the state table's decline row); any other row changes nothing.
/// </summary>
public sealed record CallLeaveEvent(Guid UserId) : CallEvent;

/// <summary>
/// End for everyone: the caller of a 1:1 call (cancelled while it rings, completed once active), a meeting's host or
/// co-host. Nobody in a group call (<see cref="CallAnswer.NotAllowed"/>): its caller cancels while it rings and nobody
/// answered, and leaves once it is active.
/// </summary>
public sealed record CallEndEvent(Guid UserId) : CallEvent;

/// <summary>The ring-deadline job (T4): the ring may have run out for the rows that still ring.</summary>
public sealed record CallRingTimeoutEvent : CallEvent;

/// <summary>
/// An event of the media side: it names the node and LiveKit's room id it came from. <see cref="CallStateMachine.Decide"/>
/// answers <see cref="CallAnswer.Ignored"/> when that is not the call's placement (T6: the call moved, or the same room
/// name on another node), so the check is made again on every snapshot a lost <see cref="ICallStore.ApplyAsync"/> returns.
/// </summary>
/// <param name="Source">The node and the room id of the event.</param>
public abstract record CallMediaEvent(CallPlacement Source) : CallEvent;

/// <summary>LiveKit: the participant connected with this LiveKit session id.</summary>
public sealed record CallMediaJoinedEvent(CallPlacement Source, Guid UserId, string MediaSessionId) : CallMediaEvent(Source)
{
    /// <summary>
    /// The person holds no seat and is no longer a member of the call's conversation (the reporter read it: one key seek,
    /// made only for a connection without a seat in a call bound to a conversation). Such a connection is dropped with the
    /// revocation each time it is reported, so a revocation lost when the membership ended is written again (P36, the
    /// lead's rule of m5-calls-shields); without it a connection that holds no seat is only disconnected (P30).
    /// </summary>
    public bool OutsideConversation { get; init; }
}

/// <summary>
/// LiveKit: the connection with this LiveKit session id ended. P48: not a leave; the seat is marked "media gone since"
/// (<see cref="CallSeat.MediaGoneAt"/>) and waits for a new media session of the same seat.
/// </summary>
public sealed record CallMediaLeftEvent(CallPlacement Source, Guid UserId, string MediaSessionId) : CallMediaEvent(Source);

/// <summary>
/// The reconciliation (T4): the node's listing does not have the person whom SQL seats.
/// <paramref name="ExpectedMediaSessionId"/> is the seat's LiveKit session id in the SQL row the listing was compared with
/// (<see cref="LiveSeat.MediaSessionId"/>, null when none was reported): when the seat's session id is another one now (a
/// join reported meanwhile, or the seat moved), the listing is stale for this seat and the event is ignored. P48: like a
/// left session, it marks the seat and ends nothing.
/// </summary>
public sealed record CallMediaAbsentEvent(CallPlacement Source, Guid UserId, string? ExpectedMediaSessionId) : CallMediaEvent(Source);

/// <summary>
/// P48 (the reconciliation): the seat of <paramref name="UserId"/> has been marked "media gone since"
/// <paramref name="GoneAt"/> for <see cref="CallRules.MediaGoneGrace"/> or longer and is found left, by the same
/// transition a leave makes. Ignored when the seat's mark is another one now (a new media session cleared it, or the
/// seat was taken again) or not that old yet. Not a media event: it is judged from SQL whatever the call's media node
/// is doing, so a seat cannot stay joined for ever behind a node that went away.
/// </summary>
public sealed record CallMediaGoneTimeoutEvent(Guid UserId, DateTime GoneAt) : CallEvent;

/// <summary>
/// LiveKit: the room is gone (<c>room_finished</c>, or missing from a reachable node's listing). The outcome is SQL's: the
/// call ends <c>failed</c> when someone is still seated (or it still rings), <c>completed</c> otherwise.
/// </summary>
public sealed record CallRoomFinishedEvent(CallPlacement Source) : CallMediaEvent(Source);

/// <summary>
/// No media node could take the call: at start (<paramref name="ExpectedNode"/> null: not placed yet), or at a move of T6
/// or in the reconciliation (the node the call was on). Ignored when the call's node is no longer
/// <paramref name="ExpectedNode"/> (another request placed or moved it meanwhile).
/// </summary>
public sealed record CallPlacementFailedEvent(string? ExpectedNode) : CallEvent;

/// <summary>A host or co-host removes a participant (T5: kept out).</summary>
public sealed record CallRemoveEvent(Guid ByUserId, Guid TargetUserId) : CallEvent;

/// <summary>The host makes (<paramref name="Cohost"/> true) or unmakes a co-host.</summary>
public sealed record CallSetCohostEvent(Guid ByUserId, Guid TargetUserId, bool Cohost) : CallEvent;

/// <summary>A host or co-host mutes a participant's microphone (no state of ours changes).</summary>
public sealed record CallMuteEvent(Guid ByUserId, Guid TargetUserId) : CallEvent;

/// <summary>A session ended (sign-out, revocation, expiry, account disabled; P1): whoever's seat it holds is taken out.</summary>
public sealed record CallSeatSessionEndedEvent(Guid UserId, Guid SessionId) : CallEvent;

/// <summary>
/// P19 (m5-meetings, corrected by the lead): the person stopped being a member of the call's conversation (removed, or
/// left). The server takes them out the way they would leave: a seated row is left (and dropped from the room with the
/// revocation; if that drop does not reach the media node, every later report of their connection, by the webhook or the
/// reconciliation, drops it with the revocation again: <see cref="CallMediaJoinedEvent.OutsideConversation"/>), a ringing
/// row ends the way a hang-up ends it (declined: no missed call for someone no longer in the conversation; a ringing call
/// left with nobody to ring ends as after the last decline). The row is not removed: nothing but the
/// membership keeps them out, so a person added back while the call lives may join it again. Any call bound to a
/// conversation; a link meeting has no conversation and ignores it. Raised by the membership step's queue (the fast
/// path) and by the call jobs' reconciliation (the backstop).
/// </summary>
public sealed record CallMembershipEndedEvent(Guid UserId) : CallEvent;

/// <summary>What the requester (or the event's source) is answered.</summary>
public enum CallAnswer
{
    /// <summary>Applied: the call changed as asked (for accept and join: the seat is the requester's).</summary>
    Ok = 0,

    /// <summary>The same request again: the same seat, nothing changed (accept and join hand out a fresh token for it).</summary>
    Repeat = 1,

    /// <summary>Nothing to do: the request is already true or no longer applies; the present state is the answer.</summary>
    Unchanged = 2,

    /// <summary>
    /// An accept found the person's seat held by another request (two devices accepted; the first won): the contract's
    /// <c>409 seat_moved</c>; the device stops ringing.
    /// </summary>
    AnsweredElsewhere = 3,

    /// <summary>
    /// The call has ended (also an accept or join of a call nobody answered that came after the ring's deadline): the
    /// contract's <c>409 call_ended</c> for accept and join.
    /// </summary>
    Ended = 4,

    /// <summary>
    /// The person has no row in this call and the request needs one. A decline or leave answers <c>200</c> with the present
    /// state (nothing to change); a host control's target answers <c>404</c>.
    /// </summary>
    NotInCall = 5,

    /// <summary>The person was removed from this call (T5): no seat, no token (<c>403 call_removed</c>).</summary>
    Removed = 6,

    /// <summary>
    /// The person may not do this (not the caller, not a host, not a meeting, the host as a target, a group call's end for
    /// everyone): <c>403 forbidden</c>.
    /// </summary>
    NotAllowed = 7,

    /// <summary>The participant limit is reached (<c>422 call_full</c>).</summary>
    Full = 8,

    /// <summary>A media event or job tick that is stale, repeated or not for this placement: nothing changed.</summary>
    Ignored = 9,
}

/// <summary>One participant row as the decision leaves it; the store writes exactly these values.</summary>
/// <param name="UserId">The person.</param>
/// <param name="From">The row's state before; null when the row is new.</param>
/// <param name="To">The row's state after.</param>
/// <param name="Role">The role after.</param>
/// <param name="SeatRequestId">The seat's request after (null when not joined).</param>
/// <param name="SeatSessionId">The seat's session after (null when not joined).</param>
/// <param name="MediaSessionId">LiveKit's session id after (null when not joined or not reported yet).</param>
/// <param name="SeatTaken">The person took the seat now (the store writes <c>joined_at</c>).</param>
/// <param name="RemovedBy">Set when <paramref name="To"/> is removed.</param>
/// <param name="MediaGoneAt">The seat's "media gone since" mark after (P48; null when not joined or its media is there).</param>
public sealed record CallSeatChange(
    Guid UserId,
    CallParticipantState? From,
    CallParticipantState To,
    CallParticipantRole Role,
    Guid? SeatRequestId,
    Guid? SeatSessionId,
    string? MediaSessionId,
    bool SeatTaken,
    Guid? RemovedBy,
    DateTime? MediaGoneAt = null);

/// <summary>What the caller does after the commit, outside any SQL transaction.</summary>
/// <remarks>
/// Every person dropped from the room is in exactly one of the two lists, and the list is the state machine's word on
/// why (P28, P30): the caller carries it out as it stands and never reads the cause from the row. With the revocation
/// (<paramref name="RemoveFromRoom"/>): a host's removal, a webinar demotion (the seat stays), the end of membership in the
/// call's conversation, a connection of a person whose row is removed or who is no longer a member of the call's
/// conversation. Without (<paramref name="DisconnectFromRoom"/>): a
/// seat whose session ended, a connection that holds no seat. A leave and a seat moved to another device drop nobody
/// (the client hangs up; LiveKit drops the older connection of the same identity).
/// </remarks>
/// <param name="RemoveFromRoom">
/// Drop these people from the room and write the revocation moment, so that no token issued before it opens the room
/// again (<c>IMediaRooms.RemoveParticipantAsync</c>).
/// </param>
/// <param name="DisconnectFromRoom">
/// Drop these people without a revocation: they may come back at once with a new token
/// (<c>IMediaRooms.DisconnectParticipantAsync</c>).
/// </param>
/// <param name="SetCanPublish">Change these people's publish permission (a webinar's role change).</param>
/// <param name="MuteMicrophone">Mute this person's microphone.</param>
/// <param name="DeleteRoom">Delete the room (the call ended and the room may still exist).</param>
/// <param name="WriteCard">Write the call card (the call ended and belongs to a conversation; T10).</param>
public sealed record CallEffects(
    IReadOnlyList<Guid> RemoveFromRoom,
    IReadOnlyList<Guid> DisconnectFromRoom,
    IReadOnlyList<KeyValuePair<Guid, bool>> SetCanPublish,
    Guid? MuteMicrophone,
    bool DeleteRoom,
    bool WriteCard)
{
    /// <summary>No effect.</summary>
    public static CallEffects None { get; } = new([], [], [], null, false, false);

    /// <summary>
    /// P50: tell these seated people's own media connection their new role (a co-host made or unmade in a meeting that is
    /// not a webinar: nothing about their media permissions changes, so nothing else would reach their page). The media
    /// side writes the role's name into the participant's metadata (<c>IMediaRooms.SetRoleSignalAsync</c>); the page reads
    /// the call once for it. A webinar's promotion is not here: its permission change already tells the person.
    /// </summary>
    public IReadOnlyList<KeyValuePair<Guid, CallParticipantRole>> SignalRole { get; init; } = [];

    /// <summary>Somebody is dropped from the room, with the revocation or without.</summary>
    public bool DropsAnyone => RemoveFromRoom.Count > 0 || DisconnectFromRoom.Count > 0;
}

/// <summary>The state machine's verdict on one event.</summary>
/// <param name="Answer">What the requester is answered.</param>
/// <param name="Write">The store must write (a guarded statement that raises the version); false: nothing to write.</param>
/// <param name="State">The call's state after.</param>
/// <param name="Outcome">The call's outcome after.</param>
/// <param name="RingDeadline">
/// The call's <c>ring_deadline</c> after: unchanged while a row still rings, null once none does (the store writes it; the
/// ringing index holds a call exactly while it is set).
/// </param>
/// <param name="Changes">The participant rows that change (new rows included).</param>
/// <param name="Effects">What to do after the commit.</param>
public sealed record CallDecision(
    CallAnswer Answer,
    bool Write,
    CallState State,
    CallOutcome Outcome,
    DateTime? RingDeadline,
    IReadOnlyList<CallSeatChange> Changes,
    CallEffects Effects);
