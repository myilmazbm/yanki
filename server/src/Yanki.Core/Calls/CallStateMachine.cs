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
/// <para><b>The races, decided.</b>
/// Two devices of one person accept: the first commit takes the seat; the second finds the seat held by another request
/// and is answered <see cref="CallAnswer.AnsweredElsewhere"/> (it stops ringing). A join (unlike an accept) takes a held
/// seat over: that is "move the call to this device" (T5).
/// Accept against cancel: whichever commits first; a cancel that finds the call active changes nothing
/// (<see cref="CallAnswer.Unchanged"/>, the caller is in an answered call and may leave); an accept that finds it ended
/// is answered <see cref="CallAnswer.Ended"/>.
/// Accept against the deadline: the server's clock decides. Any event that finds a ringing call at or past its
/// deadline first applies the timeout (the call ends missed), so an accept after the deadline ends the call and is
/// answered <see cref="CallAnswer.Ended"/> even before the ring-deadline job ran.
/// A leave that empties the call ends it: a 1:1 call as soon as fewer than two people are seated; a group call or a
/// meeting when nobody is seated. A ringing call nobody is seated in any more (the caller left) ends cancelled.
/// The last decline: a 1:1 call ends declined at the callee's decline; a ringing group call ends declined when its last
/// rung member declines and nobody answered.</para>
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
            return Nothing(call, OnEnded(callEvent));
        }

        if (!IsForPlacement(call, callEvent))
        {
            // T6: an event of another node or another room than the call's placement (the call moved, or a late event of
            // the old node) changes nothing.
            return Nothing(call, CallAnswer.Ignored);
        }

        var draft = new Draft(call);
        if (call.State == CallState.Ringing && call.RingDeadline is { } deadline && now >= deadline)
        {
            // The ring ran out: whatever arrived, the timeout comes first (accept against the deadline).
            draft.EndAll(CallOutcome.Missed);
            return draft.Finish(callEvent is CallRingTimeoutEvent ? CallAnswer.Ok : OnEnded(callEvent));
        }

        return callEvent switch
        {
            CallAcceptEvent e => Accept(draft, e, rules),
            CallJoinEvent e => Join(draft, e, rules),
            CallDeclineEvent e => Decline(draft, e.UserId),
            CallCancelEvent e => Cancel(draft, e.UserId),
            CallLeaveEvent e => Leave(draft, e.UserId),
            CallEndEvent e => EndForEveryone(draft, e.UserId),
            CallRingTimeoutEvent => RingTimeout(draft, now),
            CallMediaJoinedEvent e => MediaJoined(draft, e),
            CallMediaLeftEvent e => MediaLeft(draft, e),
            CallMediaAbsentEvent e => MediaAbsent(draft, e, now, rules),
            CallRoomFinishedEvent => RoomFinished(draft),
            CallPlacementFailedEvent => PlacementFailed(draft),
            CallRemoveEvent e => Remove(draft, e),
            CallSetCohostEvent e => SetCohost(draft, e),
            CallMuteEvent e => Mute(draft, e),
            CallSeatSessionEndedEvent e => SeatSessionEnded(draft, e),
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

    // What a request or event gets from an ended call: requests that need a live call are told it ended; requests
    // that are already true (decline, cancel, leave, end, host controls) answer the present state; media events and
    // job ticks are stale.
    private static CallAnswer OnEnded(CallEvent callEvent) => callEvent switch
    {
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
            // new one arrives, and the earlier connection's leave no longer matches the seat's media session.
            draft.Put(seat with { SeatRequestId = e.RequestId, SeatSessionId = e.SessionId, MediaSessionId = null }, seatTaken: true);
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

        draft.Put(seat with { State = CallParticipantState.Declined }, seatTaken: false);
        if (draft.State == CallState.Ringing &&
            (draft.Call.Kind == CallKind.Direct || draft.CountIn(CallParticipantState.Ringing) == 0))
        {
            draft.EndAll(CallOutcome.Declined);
        }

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
            // The accept committed first: the call is answered; the caller may leave.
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

    // Who may end for everyone follows the shared vocabulary ("the caller of a 1:1 or a host"). The protocol draft of
    // m5-contracts also lets a group call's caller end it (cancelled while ringing, completed once active): which reading
    // stands is the lead's decision, open at the end of wave 0; a group call's caller is refused here until then.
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

    private static CallDecision RingTimeout(Draft draft, DateTime now)
    {
        // A ringing call past its deadline was handled before the switch; here the call is either ringing before its
        // deadline (a job that ran early: nothing to do) or active with rows still ringing (a group call answered by
        // someone: the rest stop ringing at the deadline).
        if (draft.State == CallState.Ringing || draft.Call.RingDeadline is not { } deadline || now < deadline)
        {
            return draft.Finish(CallAnswer.Unchanged);
        }

        foreach (CallSeat seat in draft.Seats())
        {
            if (seat.State == CallParticipantState.Ringing)
            {
                draft.Put(seat with { State = CallParticipantState.Missed }, seatTaken: false);
            }
        }

        return draft.Finish(draft.HasChanges ? CallAnswer.Ok : CallAnswer.Unchanged);
    }

    private static CallDecision MediaJoined(Draft draft, CallMediaJoinedEvent e)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State != CallParticipantState.Joined)
        {
            // Connected without a seat: removed (T5: removed again at once), left, never answered, or not ours.
            draft.RemoveFromRoom(e.UserId);
            return draft.Finish(CallAnswer.Ok);
        }

        if (string.Equals(seat.MediaSessionId, e.MediaSessionId, StringComparison.Ordinal))
        {
            return draft.Finish(CallAnswer.Ignored);
        }

        draft.Put(seat with { MediaSessionId = e.MediaSessionId }, seatTaken: false);
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision MediaLeft(Draft draft, CallMediaLeftEvent e)
    {
        CallSeat? seat = draft.Seat(e.UserId);
        if (seat?.State != CallParticipantState.Joined ||
            !string.Equals(seat.MediaSessionId, e.MediaSessionId, StringComparison.Ordinal))
        {
            // An earlier connection's leave (the seat moved, or the leave came late): it closes nothing.
            return draft.Finish(CallAnswer.Ignored);
        }

        draft.Vacate(seat, CallParticipantState.Left);
        draft.EndIfEmpty();
        return draft.Finish(CallAnswer.Ok);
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

        draft.Vacate(seat, CallParticipantState.Left);
        draft.EndIfEmpty();
        return draft.Finish(CallAnswer.Ok);
    }

    private static CallDecision RoomFinished(Draft draft)
    {
        // The protocol's rule, from SQL: people still seated (or a call still ringing) means the media side lost it.
        bool lost = draft.State == CallState.Ringing || draft.CountIn(CallParticipantState.Joined) > 0;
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

        draft.Put(target with { Role = role }, seatTaken: false);
        if (draft.Call.Webinar && target.State == CallParticipantState.Joined)
        {
            draft.SetCanPublish(e.TargetUserId, e.Cohost);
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
        new(answer, Write: false, call.State, call.Outcome, [], CallEffects.None);

    /// <summary>A working copy of the call: rows put here become the decision's changes.</summary>
    private sealed class Draft(CallSnapshot call)
    {
        private readonly Dictionary<Guid, CallSeat> _seats = call.Participants.ToDictionary(static p => p.UserId);
        private readonly Dictionary<Guid, bool> _taken = [];
        private readonly List<Guid> _removeFromRoom = [];
        private readonly List<KeyValuePair<Guid, bool>> _setCanPublish = [];
        private Guid? _mute;
        private bool _deleteRoom;
        private bool _writeCard;

        public CallSnapshot Call { get; } = call;

        public CallState State { get; set; } = call.State;

        public CallOutcome Outcome { get; private set; } = call.Outcome;

        public bool HasChanges => _taken.Count > 0;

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
            Put(seat with { State = to, SeatRequestId = null, SeatSessionId = null, MediaSessionId = null, RemovedBy = removedBy ?? seat.RemovedBy }, seatTaken: false);

        public void RemoveFromRoom(Guid userId)
        {
            if (!_removeFromRoom.Contains(userId))
            {
                _removeFromRoom.Add(userId);
            }
        }

        public void SetCanPublish(Guid userId, bool canPublish) => _setCanPublish.Add(new(userId, canPublish));

        public void Mute(Guid userId) => _mute = userId;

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
                    after.State == CallParticipantState.Removed ? after.RemovedBy : null));
            }

            bool write = changes.Count > 0 || State != Call.State || Outcome != Call.Outcome;
            var effects = new CallEffects([.. _removeFromRoom], [.. _setCanPublish], _mute, _deleteRoom, _writeCard);
            return new CallDecision(answer, write, State, Outcome, changes, effects);
        }
    }
}
