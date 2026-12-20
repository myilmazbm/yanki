using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;

namespace Yanki.UnitTests.Calls;

/// <summary>
/// M5 (m5-schema, m5-wave0-unify): the call state machine's table (T3; docs/protocol.md "Durum makinesi ve yarışlar (T3)")
/// and the races of the plan's section 5, decided once in <see cref="CallStateMachine"/>. A race is two decisions in the
/// order the database committed them. Ringing is each person's own; only a join takes a seat over; a group call has no
/// end for everyone.
/// </summary>
public sealed class CallStateMachineTests
{
    private static readonly DateTime Start = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Deadline = Start.AddSeconds(30);
    private static readonly DateTime During = Start.AddSeconds(5);
    private static readonly Guid Caller = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Callee = new("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid Third = new("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid Fourth = new("00000000-0000-0000-0000-00000000000d");
    private static readonly Guid RequestA = new("10000000-0000-0000-0000-000000000001");
    private static readonly Guid RequestB = new("10000000-0000-0000-0000-000000000002");
    private static readonly Guid SessionA = new("20000000-0000-0000-0000-000000000001");
    private static readonly Guid SessionB = new("20000000-0000-0000-0000-000000000002");
    private static readonly CallPlacement Here = new("media-01", "RM_test");

    [Fact]
    public void An_accept_answers_the_call_a_repeat_is_harmless_and_a_second_device_was_answered_elsewhere()
    {
        CallSnapshot ringing = DirectRinging();

        CallDecision accept = Decide(ringing, new CallAcceptEvent(Callee, RequestA, SessionA));
        Assert.Equal(CallAnswer.Ok, accept.Answer);
        Assert.True(accept.Write);
        Assert.Equal(CallState.Active, accept.State);
        CallSeatChange seat = Assert.Single(accept.Changes);
        Assert.Equal((Callee, CallParticipantState.Ringing, CallParticipantState.Joined), (seat.UserId, seat.From, seat.To));
        Assert.Equal((RequestA, SessionA, true), (seat.SeatRequestId, seat.SeatSessionId, seat.SeatTaken));

        CallSnapshot answered = Apply(ringing, accept);
        CallDecision repeat = Decide(answered, new CallAcceptEvent(Callee, RequestA, SessionA));
        Assert.Equal(CallAnswer.Repeat, repeat.Answer);
        Assert.False(repeat.Write);

        // Two devices accepted at once: the first commit holds the seat, the second stops ringing (409 seat_moved).
        CallDecision second = Decide(answered, new CallAcceptEvent(Callee, RequestB, SessionB));
        Assert.Equal(CallAnswer.AnsweredElsewhere, second.Answer);
        Assert.False(second.Write);

        // Only a join takes the seat over; the first device's accept, repeated after that, finds the seat taken.
        CallSnapshot moved = Apply(answered, Decide(answered, new CallJoinEvent(Callee, RequestB, SessionB)));
        Assert.Equal((RequestB, SessionB), (moved.SeatOf(Callee)!.SeatRequestId, moved.SeatOf(Callee)!.SeatSessionId));
        Assert.Equal(CallAnswer.AnsweredElsewhere, Decide(moved, new CallAcceptEvent(Callee, RequestA, SessionA)).Answer);
        Assert.Equal(CallAnswer.Repeat, Decide(moved, new CallJoinEvent(Callee, RequestB, SessionB)).Answer);
    }

    [Fact]
    public void A_join_from_another_device_takes_the_seat_over_and_the_old_connections_leave_closes_nothing()
    {
        CallSnapshot active = Apply(DirectRinging(), Decide(DirectRinging(), new CallAcceptEvent(Callee, RequestA, SessionA)));
        active = Apply(active, Decide(active, new CallMediaJoinedEvent(Here, Callee, "PA_old")));
        Assert.Equal("PA_old", active.SeatOf(Callee)!.MediaSessionId);

        CallDecision move = Decide(active, new CallJoinEvent(Callee, RequestB, SessionB));
        Assert.Equal(CallAnswer.Ok, move.Answer);
        CallSeatChange seat = Assert.Single(move.Changes);
        Assert.Equal((RequestB, SessionB, (string?)null), (seat.SeatRequestId, seat.SeatSessionId, seat.MediaSessionId));

        CallSnapshot moved = Apply(active, move);
        CallDecision oldLeave = Decide(moved, new CallMediaLeftEvent(Here, Callee, "PA_old"));
        Assert.Equal(CallAnswer.Ignored, oldLeave.Answer);
        Assert.False(oldLeave.Write);
    }

    [Fact]
    public void Accept_against_cancel_is_decided_by_the_first_commit()
    {
        // Cancel first: the accept finds the call ended.
        CallDecision cancel = Decide(DirectRinging(), new CallCancelEvent(Caller));
        Assert.Equal((CallState.Ended, CallOutcome.Cancelled), (cancel.State, cancel.Outcome));
        Assert.Contains(cancel.Changes, c => c.UserId == Callee && c.To == CallParticipantState.Missed);
        Assert.Contains(cancel.Changes, c => c.UserId == Caller && c.To == CallParticipantState.Left && c.SeatRequestId is null);
        Assert.True(cancel.Effects.DeleteRoom);
        Assert.True(cancel.Effects.WriteCard);
        Assert.Equal(CallAnswer.Ended, Decide(Apply(DirectRinging(), cancel), new CallAcceptEvent(Callee, RequestA, SessionA)).Answer);

        // Accept first: the cancel changes nothing and the caller is in an answered call.
        CallSnapshot answered = Apply(DirectRinging(), Decide(DirectRinging(), new CallAcceptEvent(Callee, RequestA, SessionA)));
        CallDecision late = Decide(answered, new CallCancelEvent(Caller));
        Assert.Equal(CallAnswer.Unchanged, late.Answer);
        Assert.False(late.Write);

        Assert.Equal(CallAnswer.NotAllowed, Decide(DirectRinging(), new CallCancelEvent(Callee)).Answer);
    }

    [Fact]
    public void Accept_against_the_deadline_the_deadline_wins_and_the_accept_ends_the_call_as_missed()
    {
        CallDecision late = CallStateMachine.Decide(DirectRinging(), new CallAcceptEvent(Callee, RequestA, SessionA), Deadline, CallRules.Default);
        Assert.Equal(CallAnswer.Ended, late.Answer);
        Assert.True(late.Write);
        Assert.Equal((CallState.Ended, CallOutcome.Missed), (late.State, late.Outcome));
        Assert.Contains(late.Changes, c => c.UserId == Callee && c.To == CallParticipantState.Missed);

        CallDecision early = CallStateMachine.Decide(DirectRinging(), new CallRingTimeoutEvent(), During, CallRules.Default);
        Assert.Equal(CallAnswer.Unchanged, early.Answer);
        Assert.False(early.Write);

        CallDecision due = CallStateMachine.Decide(DirectRinging(), new CallRingTimeoutEvent(), Deadline, CallRules.Default);
        Assert.Equal((CallAnswer.Ok, CallState.Ended, CallOutcome.Missed), (due.Answer, due.State, due.Outcome));
    }

    [Fact]
    public void In_a_group_call_ringing_is_each_persons_own_until_the_deadline()
    {
        // Four people: the first accept makes the call active and the others keep ringing.
        CallSnapshot group = GroupRinging(Callee, Third, Fourth);
        CallDecision accept = Decide(group, new CallAcceptEvent(Callee, RequestA, SessionA));
        Assert.Equal((CallState.Active, (DateTime?)Deadline), (accept.State, accept.RingDeadline));
        Assert.Equal(Callee, Assert.Single(accept.Changes).UserId);
        CallSnapshot call = Apply(group, accept);
        Assert.Equal(CallParticipantState.Ringing, call.SeatOf(Third)!.State);

        // One declines: only that row changes, the call goes on and the last one still rings.
        CallDecision decline = Decide(call, new CallDeclineEvent(Third));
        Assert.Equal((CallState.Active, CallParticipantState.Declined, (DateTime?)Deadline), (decline.State, Assert.Single(decline.Changes).To, decline.RingDeadline));
        call = Apply(call, decline);

        // The caller leaves first: the call goes on with the one who answered; the caller can no longer cancel it.
        Assert.Equal(CallAnswer.Unchanged, Decide(call, new CallCancelEvent(Caller)).Answer);
        call = Apply(call, Decide(call, new CallLeaveEvent(Caller)));
        Assert.Equal(CallState.Active, call.State);

        // A job that runs early changes nothing; at the deadline the last ringing row is missed, the call goes on and
        // leaves the ringing index (no row rings any more).
        Assert.False(Decide(call, new CallRingTimeoutEvent()).Write);
        CallDecision due = CallStateMachine.Decide(call, new CallRingTimeoutEvent(), Deadline, CallRules.Default);
        Assert.Equal((CallAnswer.Ok, CallState.Active, (DateTime?)null), (due.Answer, due.State, due.RingDeadline));
        CallSeatChange missed = Assert.Single(due.Changes);
        Assert.Equal((Fourth, CallParticipantState.Missed), (missed.UserId, missed.To));
        call = Apply(call, due);

        // The one who let it ring out joins later, and so may the one who declined.
        CallDecision late = CallStateMachine.Decide(call, new CallJoinEvent(Fourth, RequestB, SessionB), Deadline.AddMinutes(1), CallRules.Default);
        Assert.Equal((CallAnswer.Ok, CallParticipantState.Joined), (late.Answer, Assert.Single(late.Changes).To));
        Assert.Equal(CallAnswer.Ok, CallStateMachine.Decide(call, new CallAcceptEvent(Third, RequestB, SessionB), Deadline.AddMinutes(1), CallRules.Default).Answer);
    }

    [Fact]
    public void The_one_who_answered_leaves_while_others_still_ring()
    {
        CallSnapshot call = GroupRinging(Callee, Third);
        call = Apply(call, Decide(call, new CallAcceptEvent(Callee, RequestA, SessionA)));

        // The caller is still seated: the call goes on and the other member keeps ringing.
        CallDecision leave = Decide(call, new CallLeaveEvent(Callee));
        Assert.Equal((CallState.Active, (DateTime?)Deadline), (leave.State, leave.RingDeadline));
        call = Apply(call, leave);
        Assert.Equal(CallParticipantState.Ringing, call.SeatOf(Third)!.State);

        // The last seated person leaves: the call ends and the row still ringing is missed.
        CallDecision last = Decide(call, new CallLeaveEvent(Caller));
        Assert.Equal((CallState.Ended, CallOutcome.Completed, (DateTime?)null), (last.State, last.Outcome, last.RingDeadline));
        Assert.Contains(last.Changes, c => c.UserId == Third && c.To == CallParticipantState.Missed);
    }

    [Fact]
    public void An_accept_or_a_decline_in_flight_at_the_deadline()
    {
        // In an active group call an accept after the person's own deadline (the job has not run) still takes a free seat;
        // the rows still ringing are missed in the same write.
        CallSnapshot call = GroupRinging(Callee, Third, Fourth);
        call = Apply(call, Decide(call, new CallAcceptEvent(Callee, RequestA, SessionA)));
        CallDecision late = CallStateMachine.Decide(call, new CallAcceptEvent(Third, RequestB, SessionB), Deadline, CallRules.Default);
        Assert.Equal((CallAnswer.Ok, CallState.Active, (DateTime?)null), (late.Answer, late.State, late.RingDeadline));
        Assert.Contains(late.Changes, c => c.UserId == Third && c.To == CallParticipantState.Joined);
        Assert.Contains(late.Changes, c => c.UserId == Fourth && c.To == CallParticipantState.Missed);

        // The server's clock decides a decline too: at the deadline the row is missed and the decline changes nothing more;
        // a call nobody answered ends missed (one tick earlier the same decline ends it declined).
        CallDecision direct = CallStateMachine.Decide(DirectRinging(), new CallDeclineEvent(Callee), Deadline, CallRules.Default);
        Assert.Equal((CallAnswer.Unchanged, CallState.Ended, CallOutcome.Missed), (direct.Answer, direct.State, direct.Outcome));
        Assert.Contains(direct.Changes, c => c.UserId == Callee && c.To == CallParticipantState.Missed);
        CallDecision early = CallStateMachine.Decide(DirectRinging(), new CallDeclineEvent(Callee), Deadline.AddTicks(-1), CallRules.Default);
        Assert.Equal((CallAnswer.Ok, CallOutcome.Declined), (early.Answer, early.Outcome));
    }

    [Fact]
    public void A_late_decline_or_leave_gives_the_same_row_and_outcome_whether_or_not_the_deadline_step_ran()
    {
        CallSnapshot direct = DirectRinging();
        CallSnapshot group = GroupRinging(Callee, Third);
        CallSnapshot answered = Apply(group, Decide(group, new CallAcceptEvent(Third, RequestB, SessionB)));
        foreach (CallSnapshot call in new[] { direct, answered })
        {
            CallSnapshot stepRan = Apply(call, CallStateMachine.Decide(call, new CallRingTimeoutEvent(), Deadline, CallRules.Default));
            foreach (CallEvent late in new CallEvent[] { new CallDeclineEvent(Callee), new CallLeaveEvent(Callee) })
            {
                // One tick before the deadline the same event is the person's answer.
                CallSnapshot early = Apply(call, CallStateMachine.Decide(call, late, Deadline.AddTicks(-1), CallRules.Default));
                Assert.Equal(CallParticipantState.Declined, early.SeatOf(Callee)!.State);
                Assert.Equal(
                    ReferenceEquals(call, direct) ? (CallState.Ended, CallOutcome.Declined) : (CallState.Active, CallOutcome.None),
                    (early.State, early.Outcome));

                foreach (DateTime at in new[] { Deadline, Deadline.AddSeconds(1) })
                {
                    CallDecision first = CallStateMachine.Decide(call, late, at, CallRules.Default);
                    CallDecision second = CallStateMachine.Decide(stepRan, late, at, CallRules.Default);
                    Assert.Equal(CallAnswer.Unchanged, first.Answer);
                    Assert.Equal((CallAnswer.Unchanged, false), (second.Answer, second.Write));
                    CallSnapshot viaFirst = Apply(call, first);
                    CallSnapshot viaSecond = stepRan;
                    Assert.Equal(CallParticipantState.Missed, viaFirst.SeatOf(Callee)!.State);
                    Assert.Equal(
                        (viaSecond.SeatOf(Callee)!.State, viaSecond.State, viaSecond.Outcome),
                        (viaFirst.SeatOf(Callee)!.State, viaFirst.State, viaFirst.Outcome));
                }
            }
        }
    }

    [Fact]
    public void Ending_for_everyone_is_the_one_to_one_callers_and_the_meeting_hosts()
    {
        // A 1:1 call: its caller (cancelled while it rings, completed once active); not the callee.
        Assert.Equal((CallAnswer.Ok, CallOutcome.Cancelled), Pair(Decide(DirectRinging(), new CallEndEvent(Caller))));
        CallSnapshot direct = Apply(DirectRinging(), Decide(DirectRinging(), new CallAcceptEvent(Callee, RequestA, SessionA)));
        Assert.Equal((CallAnswer.Ok, CallOutcome.Completed), Pair(Decide(direct, new CallEndEvent(Caller))));
        Assert.Equal(CallAnswer.NotAllowed, Decide(direct, new CallEndEvent(Callee)).Answer);

        // A group call: nobody, its caller included, ringing or active.
        CallSnapshot group = GroupRinging(Callee, Third);
        Assert.Equal(CallAnswer.NotAllowed, Decide(group, new CallEndEvent(Caller)).Answer);
        CallSnapshot answered = Apply(group, Decide(group, new CallAcceptEvent(Callee, RequestA, SessionA)));
        Assert.Equal(CallAnswer.NotAllowed, Decide(answered, new CallEndEvent(Caller)).Answer);
        Assert.Equal(CallAnswer.NotAllowed, Decide(answered, new CallEndEvent(Callee)).Answer);

        // A meeting: the host and a co-host; not a participant.
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Cohost), (Third, CallParticipantRole.Participant));
        Assert.Equal(CallAnswer.NotAllowed, Decide(meeting, new CallEndEvent(Third)).Answer);
        Assert.Equal((CallAnswer.Ok, CallOutcome.Completed), Pair(Decide(meeting, new CallEndEvent(Callee))));
    }

    [Fact]
    public void The_last_decline_ends_a_ringing_call_as_declined()
    {
        CallDecision direct = Decide(DirectRinging(), new CallDeclineEvent(Callee));
        Assert.Equal((CallState.Ended, CallOutcome.Declined), (direct.State, direct.Outcome));

        CallSnapshot group = GroupRinging(Callee, Third);
        CallDecision first = Decide(group, new CallDeclineEvent(Callee));
        Assert.Equal(CallState.Ringing, first.State);
        Assert.Single(first.Changes);

        CallDecision last = Decide(Apply(group, first), new CallDeclineEvent(Third));
        Assert.Equal((CallState.Ended, CallOutcome.Declined), (last.State, last.Outcome));
        Assert.Contains(last.Changes, c => c.UserId == Caller && c.To == CallParticipantState.Left);

        Assert.Equal(CallAnswer.NotInCall, Decide(group, new CallDeclineEvent(Fourth)).Answer);
    }

    [Fact]
    public void A_leave_that_empties_the_call_ends_it()
    {
        // 1:1: fewer than two seated ends it.
        CallSnapshot direct = Apply(DirectRinging(), Decide(DirectRinging(), new CallAcceptEvent(Callee, RequestA, SessionA)));
        CallDecision hangUp = Decide(direct, new CallLeaveEvent(Callee));
        Assert.Equal((CallState.Ended, CallOutcome.Completed), (hangUp.State, hangUp.Outcome));
        Assert.True(hangUp.Effects.WriteCard);

        // Group: it goes on while someone is seated, and ends with the last.
        CallSnapshot group = GroupRinging(Callee, Third);
        group = Apply(group, Decide(group, new CallAcceptEvent(Callee, RequestA, SessionA)));
        group = Apply(group, Decide(group, new CallAcceptEvent(Third, RequestB, SessionB)));
        CallDecision one = Decide(group, new CallLeaveEvent(Caller));
        Assert.Equal(CallState.Active, one.State);
        group = Apply(group, one);
        group = Apply(group, Decide(group, new CallLeaveEvent(Callee)));
        CallDecision last = Decide(group, new CallLeaveEvent(Third));
        Assert.Equal((CallState.Ended, CallOutcome.Completed), (last.State, last.Outcome));

        // The caller leaving a ringing call cancels it; the callee leaving it declines.
        Assert.Equal(CallOutcome.Cancelled, Decide(DirectRinging(), new CallLeaveEvent(Caller)).Outcome);
        Assert.Equal(CallOutcome.Declined, Decide(DirectRinging(), new CallLeaveEvent(Callee)).Outcome);
    }

    [Fact]
    public void A_removed_person_is_kept_out_and_removed_again_when_media_sees_them()
    {
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant), (Third, CallParticipantRole.Participant));

        Assert.Equal(CallAnswer.NotAllowed, Decide(meeting, new CallRemoveEvent(Callee, Third)).Answer);

        CallDecision remove = Decide(meeting, new CallRemoveEvent(Caller, Third));
        Assert.Equal(CallAnswer.Ok, remove.Answer);
        CallSeatChange removed = Assert.Single(remove.Changes);
        Assert.Equal((CallParticipantState.Removed, (Guid?)Caller, (Guid?)null), (removed.To, removed.RemovedBy, removed.SeatRequestId));
        Assert.Equal([Third], remove.Effects.RemoveFromRoom);

        CallSnapshot after = Apply(meeting, remove);
        Assert.Equal(CallAnswer.Removed, Decide(after, new CallJoinEvent(Third, RequestB, SessionB)).Answer);
        Assert.Equal(CallAnswer.Removed, Decide(after, new CallAcceptEvent(Third, RequestB, SessionB)).Answer);
        CallDecision back = Decide(after, new CallMediaJoinedEvent(Here, Third, "PA_back"));
        Assert.False(back.Write);
        Assert.Equal([Third], back.Effects.RemoveFromRoom);

        // After the meeting ends the removed person is still told they were removed, not that it ended.
        CallSnapshot over = Apply(after, Decide(after, new CallEndEvent(Caller)));
        Assert.Equal(CallAnswer.Removed, Decide(over, new CallJoinEvent(Third, RequestB, SessionB)).Answer);
        Assert.Equal(CallAnswer.Removed, Decide(over, new CallAcceptEvent(Third, RequestB, SessionB)).Answer);
        Assert.Equal(CallAnswer.Ended, Decide(over, new CallJoinEvent(Callee, RequestB, SessionB)).Answer);

        // A co-host has the controls, except over the host. P50: the seated person is told through their own media
        // connection, made and unmade (their media permissions do not change, so nothing else would tell their page).
        CallDecision make = Decide(meeting, new CallSetCohostEvent(Caller, Callee, Cohost: true));
        Assert.Equal([new KeyValuePair<Guid, CallParticipantRole>(Callee, CallParticipantRole.Cohost)], make.Effects.SignalRole);
        Assert.Empty(make.Effects.SetCanPublish);
        CallSnapshot cohosted = Apply(meeting, make);
        Assert.Equal(
            [new KeyValuePair<Guid, CallParticipantRole>(Callee, CallParticipantRole.Participant)],
            Decide(cohosted, new CallSetCohostEvent(Caller, Callee, Cohost: false)).Effects.SignalRole);
        Assert.Empty(Decide(cohosted, new CallSetCohostEvent(Caller, Callee, Cohost: true)).Effects.SignalRole);
        Assert.Equal(CallAnswer.Ok, Decide(cohosted, new CallRemoveEvent(Callee, Third)).Answer);
        Assert.Equal(CallAnswer.NotAllowed, Decide(cohosted, new CallRemoveEvent(Callee, Caller)).Answer);
        Assert.Equal(CallAnswer.NotAllowed, Decide(cohosted, new CallSetCohostEvent(Callee, Third, Cohost: true)).Answer);
    }

    [Fact]
    public void A_webinar_seats_its_audience_as_viewers_and_a_role_change_changes_publishing()
    {
        CallSnapshot webinar = Meeting(webinar: true, (Caller, CallParticipantRole.Host));
        CallDecision join = Decide(webinar, new CallJoinEvent(Callee, RequestA, SessionA));
        Assert.Equal(CallParticipantRole.Viewer, Assert.Single(join.Changes).Role);
        Assert.False(MediaGrants.For(CallParticipantRole.Viewer).CanPublish);
        Assert.True(MediaGrants.For(CallParticipantRole.Cohost).CanPublish);

        CallSnapshot seated = Apply(webinar, join);
        CallDecision promote = Decide(seated, new CallSetCohostEvent(Caller, Callee, Cohost: true));
        Assert.Equal(CallParticipantRole.Cohost, Assert.Single(promote.Changes).Role);
        Assert.Equal([new KeyValuePair<Guid, bool>(Callee, true)], promote.Effects.SetCanPublish);
        Assert.Empty(promote.Effects.SignalRole); // the permission change already tells the person (P50)

        // P28: the demotion drops the person with the revocation and keeps the seat (same request, no LiveKit session,
        // taken now for the connect grace): the dropped connection's leave closes nothing, a fresh absence is left alone.
        CallSnapshot promoted = Apply(Apply(seated, promote), Decide(Apply(seated, promote), new CallMediaJoinedEvent(Here, Callee, "PA_cohost")));
        CallDecision demote = Decide(promoted, new CallSetCohostEvent(Caller, Callee, Cohost: false));
        CallSeatChange demoted = Assert.Single(demote.Changes);
        Assert.Equal(
            (CallParticipantRole.Viewer, CallParticipantState.Joined, promoted.SeatOf(Callee)!.SeatRequestId, (string?)null, true),
            (demoted.Role, demoted.To, demoted.SeatRequestId, demoted.MediaSessionId, demoted.SeatTaken));
        Assert.Equal([Callee], demote.Effects.RemoveFromRoom);
        Assert.Empty(demote.Effects.SetCanPublish);
        Assert.Empty(demote.Effects.SignalRole);
        CallSnapshot viewer = Apply(promoted, demote);
        Assert.Equal(CallAnswer.Ignored, Decide(viewer, new CallMediaLeftEvent(Here, Callee, "PA_cohost")).Answer);
        Assert.Equal(CallAnswer.Ignored, Decide(viewer, new CallMediaAbsentEvent(Here, Callee, null)).Answer);
        Assert.Equal(CallAnswer.Repeat, Decide(viewer, new CallJoinEvent(Callee, viewer.SeatOf(Callee)!.SeatRequestId!.Value, SessionA)).Answer);

        // Host controls do not exist in a ringing call.
        Assert.Equal(CallAnswer.NotAllowed, Decide(DirectRinging(), new CallMuteEvent(Caller, Callee)).Answer);
        Assert.Equal(Callee, Decide(seated, new CallMuteEvent(Caller, Callee)).Effects.MuteMicrophone);

        // Mute: no row is "not in the call" (404); a row that is not seated has nothing to mute (200, no change).
        Assert.Equal(CallAnswer.NotInCall, Decide(seated, new CallMuteEvent(Caller, Third)).Answer);
        CallSnapshot left = Apply(seated, Decide(seated, new CallLeaveEvent(Callee)));
        CallDecision muteLeft = Decide(left, new CallMuteEvent(Caller, Callee));
        Assert.Equal((CallAnswer.Unchanged, (Guid?)null), (muteLeft.Answer, muteLeft.Effects.MuteMicrophone));
    }

    [Fact]
    public void Whoever_leaves_the_conversation_leaves_its_call_and_may_come_back_as_a_member()
    {
        // P19 (the lead's correction): a ringing row ends as a hang-up ends it (declined: no missed call is raised for
        // someone who is no longer in the conversation); nobody is "removed".
        CallSnapshot ringing = GroupRinging(Callee, Third);
        CallDecision rungOut = Decide(ringing, new CallMembershipEndedEvent(Third));
        CallSeatChange gone = Assert.Single(rungOut.Changes);
        Assert.Equal((CallParticipantState.Declined, (Guid?)null), (gone.To, gone.RemovedBy));
        Assert.False(rungOut.Effects.DropsAnyone);
        Assert.Equal(CallState.Ringing, rungOut.State);

        // Nobody left to answer a call that still rings: it ends as after the last decline (declined, not missed: the ring's
        // time did not run out), and no row becomes missed.
        CallDecision last = Decide(Apply(ringing, rungOut), new CallMembershipEndedEvent(Callee));
        Assert.Equal((CallState.Ended, CallOutcome.Declined), (last.State, last.Outcome));
        Assert.DoesNotContain(last.Changes, c => c.To == CallParticipantState.Missed);

        // A seated row is left, and the person is dropped from the room with the revocation (a token still held must
        // not open it); the call ends when it empties.
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant));
        CallDecision seated = Decide(meeting, new CallMembershipEndedEvent(Callee));
        Assert.Equal((CallParticipantState.Left, (Guid?)null), (Assert.Single(seated.Changes).To, Assert.Single(seated.Changes).RemovedBy));
        Assert.Equal([Callee], seated.Effects.RemoveFromRoom);
        CallSnapshot after = Apply(meeting, seated);
        Assert.Equal(CallAnswer.Unchanged, Decide(after, new CallMembershipEndedEvent(Callee)).Answer);
        Assert.Equal(CallOutcome.Completed, Decide(after, new CallMembershipEndedEvent(Caller)).Outcome);

        // Nothing in the call keeps them out: added back to the conversation (the join's own check), they take a seat.
        Assert.Equal(CallAnswer.Ok, Decide(after, new CallJoinEvent(Callee, RequestB, SessionB)).Answer);

        // A link meeting has no conversation to leave.
        Assert.Equal(CallAnswer.Ignored, Decide(meeting with { ConversationId = null }, new CallMembershipEndedEvent(Callee)).Answer);
    }

    /// <summary>
    /// P28, P30: every way out of the room names its kind of drop, and the dispatch obeys it without reading the row. With
    /// the revocation: a host's removal, a webinar demotion, the end of membership, a removed person's connection, a former
    /// member's connection. Without: a seat whose session ended, any other connection that holds no seat. No drop at all: a leave, a seat moved to another device.
    /// </summary>
    [Fact]
    public void Each_way_out_of_the_room_is_a_drop_with_the_revocation_or_without_it()
    {
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant), (Third, CallParticipantRole.Participant));
        CallSnapshot webinar = Meeting(webinar: true, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Cohost));
        CallSnapshot removed = Apply(meeting, Decide(meeting, new CallRemoveEvent(Caller, Third)));
        CallSnapshot left = Apply(meeting, Decide(meeting, new CallLeaveEvent(Third)));
        var cases = new (string Cause, CallSnapshot Call, CallEvent Event, bool? Revoke)[]
        {
            ("host removes", meeting, new CallRemoveEvent(Caller, Third), true),
            ("webinar demotion", webinar, new CallSetCohostEvent(Caller, Callee, Cohost: false), true),
            ("membership ended", meeting, new CallMembershipEndedEvent(Third), true),
            ("removed person connects", removed, new CallMediaJoinedEvent(Here, Third, "PA_back"), true),
            ("session ended", meeting, new CallSeatSessionEndedEvent(Third, SessionB), false),
            ("former member connects", left, new CallMediaJoinedEvent(Here, Third, "PA_old") { OutsideConversation = true }, true),
            ("left person connects", left, new CallMediaJoinedEvent(Here, Third, "PA_old"), false),
            ("stranger connects", meeting, new CallMediaJoinedEvent(Here, Fourth, "PA_x"), false),
            ("leave", meeting, new CallLeaveEvent(Third), null),
            ("seat moves", meeting, new CallJoinEvent(Third, RequestB, SessionB), null),
        };

        foreach ((string cause, CallSnapshot call, CallEvent callEvent, bool? revoke) in cases)
        {
            CallEffects effects = Decide(call, callEvent).Effects;
            Guid who = callEvent switch
            {
                CallMediaJoinedEvent e => e.UserId,
                CallSetCohostEvent e => e.TargetUserId,
                CallRemoveEvent e => e.TargetUserId,
                _ => Third,
            };
            Guid[] withRevocation = revoke == true ? [who] : [];
            Guid[] without = revoke == false ? [who] : [];
            Assert.True(
                withRevocation.SequenceEqual(effects.RemoveFromRoom) && without.SequenceEqual(effects.DisconnectFromRoom),
                $"{cause}: remove [{string.Join(",", effects.RemoveFromRoom)}], disconnect [{string.Join(",", effects.DisconnectFromRoom)}]");
        }
    }

    [Fact]
    public void The_participant_limit_refuses_one_more_seat()
    {
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant));
        var rules = new CallRules(ParticipantLimit: 2, TimeSpan.FromSeconds(30));
        Assert.Equal(CallAnswer.Full, CallStateMachine.Decide(meeting, new CallJoinEvent(Third, RequestA, SessionA), During, rules).Answer);

        // A person already seated moves their own seat even when the call is full.
        Assert.Equal(CallAnswer.Ok, CallStateMachine.Decide(meeting, new CallJoinEvent(Callee, RequestA, SessionA), During, rules).Answer);
    }

    [Fact]
    public void The_session_behind_a_seat_ends_and_the_server_takes_the_person_out()
    {
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant));
        Assert.Equal(CallAnswer.Ignored, Decide(meeting, new CallSeatSessionEndedEvent(Callee, SessionB)).Answer);

        CallDecision ended = Decide(meeting, new CallSeatSessionEndedEvent(Callee, SessionA));
        Assert.Equal(CallParticipantState.Left, Assert.Single(ended.Changes).To);
        Assert.Equal([Callee], ended.Effects.DisconnectFromRoom);
        Assert.Empty(ended.Effects.RemoveFromRoom);
    }

    [Fact]
    public void The_reconciliation_leaves_a_fresh_seat_alone_and_marks_a_ghost_since_it_was_taken()
    {
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant));
        Assert.Equal(CallAnswer.Ignored, CallStateMachine.Decide(meeting, new CallMediaAbsentEvent(Here, Callee, null), Start.AddSeconds(10), CallRules.Default).Answer);

        // P48: a seat that never reported a media session is marked, not left, and its media has been gone since it was
        // taken (the grace runs from there, not from the pass that saw it).
        CallDecision ghost = CallStateMachine.Decide(meeting, new CallMediaAbsentEvent(Here, Callee, null), Start.AddMinutes(1), CallRules.Default);
        CallSeatChange marked = Assert.Single(ghost.Changes);
        Assert.Equal((CallParticipantState.Joined, (DateTime?)Start, CallState.Active), (marked.To, marked.MediaGoneAt, ghost.State));

        // The listing was compared with a row without a media session; a join reported since then wins the version, and
        // the absence decided again on the fresh row does not take the person who just connected out.
        CallSnapshot connected = Apply(meeting, Decide(meeting, new CallMediaJoinedEvent(Here, Callee, "PA_new")));
        CallDecision stale = CallStateMachine.Decide(connected, new CallMediaAbsentEvent(Here, Callee, null), Start.AddMinutes(1), CallRules.Default);
        Assert.Equal(CallAnswer.Ignored, stale.Answer);
        Assert.False(stale.Write);
        Assert.Equal(CallAnswer.Ok, CallStateMachine.Decide(connected, new CallMediaAbsentEvent(Here, Callee, "PA_new"), Start.AddMinutes(1), CallRules.Default).Answer);
    }

    /// <summary>
    /// P48: a media departure is not a leave. The seat stays joined and is marked "media gone since"; a new media session
    /// of the seat clears the mark; a seat still marked after the grace is found left by the same transition a leave makes;
    /// a leave on purpose ends the seat at once, marked or not.
    /// </summary>
    [Fact]
    public void A_seat_whose_media_left_waits_the_grace_and_is_found_left_only_after_it()
    {
        DateTime later = During.AddSeconds(5);
        CallSnapshot direct = Apply(DirectRinging(), Decide(DirectRinging(), new CallAcceptEvent(Callee, RequestA, SessionA)));
        direct = Apply(direct, Decide(direct, new CallMediaJoinedEvent(Here, Callee, "PA_one")));

        // The media server reports the session left (the library's full reconnect, a reload, a closed tab): marked, the
        // call goes on; a second report or an absence keeps the first moment.
        CallDecision left = Decide(direct, new CallMediaLeftEvent(Here, Callee, "PA_one"));
        Assert.Equal((CallAnswer.Ok, CallState.Active), (left.Answer, left.State));
        Assert.Equal((CallParticipantState.Joined, "PA_one", (DateTime?)During), (Assert.Single(left.Changes).To, Assert.Single(left.Changes).MediaSessionId, Assert.Single(left.Changes).MediaGoneAt));
        Assert.False(left.Effects.DropsAnyone);
        CallSnapshot gone = Apply(direct, left);
        Assert.False(CallStateMachine.Decide(gone, new CallMediaAbsentEvent(Here, Callee, "PA_one"), later, CallRules.Default).Write);

        // The same seat's new session (the reconnect, the reloaded page) clears the mark; the old session's late leave
        // marks nothing.
        CallSnapshot back = Apply(gone, Decide(gone, new CallMediaJoinedEvent(Here, Callee, "PA_two")));
        Assert.Equal(("PA_two", (DateTime?)null), (back.SeatOf(Callee)!.MediaSessionId, back.SeatOf(Callee)!.MediaGoneAt));
        Assert.Equal(CallAnswer.Ignored, Decide(back, new CallMediaLeftEvent(Here, Callee, "PA_one")).Answer);

        // Gone and never back: not before the grace, nor on another mark than the seat's; at the grace the seat is left and
        // the 1:1 call ends as an ordinary call, with nobody dropped.
        DateTime grace = During + CallRules.MediaGoneGrace;
        Assert.Equal(CallAnswer.Ignored, CallStateMachine.Decide(gone, new CallMediaGoneTimeoutEvent(Callee, During), grace.AddMilliseconds(-1), CallRules.Default).Answer);
        Assert.Equal(CallAnswer.Ignored, CallStateMachine.Decide(gone, new CallMediaGoneTimeoutEvent(Callee, later), grace.AddMinutes(1), CallRules.Default).Answer);
        Assert.Equal(CallAnswer.Ignored, CallStateMachine.Decide(back, new CallMediaGoneTimeoutEvent(Callee, During), grace, CallRules.Default).Answer);
        CallDecision timedOut = CallStateMachine.Decide(gone, new CallMediaGoneTimeoutEvent(Callee, During), grace, CallRules.Default);
        Assert.Equal((CallState.Ended, CallOutcome.Completed, true), (timedOut.State, timedOut.Outcome, timedOut.Effects.WriteCard));
        Assert.Equal(CallParticipantState.Left, timedOut.Changes.Single(c => c.UserId == Callee).To);
        Assert.False(timedOut.Effects.DropsAnyone);

        // A person who leaves on purpose is out at once, marked or not.
        Assert.Equal(CallState.Ended, Decide(gone, new CallLeaveEvent(Callee)).State);

        // A group call goes on without the person found left.
        CallSnapshot group = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant), (Third, CallParticipantRole.Participant));
        group = Apply(group, Decide(group, new CallMediaJoinedEvent(Here, Third, "PA_3")));
        group = Apply(group, Decide(group, new CallMediaLeftEvent(Here, Third, "PA_3")));
        CallDecision one = CallStateMachine.Decide(group, new CallMediaGoneTimeoutEvent(Third, During), grace, CallRules.Default);
        Assert.Equal((CallState.Active, CallParticipantState.Left), (one.State, Assert.Single(one.Changes).To));

        // Another device taking the seat starts a fresh seat without a mark.
        CallSnapshot moved = Apply(gone, Decide(gone, new CallJoinEvent(Callee, RequestB, SessionB)));
        Assert.Null(moved.SeatOf(Callee)!.MediaGoneAt);
    }

    /// <summary>
    /// P48 (and P46 before it): the grace is bounded on both sides, so a mark written by an api node whose clock runs ahead
    /// keeps a seat no longer than the grace allows (the window P46's own test pinned for a placement stamp).
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(-44, false)]
    [InlineData(-45, true)]
    [InlineData(-600, true)]
    [InlineData(44, false)]
    [InlineData(45, true)]
    [InlineData(600, true)]
    public void A_mark_has_waited_the_grace_only_once_it_is_the_grace_away_on_either_side(int markSecondsFromNow, bool longEnough) =>
        Assert.Equal(longEnough, CallRules.MediaGoneLongEnough(Start.AddSeconds(markSecondsFromNow), Start));

    /// <summary>
    /// P48 with P52 (c): the room the media server closes after everyone's media went, while the seats still wait, ends the
    /// call as completed (nobody was lost), and only a seat whose media is there makes it failed.
    /// </summary>
    [Fact]
    public void The_room_finished_while_every_seated_persons_media_is_gone_is_a_completed_call()
    {
        DateTime later = Start.AddMinutes(1);
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host), (Callee, CallParticipantRole.Participant));
        meeting = Apply(meeting, CallStateMachine.Decide(meeting, new CallMediaAbsentEvent(Here, Caller, null), later, CallRules.Default));
        Assert.Equal(CallOutcome.Failed, Decide(meeting, new CallRoomFinishedEvent(Here)).Outcome);
        meeting = Apply(meeting, CallStateMachine.Decide(meeting, new CallMediaAbsentEvent(Here, Callee, null), later, CallRules.Default));
        Assert.Equal(CallOutcome.Completed, Decide(meeting, new CallRoomFinishedEvent(Here)).Outcome);
    }

    [Fact]
    public void An_event_of_another_node_or_room_than_the_calls_placement_changes_nothing()
    {
        // T6: the call moved to media-02; the old node's late events and a decision taken on the old placement are ignored.
        CallSnapshot moved = Meeting(webinar: false, (Caller, CallParticipantRole.Host)) with { MediaNode = "media-02", MediaRoomId = "RM_new" };
        CallEvent[] stale =
        [
            new CallRoomFinishedEvent(Here),
            new CallMediaAbsentEvent(Here, Caller, null),
            new CallMediaLeftEvent(Here, Caller, "PA"),
            new CallMediaJoinedEvent(Here, Callee, "PA"),
            new CallRoomFinishedEvent(new CallPlacement("media-02", "RM_test")),
            new CallPlacementFailedEvent("media-01"),
        ];
        foreach (CallEvent callEvent in stale)
        {
            CallDecision decision = CallStateMachine.Decide(moved, callEvent, Start.AddMinutes(1), CallRules.Default);
            Assert.Equal(CallAnswer.Ignored, decision.Answer);
            Assert.False(decision.Write);
            Assert.False(decision.Effects.DropsAnyone);
        }

        Assert.Equal(CallOutcome.Failed, Decide(moved, new CallRoomFinishedEvent(new CallPlacement("media-02", "RM_new"))).Outcome);
    }

    [Fact]
    public void The_media_side_ends_a_call_and_a_link_meeting_leaves_no_card()
    {
        CallSnapshot meeting = Meeting(webinar: false, (Caller, CallParticipantRole.Host));
        CallDecision finished = Decide(meeting, new CallRoomFinishedEvent(Here));
        Assert.Equal((CallState.Ended, CallOutcome.Failed, false), (finished.State, finished.Outcome, finished.Effects.DeleteRoom));

        CallDecision failed = Decide(DirectRinging(), new CallPlacementFailedEvent("media-01"));
        Assert.Equal((CallOutcome.Failed, true), (failed.Outcome, failed.Effects.WriteCard));

        CallSnapshot link = meeting with { ConversationId = null };
        CallDecision end = Decide(link, new CallEndEvent(Caller));
        Assert.Equal((CallOutcome.Completed, false, true), (end.Outcome, end.Effects.WriteCard, end.Effects.DeleteRoom));
    }

    /// <summary>Every event on an ended call: requests that need a live call are told it ended, the rest change nothing.</summary>
    [Fact]
    public void An_ended_call_takes_every_event_without_a_write()
    {
        CallSnapshot ended = Apply(DirectRinging(), Decide(DirectRinging(), new CallCancelEvent(Caller)));
        var expected = new (CallEvent Event, CallAnswer Answer)[]
        {
            (new CallAcceptEvent(Callee, RequestA, SessionA), CallAnswer.Ended),
            (new CallJoinEvent(Callee, RequestA, SessionA), CallAnswer.Ended),
            (new CallDeclineEvent(Callee), CallAnswer.Unchanged),
            (new CallCancelEvent(Caller), CallAnswer.Unchanged),
            (new CallLeaveEvent(Caller), CallAnswer.Unchanged),
            (new CallEndEvent(Caller), CallAnswer.Unchanged),
            (new CallRemoveEvent(Caller, Callee), CallAnswer.Unchanged),
            (new CallSetCohostEvent(Caller, Callee, true), CallAnswer.Unchanged),
            (new CallMuteEvent(Caller, Callee), CallAnswer.Unchanged),
            (new CallRingTimeoutEvent(), CallAnswer.Ignored),
            (new CallMediaJoinedEvent(Here, Callee, "PA"), CallAnswer.Ignored),
            (new CallMediaLeftEvent(Here, Callee, "PA"), CallAnswer.Ignored),
            (new CallMediaAbsentEvent(Here, Callee, null), CallAnswer.Ignored),
            (new CallRoomFinishedEvent(Here), CallAnswer.Ignored),
            (new CallPlacementFailedEvent("media-01"), CallAnswer.Ignored),
            (new CallSeatSessionEndedEvent(Caller, SessionA), CallAnswer.Ignored),
            (new CallMediaGoneTimeoutEvent(Callee, Start), CallAnswer.Ignored),
        };

        foreach ((CallEvent callEvent, CallAnswer answer) in expected)
        {
            CallDecision decision = Decide(ended, callEvent);
            Assert.Equal(answer, decision.Answer);
            Assert.False(decision.Write);
            Assert.False(decision.Effects.DropsAnyone);
        }
    }

    private static (CallAnswer Answer, CallOutcome Outcome) Pair(CallDecision decision) => (decision.Answer, decision.Outcome);

    private static CallDecision Decide(CallSnapshot call, CallEvent callEvent) =>
        CallStateMachine.Decide(call, callEvent, During, CallRules.Default);

    /// <summary>What the store writes: the decision's state and rows, the version raised.</summary>
    private static CallSnapshot Apply(CallSnapshot call, CallDecision decision)
    {
        Assert.True(decision.Write);
        var seats = call.Participants.ToDictionary(static p => p.UserId);
        foreach (CallSeatChange change in decision.Changes)
        {
            seats[change.UserId] = new CallSeat(
                change.UserId,
                change.To,
                change.Role,
                change.SeatRequestId,
                change.SeatSessionId,
                change.MediaSessionId,
                change.SeatTaken ? During : seats.GetValueOrDefault(change.UserId)?.JoinedAt,
                change.RemovedBy ?? seats.GetValueOrDefault(change.UserId)?.RemovedBy,
                change.MediaGoneAt);
        }

        return call with
        {
            State = decision.State,
            Outcome = decision.Outcome,
            RingDeadline = decision.RingDeadline,
            Version = call.Version + 1,
            Participants = [.. seats.Values],
        };
    }

    private static CallSnapshot DirectRinging() => Ringing(CallKind.Direct, Callee);

    private static CallSnapshot GroupRinging(params Guid[] rung) => Ringing(CallKind.Group, rung);

    private static CallSnapshot Ringing(CallKind kind, params Guid[] rung)
    {
        var seats = new List<CallSeat> { new(Caller, CallParticipantState.Joined, CallParticipantRole.Participant, RequestA, SessionA, null, Start, null) };
        seats.AddRange(rung.Select(user => new CallSeat(user, CallParticipantState.Ringing, CallParticipantRole.Participant, null, null, null, null, null)));
        return Snapshot(kind, CallState.Ringing, Deadline, webinar: false, seats);
    }

    private static CallSnapshot Meeting(bool webinar, params (Guid User, CallParticipantRole Role)[] seated) =>
        Snapshot(
            CallKind.Meeting,
            CallState.Active,
            ringDeadline: null,
            webinar,
            [.. seated.Select(s => new CallSeat(s.User, CallParticipantState.Joined, s.Role, Guid.NewGuid(), s.User == Callee ? SessionA : SessionB, null, Start, null))]);

    private static CallSnapshot Snapshot(CallKind kind, CallState state, DateTime? ringDeadline, bool webinar, IReadOnlyList<CallSeat> seats) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            kind,
            state,
            CallOutcome.None,
            1,
            Caller,
            Start,
            state == CallState.Active ? Start : null,
            null,
            ringDeadline,
            webinar,
            null,
            null,
            "media-01",
            "RM_test",
            null,
            seats);
}
