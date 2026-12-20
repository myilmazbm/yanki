using Yanki.Core.Domain;

namespace Yanki.Core.Calls;

/// <summary>
/// M5 (T3, the shared vocabulary): which event in which state gives which transition, outcome and effects, for the call
/// and for its participants. Pure: no SQL, no clock of its own, no network. The races of the plan's section 5 are decided
/// here once, and every caller (m5-calls' endpoints, m5-calls-jobs' jobs, the webhook through <c>IMediaEvents</c>,
/// m5-meetings' host controls) goes through <see cref="Decide"/>.
/// </summary>
/// <remarks>
/// <para><b>How it is used.</b> Read the call (<see cref="ICallStore.ReadAsync"/>), decide, and when
/// <see cref="CallDecision.Write"/> is true apply it with <see cref="ICallStore.ApplyAsync"/>, which writes only if the
/// call's version and placement are still the ones read. When another writer won (or the call moved, T6) meanwhile the
/// store returns the call as it found it; decide again on that (at most a few rounds: every round means another
/// transition or a move committed). A media event (<see cref="CallMediaEvent"/>) is checked against the placement of
/// every snapshot it is decided on, so an event of the old node never applies to a call that moved. After the commit:
/// publish the hint (<see cref="ICallHints"/>) and carry out <see cref="CallDecision.Effects"/>. So every race is two
/// decisions in a row on the same row, in the order the database committed them.</para>
/// <para><b>Ringing is each person's own</b> (docs/protocol.md "Durum makinesi ve yarışlar (T3)"). A rung person's row
/// rings until that person accepts, declines, or the ring deadline passes (then missed), or the call ends. In a group
/// the first accept makes the call active and the others keep ringing until the deadline; at the deadline their rows
/// become missed and the call goes on. A person whose row rings, was missed or declined may still come into the live call
/// (an accept or a join takes a free seat). The call keeps its <see cref="CallSnapshot.RingDeadline"/> exactly while a row
/// rings: <see cref="CallDecision.RingDeadline"/> is null after the write that leaves no row ringing, so the ring-deadline
/// job and the re-announce find an active call with ringing rows as cheaply as a ringing one (<c>IX_calls_ringing</c>).</para>
/// <para><b>The races, decided.</b>
/// Two devices of one person accept: the first commit takes the seat; the second finds the seat held by another request
/// and is answered <see cref="CallAnswer.AnsweredElsewhere"/> (the contract's <c>409 seat_moved</c>: it stops ringing).
/// Only a join takes a held seat over: that is "move the call to this device" (T5). "Where is my call" (locate) is not an
/// event here: it never takes a seat over, and a request id that does not hold the seat gets the same 409.
/// A removed person is told so before anything else, also once the call has ended: an accept or a join of a REMOVED row
/// is answered <see cref="CallAnswer.Removed"/> (403 call_removed), never <see cref="CallAnswer.Ended"/>; the locate
/// endpoint keeps the same order (REMOVED, then ended, then the seat).
/// Accept against cancel: whichever commits first; a cancel that finds the call active changes nothing
/// (<see cref="CallAnswer.Unchanged"/>, the caller is in an answered call and may leave); an accept that finds it ended
/// is answered <see cref="CallAnswer.Ended"/>.
/// Accept against the deadline: the server's clock decides. Any event that finds rows still ringing at or past the
/// deadline first rings them out (they become missed; a ringing call ends missed), so an accept after the deadline of a
/// call nobody answered ends the call and is answered <see cref="CallAnswer.Ended"/> even before the ring-deadline job
/// ran; in an active call the accept then takes a free seat like a join (the person may still come in).
/// Decline against the deadline: the same clock decides. A decline (or a leave on a ringing row) at or past the deadline
/// finds the row missed, either rung out by this event's pre-step or by the ring-deadline job before it, changes nothing
/// and answers the present state; a call nobody answered ends missed whatever arrives afterwards. Both orders give the
/// same row and the same outcome, so a person's missed call never depends on a job's timing. A client stops offering
/// decline at the deadline it was given; only a request already in flight arrives late.
/// A leave that empties the call ends it: a 1:1 call as soon as fewer than two people are seated; a group call or a
/// meeting when nobody is seated. A ringing call nobody is seated in any more (the caller left) ends cancelled.
/// The last decline: a 1:1 call ends declined at the callee's decline; a ringing group call ends declined when its last
/// rung member declines and nobody answered. A decline in an active group call changes only the decliner's row.
/// A leave on a row that still rings is that person's decline (hanging up on a ringing call rejects it).
/// Ending for everyone: the caller of a 1:1 call (cancelled while it rings, completed once active) and a meeting's host
/// or co-host; nobody in a group call (its caller cancels while it rings and nobody answered, and leaves once it is
/// active, like anyone else).</para>
/// <para><b>Removal.</b> Only a meeting's host or co-host removes (<see cref="CallRemoveEvent"/>); a removed row is kept
/// out for good. In any call of a conversation a person who stopped being a member leaves it
/// (<see cref="CallMembershipEndedEvent"/>, P19 as the lead corrected it): a seat is left, a ring is declined, and nothing
/// but the membership keeps them out. A webinar's demotion (a co-host made a viewer again) drops the person from the room
/// with the revocation and keeps the seat for the viewer's token (P28); a promotion is granted on the live connection.</para>
/// <para><b>Dropping from the room</b> (<see cref="CallEffects"/>): the decision says for each person whether the drop
/// writes the revocation (a host's removal, a demotion, the end of membership, the connection of a removed person or of
/// one no longer a member of the call's conversation) or not (a seat whose session ended, any other connection without a
/// seat), P28, P30 and P36; the caller obeys it.</para>
/// <para><b>A media departure is not a leave</b> (P48). A seat ends at once only by the person's leave, a removal, the end of
/// the membership or of the seat's session, another device taking the seat, and the call's end. When the media server
/// reports that the seat's session left, or the reconciliation finds the seat absent from the room, the seat stays joined
/// and is marked "media gone since" (<see cref="CallSeat.MediaGoneAt"/>); a new media session of the seat clears the mark
/// (the library's full reconnect, a reloaded page, the new room after a move). A seat still marked after
/// <see cref="CallRules.MediaGoneGrace"/> is found left (<see cref="CallMediaGoneTimeoutEvent"/>, the reconciliation's), by
/// the same transition a leave makes. A placement change marks every seat at once (the store's guarded placement: P46,
/// this rule's special case).</para>
/// <para><b>What ending does.</b> Every ringing row becomes missed and every seated row left (seat cleared); the room is
/// to be deleted (unless the media side already finished it) and the card written when the call has a conversation.</para>
/// </remarks>
public static class CallStateMachine
{
    /// <summary>Decides <paramref name="callEvent"/> on <paramref name="call"/> at <paramref name="now"/> (the node's clock, UTC).</summary>
    public static CallDecision Decide(CallSnapshot call, CallEvent callEvent, DateTime now, CallRules rules)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(callEvent);
        ArgumentNullException.ThrowIfNull(rules);

        if (call.State == CallState.Ended)
        {
            return Nothing(call, OnEnded(call, callEvent));
        }

        if (!IsForPlacement(call, callEvent))
        {
            // T6: an event of another node or another room than the call's placement (the call moved, or a late event of
            // the old node) changes nothing.
            return Nothing(call, CallAnswer.Ignored);
        }

        var draft = new Draft(call);
        if (call.RingDeadline is { } deadline && now >= deadline &&
            (call.State == CallState.Ringing || draft.CountIn(CallParticipantState.Ringing) > 0))
        {
            // The ring ran out for every row that still rings: whatever arrived, that comes first (an accept, a decline or
            // a leave against the deadline), exactly as if the ring-deadline job had run before it.
            bool wasRinging = draft.State == CallState.Ringing;
            draft.RingOut();
            if (callEvent is CallRingTimeoutEvent)
            {
                return draft.Finish(CallAnswer.Ok);
            }

            if (wasRinging)
            {
                // The call ended missed: the event gets what it would get from the ended call.
                return draft.Finish(OnEnded(draft.Call, callEvent));
            }

            // An active call goes on: the event is decided on the rows as the deadline left them (a late decline or leave
            // finds its row missed and changes nothing more).
        }

        return callEvent switch
        {
            CallAcceptEvent e => Accept(draft, e, rules),
            CallJoinEvent e => Join(draft, e, rules),
            CallDeclineEvent e => Decline(draft, e.UserId),
            CallCancelEvent e => Cancel(draft, e.UserId),
            CallLeaveEvent e => Leave(draft, e.UserId),
            CallEndEvent e => EndForEveryone(draft, e.UserId),
            CallRingTimeoutEvent => RingTimeout(draft),
            CallMediaJoinedEvent e => MediaJoined(draft, e),
            CallMediaLeftEvent e => MediaLeft(draft, e, now),
            CallMediaAbsentEvent e => MediaAbsent(draft, e, now, rules),
            CallMediaGoneTimeoutEvent e => MediaGoneTimeout(draft, e, now),
            CallRoomFinishedEvent => RoomFinished(draft),
            CallPlacementFailedEvent => PlacementFailed(draft),
            CallRemoveEvent e => Remove(draft, e),
            CallSetCohostEvent e => SetCohost(draft, e),
            CallMuteEvent e => Mute(draft, e),
            CallSeatSessionEndedEvent e => SeatSessionEnded(draft, e),
            CallMembershipEndedEvent e => MembershipEnded(draft, e),
            _ => throw new ArgumentException("Unknown call event.", nameof(callEvent)),
        };
    }

    /// <summary>The role a person gets on a new row: the meeting's creator is its host, a webinar's audience are viewers.</summary>
    public static CallParticipantRole DefaultRole(CallSnapshot call, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.Kind != CallKind.Meeting)
        {
            return CallParticipantRole.Participant;
        }

        if (userId == call.StartedBy)
        {
            return CallParticipantRole.Host;
        }

        return call.Webinar ? CallParticipantRole.Viewer : CallParticipantRole.Participant;
    }

    // What a request or event gets from an ended call: requests that need a live call are told it ended, except a removed
    // person's, who is told they were removed (the protocol lists REMOVED before "ended" for accept, join and locate);
    // requests that are already true (decline, cancel, leave, end, host controls) answer the present state; media events
    // and job ticks are stale.
    private static CallAnswer OnEnded(CallSnapshot call, CallEvent callEvent) => callEvent switch
    {
        CallAcceptEvent e when call.SeatOf(e.UserId)?.State == CallParticipantState.Removed => CallAnswer.Removed,
        CallJoinEvent e when call.SeatOf(e.UserId)?.State == CallParticipantState.Removed => CallAnswer.Removed,
        CallAcceptEvent or CallJoinEvent => CallAnswer.Ended,
        CallDeclineEvent or CallCancelEvent or CallLeaveEvent or CallEndEvent or CallRemoveEvent or CallSetCohostEvent or CallMuteEvent
            => CallAnswer.Unchanged,
        _ => CallAnswer.Ignored,
    };

    private static CallDecision Accept(Draft draft, CallAcceptEvent e, CallRules rules)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State == CallParticipantState.Removed)
        {
            return draft.Finish(CallAnswer.Removed);
        }

        if (seat?.State == CallParticipantState.Joined)
        {
            return draft.Finish(seat.SeatRequestId == e.RequestId ? CallAnswer.Repeat : CallAnswer.AnsweredElsewhere);
        }

        return TakeSeat(draft, e.UserId, e.RequestId, e.SessionId, rules);
    }

    private static CallDecision Join(Draft draft, CallJoinEvent e, CallRules rules)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State == CallParticipantState.Removed)
        {
            return draft.Finish(CallAnswer.Removed);
        }

        if (seat?.State == CallParticipantState.Joined)
        {
            if (seat.SeatRequestId == e.RequestId)
            {
                return draft.Finish(CallAnswer.Repeat);
            }

            // Another device of the same person takes the seat over (T5); LiveKit drops the earlier connection when the
            // new one arrives, and the earlier connection's leave no longer matches the seat's media session. A fresh seat:
            // no media yet, no mark (the connect grace covers its start).
            draft.Put(seat with { SeatRequestId = e.RequestId, SeatSessionId = e.SessionId, MediaSessionId = null, MediaGoneAt = null }, seatTaken: true);
            return draft.Finish(CallAnswer.Ok);
        }

        return TakeSeat(draft, e.UserId, e.RequestId, e.SessionId, rules);
    }

    private static CallDecision TakeSeat(Draft draft, Guid userId, Guid requestId, Guid sessionId, CallRules rules)
    {
        if (draft.JoinedCount(except: userId) >= rules.ParticipantLimit)
        {
            return draft.Finish(CallAnswer.Full);
        }

        CallSeat? seat = draft.Seat(userId);
        CallParticipantRole role = seat?.Role ?? DefaultRole(draft.Call, userId);
        draft.Put(
            new CallSeat(userId, CallParticipantState.Joined, role, requestId, sessionId, MediaSessionId: null, JoinedAt: null, RemovedBy: null),
            seatTaken: true);
        if (draft.State == CallState.Ringing)
        {
            draft.State = CallState.Active;
        }

        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision Decline(Draft draft, Guid userId)
    {
        CallSeat? seat = draft.Seat(userId);
        if (seat is null)
        {
            return draft.Finish(CallAnswer.NotInCall);
        }

        if (seat.State != CallParticipantState.Ringing)
        {
            return draft.Finish(CallAnswer.Unchanged);
        }

        // Only before the deadline: a late decline found its row rung out by the pre-step in Decide.
        draft.Put(seat with { State = CallParticipantState.Declined }, seatTaken: false);
        if (draft.State == CallState.Ringing &&
            (draft.Call.Kind == CallKind.Direct || draft.CountIn(CallParticipantState.Ringing) == 0))
        {
            draft.EndAll(CallOutcome.Declined);
        }

        // In an active call (a group answered by someone) only the decliner's row changes.
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision Cancel(Draft draft, Guid userId)
    {
        if (userId != draft.Call.StartedBy)
        {
            return draft.Finish(CallAnswer.NotAllowed);
        }

        if (draft.State != CallState.Ringing)
        {
            // Somebody answered (the accept committed first): the call is not cancelled any more; the caller may leave.
            return draft.Finish(CallAnswer.Unchanged);
        }

        draft.EndAll(CallOutcome.Cancelled);
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision Leave(Draft draft, Guid userId)
    {
        CallSeat? seat = draft.Seat(userId);
        if (seat is null)
        {
            return draft.Finish(CallAnswer.NotInCall);
        }

        if (seat.State == CallParticipantState.Ringing)
        {
            return Decline(draft, userId);
        }

        if (seat.State != CallParticipantState.Joined)
        {
            return draft.Finish(CallAnswer.Unchanged);
        }

        draft.Vacate(seat, CallParticipantState.Left);
        draft.EndIfEmpty();
        return draft.Finish(CallAnswer.Ok);
    }

    // Who may end for everyone: the caller of a 1:1 call, a meeting's host and co-hosts; nobody in a group call (its caller
    // cancels while it rings and nobody answered, and leaves once it is active).
    private static CallDecision EndForEveryone(Draft draft, Guid userId)
    {
        bool allowed = draft.Call.Kind switch
        {
            CallKind.Direct => userId == draft.Call.StartedBy,
            CallKind.Meeting => draft.Seat(userId) is { State: not CallParticipantState.Removed } seat && IsHost(seat.Role),
            _ => false,
        };
        if (!allowed)
        {
            return draft.Finish(CallAnswer.NotAllowed);
        }

        draft.EndAll(draft.State == CallState.Ringing ? CallOutcome.Cancelled : CallOutcome.Completed);
        return draft.Finish(CallAnswer.Ok);
    }

    // Rows ringing at or past the deadline were rung out before the switch; here the job ran early, or nothing rings any
    // more (the deadline was cleared with the last ring).
    private static CallDecision RingTimeout(Draft draft) => draft.Finish(CallAnswer.Unchanged);

    private static CallDecision MediaJoined(Draft draft, CallMediaJoinedEvent e)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State != CallParticipantState.Joined)
        {
            // Connected without a seat. A removed person (T5), and a person no longer a member of the call's conversation
            // (P36: the revocation at the end of membership may have been lost; it is written again each time), are dropped
            // with the revocation; anyone else (left the call, never answered, or not ours) is only disconnected and may
            // come back at once with a new token (P30).
            if (seat?.State == CallParticipantState.Removed || (e.OutsideConversation && draft.Call.ConversationId is not null))
            {
                draft.RemoveFromRoom(e.UserId);
            }
            else
            {
                draft.DisconnectFromRoom(e.UserId);
            }

            return draft.Finish(CallAnswer.Ok);
        }

        if (string.Equals(seat.MediaSessionId, e.MediaSessionId, StringComparison.Ordinal))
        {
            // The same session again; it clears a mark a stale listing left (P48), and is otherwise a repeat.
            if (seat.MediaGoneAt is null)
            {
                return draft.Finish(CallAnswer.Ignored);
            }

            draft.Put(seat with { MediaGoneAt = null }, seatTaken: false);
            return draft.Finish(CallAnswer.Ok);
        }

        // A new media session of the seat (the first one, the library's full reconnect, a reloaded page, the new room
        // after a move): its media is back (P48).
        draft.Put(seat with { MediaSessionId = e.MediaSessionId, MediaGoneAt = null }, seatTaken: false);
        return draft.Finish(CallAnswer.Ok);
    }

    // P48: a media departure is not a leave. The seat stays joined and is marked "media gone since" now; a new media session
    // of the seat clears the mark, and a seat still marked after CallRules.MediaGoneGrace is found left by the
    // reconciliation (MediaGoneTimeout). A mark already there keeps its moment.
    private static CallDecision MediaLeft(Draft draft, CallMediaLeftEvent e, DateTime now)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State != CallParticipantState.Joined ||
            !string.Equals(seat.MediaSessionId, e.MediaSessionId, StringComparison.Ordinal))
        {
            // An earlier connection's leave (the seat moved, a new session was reported, or the leave came late): it
            // marks nothing.
            return draft.Finish(CallAnswer.Ignored);
        }

        return MarkGone(draft, seat, now);
    }

    private static CallDecision MediaAbsent(Draft draft, CallMediaAbsentEvent e, DateTime now, CallRules rules)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State != CallParticipantState.Joined ||
            !string.Equals(seat.MediaSessionId, e.ExpectedMediaSessionId, StringComparison.Ordinal) ||
            (seat.MediaSessionId is null && seat.JoinedAt is { } joinedAt && now - joinedAt < rules.SeatConnectGrace))
        {
            // Not seated; or the seat is not the one the listing was compared with (a join was reported or the seat moved
            // since: the listing is stale for it); or seated so recently that the client may still be connecting.
            return draft.Finish(CallAnswer.Ignored);
        }

        // A seat that never reported a media session has had none since it was taken: its mark is that moment.
        return MarkGone(draft, seat, seat.MediaSessionId is null && seat.JoinedAt is { } taken && taken < now ? taken : now);
    }

    private static CallDecision MarkGone(Draft draft, CallSeat seat, DateTime since)
    {
        if (seat.MediaGoneAt is not null)
        {
            return draft.Finish(CallAnswer.Ignored);
        }

        draft.Put(seat with { MediaGoneAt = since }, seatTaken: false);
        return draft.Finish(CallAnswer.Ok);
    }

    // P48: the seat's media has been gone for the whole grace: it is found left, as a leave leaves it (a 1:1 call ends, a
    // group call or meeting when nobody is seated). Nobody is dropped from the room: the media is gone, and a connection
    // that comes after all is one without a seat (MediaJoined: dropped, may come back by joining, P30).
    private static CallDecision MediaGoneTimeout(Draft draft, CallMediaGoneTimeoutEvent e, DateTime now)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State != CallParticipantState.Joined || seat.MediaGoneAt != e.GoneAt || !CallRules.MediaGoneLongEnough(e.GoneAt, now))
        {
            return draft.Finish(CallAnswer.Ignored);
        }

        draft.Vacate(seat, CallParticipantState.Left);
        draft.EndIfEmpty();
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision RoomFinished(Draft draft)
    {
        // The protocol's rule, from SQL: people still seated with their media (or a call still ringing) means the media side
        // lost it. A seat whose media had gone (P48) was waited for, not lost: when nobody else is seated the call ended as an
        // ordinary call that everyone's media left.
        bool lost = draft.State == CallState.Ringing ||
            draft.Seats().Any(static s => s.State == CallParticipantState.Joined && s.MediaGoneAt is null);
        draft.EndAll(lost ? CallOutcome.Failed : CallOutcome.Completed, roomGone: true);
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision PlacementFailed(Draft draft)
    {
        draft.EndAll(CallOutcome.Failed, roomGone: true);
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision Remove(Draft draft, CallRemoveEvent e)
    {
        if (!MayControl(draft, e.ByUserId, out CallSeat? by) || e.TargetUserId == e.ByUserId)
        {
            return draft.Finish(CallAnswer.NotAllowed);
        }

        CallSeat? target = draft.Seat(e.TargetUserId);
        if (target is null)
        {
            return draft.Finish(CallAnswer.NotInCall);
        }

        if (target.State == CallParticipantState.Removed)
        {
            return draft.Finish(CallAnswer.Unchanged);
        }

        if (target.Role == CallParticipantRole.Host && by.Role != CallParticipantRole.Host)
        {
            return draft.Finish(CallAnswer.NotAllowed);
        }

        bool wasSeated = target.State == CallParticipantState.Joined;
        draft.Vacate(target, CallParticipantState.Removed, removedBy: e.ByUserId);
        draft.RemoveFromRoom(e.TargetUserId);
        if (wasSeated)
        {
            draft.EndIfEmpty();
        }

        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision SetCohost(Draft draft, CallSetCohostEvent e)
    {
        if (!MayControl(draft, e.ByUserId, out CallSeat? by) || by.Role != CallParticipantRole.Host)
        {
            return draft.Finish(CallAnswer.NotAllowed);
        }

        CallSeat? target = draft.Seat(e.TargetUserId);
        if (target is null)
        {
            return draft.Finish(CallAnswer.NotInCall);
        }

        if (target.State == CallParticipantState.Removed)
        {
            return draft.Finish(CallAnswer.Removed);
        }

        if (target.Role == CallParticipantRole.Host)
        {
            return draft.Finish(CallAnswer.NotAllowed);
        }

        CallParticipantRole role = e.Cohost
            ? CallParticipantRole.Cohost
            : draft.Call.Webinar ? CallParticipantRole.Viewer : CallParticipantRole.Participant;
        if (role == target.Role)
        {
            return draft.Finish(CallAnswer.Unchanged);
        }

        if (!draft.Call.Webinar)
        {
            // Everyone publishes outside a webinar: only the role (and the controls it gives) changes. P50: a seated person
            // learns it through their own media connection (no permission change would tell their page).
            draft.Put(target with { Role = role }, seatTaken: false);
            if (target.State == CallParticipantState.Joined)
            {
                draft.SignalRole(e.TargetUserId, role);
            }
        }
        else if (e.Cohost)
        {
            // A viewer may publish from now on: granted on the live connection (no rejoin); the next token says the same.
            draft.Put(target with { Role = role }, seatTaken: false);
            if (target.State == CallParticipantState.Joined)
            {
                draft.SetCanPublish(e.TargetUserId, canPublish: true);
            }
        }
        else
        {
            // P28: taking the right to publish back on the live connection would leave LiveKit's tokens of the last minute
            // valid (a reconnect would publish again). The person is dropped from the room with the revocation written and
            // keeps the seat: the seat forgets its LiveKit session, so the dropped connection's leave matches nothing, and
            // counts as taken now, so the reconciliation gives the client the connect grace to come back through "where is
            // my call" with a viewer's token. A demoted person who is not seated is dropped too: the revocation also voids
            // a co-host token they may still hold.
            draft.Put(
                target.State == CallParticipantState.Joined ? target with { Role = role, MediaSessionId = null, MediaGoneAt = null } : target with { Role = role },
                seatTaken: target.State == CallParticipantState.Joined);
            draft.RemoveFromRoom(e.TargetUserId);
        }

        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision Mute(Draft draft, CallMuteEvent e)
    {
        if (!MayControl(draft, e.ByUserId, out _))
        {
            return draft.Finish(CallAnswer.NotAllowed);
        }

        CallSeat? target = draft.Seat(e.TargetUserId);
        if (target is null)
        {
            return draft.Finish(CallAnswer.NotInCall);
        }

        if (target.State != CallParticipantState.Joined)
        {
            // A row that is not seated has no microphone to mute: nothing to do (the protocol's 200, not 404).
            return draft.Finish(CallAnswer.Unchanged);
        }

        draft.Mute(e.TargetUserId);
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision SeatSessionEnded(Draft draft, CallSeatSessionEndedEvent e)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State != CallParticipantState.Joined || seat.SeatSessionId != e.SessionId)
        {
            return draft.Finish(CallAnswer.Ignored);
        }

        draft.Vacate(seat, CallParticipantState.Left);

        // P30: the session ended, the person did not: they may come back at once from another session.
        draft.DisconnectFromRoom(e.UserId);
        draft.EndIfEmpty();
        return draft.Finish(CallAnswer.Ok);
    }

    // P19 (the lead's correction): whoever stops being a member of the call's conversation leaves its call. A seated row is
    // left and the person dropped from the room with the revocation (a token still held must not open it again; when this
    // drop does not reach the media node, every later report of the connection revokes again: MediaJoined with
    // OutsideConversation). A ringing row ends as a hang-up ends it, through Decline itself: declined (no missed call for
    // someone no longer in the conversation), and a ringing call with nobody left to ring ends as after the last decline
    // (declined; a 1:1 call at once). The row is not removed: only the membership keeps them out, so a person added back
    // while the call lives may join again. A row that is already out (left, declined, missed, removed) stays.
    private static CallDecision MembershipEnded(Draft draft, CallMembershipEndedEvent e)
    {
        if (draft.Call.ConversationId is null)
        {
            return draft.Finish(CallAnswer.Ignored);
        }

        CallSeat? seat = draft.Seat(e.UserId);
        if (seat is null)
        {
            return draft.Finish(CallAnswer.NotInCall);
        }

        if (seat.State is not (CallParticipantState.Ringing or CallParticipantState.Joined))
        {
            return draft.Finish(CallAnswer.Unchanged);
        }

        if (seat.State == CallParticipantState.Ringing)
        {
            return Decline(draft, e.UserId);
        }

        draft.Vacate(seat, CallParticipantState.Left);
        draft.RemoveFromRoom(e.UserId);
        draft.EndIfEmpty();
        return draft.Finish(CallAnswer.Ok);
    }

    // Host controls exist in meetings only (T5, T9), for a host or co-host who was not removed.
    private static bool MayControl(Draft draft, Guid userId, [NotNullWhen(true)] out CallSeat? seat)
    {
        seat = draft.Seat(userId);
        return draft.Call.Kind == CallKind.Meeting &&
            seat is not null &&
            seat.State != CallParticipantState.Removed &&
            IsHost(seat.Role);
    }

    private static bool IsHost(CallParticipantRole role) => role is CallParticipantRole.Host or CallParticipantRole.Cohost;

    private static bool IsForPlacement(CallSnapshot call, CallEvent callEvent) => callEvent switch
    {
        CallMediaEvent e => string.Equals(call.MediaNode, e.Source.NodeName, StringComparison.Ordinal) &&
            string.Equals(call.MediaRoomId, e.Source.RoomId, StringComparison.Ordinal),
        CallPlacementFailedEvent e => string.Equals(call.MediaNode, e.ExpectedNode, StringComparison.Ordinal),
        _ => true,
    };

    private static CallDecision Nothing(CallSnapshot call, CallAnswer answer) =>
        new(answer, Write: false, call.State, call.Outcome, call.RingDeadline, [], CallEffects.None);

    /// <summary>A working copy of the call: rows put here become the decision's changes.</summary>
    private sealed class Draft(CallSnapshot call)
    {
        private readonly Dictionary<Guid, CallSeat> _seats = call.Participants.ToDictionary(static p => p.UserId);
        private readonly Dictionary<Guid, bool> _taken = [];
        private readonly List<Guid> _removeFromRoom = [];
        private readonly List<Guid> _disconnectFromRoom = [];
        private readonly List<KeyValuePair<Guid, bool>> _setCanPublish = [];
        private readonly List<KeyValuePair<Guid, CallParticipantRole>> _signalRole = [];
        private Guid? _mute;
        private bool _deleteRoom;
        private bool _writeCard;

        public CallSnapshot Call { get; } = call;

        public CallState State { get; set; } = call.State;

        public CallOutcome Outcome { get; private set; } = call.Outcome;

        public CallSeat? Seat(Guid userId) => _seats.GetValueOrDefault(userId);

        public IEnumerable<CallSeat> Seats() => [.. _seats.Values];

        public int CountIn(CallParticipantState state) => _seats.Values.Count(seat => seat.State == state);

        public int JoinedCount(Guid except) =>
            _seats.Values.Count(seat => seat.State == CallParticipantState.Joined && seat.UserId != except);

        public void Put(CallSeat seat, bool seatTaken)
        {
            _seats[seat.UserId] = seat;
            _taken[seat.UserId] = seatTaken || _taken.GetValueOrDefault(seat.UserId);
        }

        public void Vacate(CallSeat seat, CallParticipantState to, Guid? removedBy = null) =>
            Put(seat with { State = to, SeatRequestId = null, SeatSessionId = null, MediaSessionId = null, RemovedBy = removedBy ?? seat.RemovedBy, MediaGoneAt = null }, seatTaken: false);

        /// <summary>Drops the person with the revocation written (also when a drop without it was asked before).</summary>
        public void RemoveFromRoom(Guid userId)
        {
            _disconnectFromRoom.Remove(userId);
            if (!_removeFromRoom.Contains(userId))
            {
                _removeFromRoom.Add(userId);
            }
        }

        /// <summary>Drops the person without a revocation, unless a drop with it is already asked.</summary>
        public void DisconnectFromRoom(Guid userId)
        {
            if (!_removeFromRoom.Contains(userId) && !_disconnectFromRoom.Contains(userId))
            {
                _disconnectFromRoom.Add(userId);
            }
        }

        public void SetCanPublish(Guid userId, bool canPublish) => _setCanPublish.Add(new(userId, canPublish));

        public void SignalRole(Guid userId, CallParticipantRole role) => _signalRole.Add(new(userId, role));

        public void Mute(Guid userId) => _mute = userId;

        /// <summary>
        /// The deadline passed: every row that still rings becomes missed, and a call nobody answered ends missed (a call
        /// ends declined only when its last ringing row was declined before the deadline).
        /// </summary>
        public void RingOut()
        {
            if (State == CallState.Ringing)
            {
                EndAll(CallOutcome.Missed);
                return;
            }

            foreach (CallSeat seat in Seats())
            {
                if (seat.State == CallParticipantState.Ringing)
                {
                    Put(seat with { State = CallParticipantState.Missed }, seatTaken: false);
                }
            }
        }

        /// <summary>After a seat was vacated: a 1:1 call needs two people, any other call one; a ringing call nobody is in is cancelled.</summary>
        public void EndIfEmpty()
        {
            int joined = CountIn(CallParticipantState.Joined);
            if (State == CallState.Ringing && joined == 0)
            {
                EndAll(CallOutcome.Cancelled);
            }
            else if (State == CallState.Active && (joined == 0 || (Call.Kind == CallKind.Direct && joined < 2)))
            {
                EndAll(CallOutcome.Completed);
            }
        }

        public void EndAll(CallOutcome outcome, bool roomGone = false)
        {
            State = CallState.Ended;
            Outcome = outcome;
            foreach (CallSeat seat in Seats())
            {
                if (seat.State == CallParticipantState.Ringing)
                {
                    Put(seat with { State = CallParticipantState.Missed }, seatTaken: false);
                }
                else if (seat.State == CallParticipantState.Joined)
                {
                    Vacate(seat, CallParticipantState.Left);
                }
            }

            _deleteRoom = !roomGone;
            _writeCard = Call.ConversationId is not null;
        }

        public CallDecision Finish(CallAnswer answer)
        {
            var changes = new List<CallSeatChange>();
            foreach ((Guid userId, bool seatTaken) in _taken)
            {
                CallSeat after = _seats[userId];
                CallSeat? before = Call.SeatOf(userId);
                if (before is not null && !seatTaken && before == after)
                {
                    continue;
                }

                changes.Add(new CallSeatChange(
                    userId,
                    before?.State,
                    after.State,
                    after.Role,
                    after.SeatRequestId,
                    after.SeatSessionId,
                    after.MediaSessionId,
                    seatTaken,
                    after.State == CallParticipantState.Removed ? after.RemovedBy : null,
                    after.State == CallParticipantState.Joined ? after.MediaGoneAt : null));
            }

            // The deadline is kept exactly while a row rings (D1): the write that leaves no row ringing clears it.
            DateTime? ringDeadline = State != CallState.Ended && CountIn(CallParticipantState.Ringing) > 0 ? Call.RingDeadline : null;
            bool write = changes.Count > 0 || State != Call.State || Outcome != Call.Outcome || ringDeadline != Call.RingDeadline;
            var effects = new CallEffects([.. _removeFromRoom], [.. _disconnectFromRoom], [.. _setCanPublish], _mute, _deleteRoom, _writeCard)
            {
                SignalRole = [.. _signalRole],
            };
            return new CallDecision(answer, write, State, Outcome, ringDeadline, changes, effects);
        }
    }
}
