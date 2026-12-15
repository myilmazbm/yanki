using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Data.Calls;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls; docs/protocol.md "Durum makinesi ve yarışlar (T3)"): every race of the protocol against real SQL. A race
/// is two requests decided on the same snapshot: the first write wins, the second loses on the call's version and is
/// decided again on what it found. Both orders of each pair are run, and once both at the same moment.
/// </summary>
public sealed class CallRaceTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_devices_accept_the_first_commit_takes_the_seat_the_other_is_told_answered_elsewhere(bool secondFirst)
    {
        var kit = new CallTestKit(fixture);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people[0], [people[1]], Ct);
        (Guid laptop, Guid phone) = (Guid.NewGuid(), Guid.NewGuid());
        (Guid first, Guid second) = secondFirst ? (phone, laptop) : (laptop, phone);

        // Both decided on the same snapshot; the second's write finds another version and is decided again.
        CallTransitionResult won = await AcceptAsync(kit, call, people[1], first);
        CallTransitionResult lost = await AcceptAsync(kit, call, people[1], second);

        Assert.Equal((CallAnswer.Ok, true), (won.Answer, won.Applied));
        Assert.Equal((CallAnswer.AnsweredElsewhere, false), (lost.Answer, lost.Applied));
        CallSnapshot stored = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal(CallState.Active, stored.State);
        Assert.Equal(first, stored.SeatOf(people[1])!.SeatRequestId);

        // The same request again is a repeat of the same seat; at the same moment, one wins.
        Assert.Equal(CallAnswer.Repeat, (await AcceptAsync(kit, stored, people[1], first)).Answer);
        CallSnapshot again = await EndAndRingAsync(kit, conversation, stored, people);
        CallTransitionResult[] both = await Task.WhenAll(AcceptAsync(kit, again, people[1], Guid.NewGuid()), AcceptAsync(kit, again, people[1], Guid.NewGuid()));
        Assert.Equal([CallAnswer.Ok, CallAnswer.AnsweredElsewhere], both.Select(static r => r.Answer).Order());
    }

    [RequiresSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accept_against_cancel_whichever_commits_first_decides(bool cancelFirst)
    {
        var kit = new CallTestKit(fixture);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people[0], [people[1]], Ct);

        if (cancelFirst)
        {
            CallTransitionResult cancelled = await kit.Transitions.RunAsync(call, _ => new CallCancelEvent(people[0]), people[0], null, Ct);
            CallTransitionResult accepted = await AcceptAsync(kit, call, people[1], Guid.NewGuid());
            Assert.Equal(CallAnswer.Ok, cancelled.Answer);
            Assert.Equal(CallAnswer.Ended, accepted.Answer);
            CallSnapshot stored = (await kit.Store.ReadAsync(call.CallId, Ct))!;
            Assert.Equal((CallState.Ended, CallOutcome.Cancelled), (stored.State, stored.Outcome));
            Assert.Equal(CallParticipantState.Missed, stored.SeatOf(people[1])!.State);
            Assert.Null(stored.RingDeadline);
        }
        else
        {
            CallTransitionResult accepted = await AcceptAsync(kit, call, people[1], Guid.NewGuid());
            CallTransitionResult cancelled = await kit.Transitions.RunAsync(call, _ => new CallCancelEvent(people[0]), people[0], null, Ct);
            Assert.Equal(CallAnswer.Ok, accepted.Answer);
            Assert.Equal((CallAnswer.Unchanged, false), (cancelled.Answer, cancelled.Applied));
            CallSnapshot stored = (await kit.Store.ReadAsync(call.CallId, Ct))!;
            Assert.Equal((CallState.Active, CallOutcome.None), (stored.State, stored.Outcome));
            Assert.NotNull(stored.AnsweredAt);
        }
    }

    [RequiresSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accept_against_the_deadline_the_servers_clock_decides(bool deadlineFirst)
    {
        var kit = new CallTestKit(fixture);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people[0], [people[1]], Ct);
        DateTime deadline = call.RingDeadline!.Value;

        if (deadlineFirst)
        {
            // The deadline passed before the accept arrived: whether or not the ring-deadline job ran, the call is missed.
            fixture.Clock.Advance(deadline - kit.Transitions.Now() + TimeSpan.FromMilliseconds(1));
            CallTransitionResult accepted = await AcceptAsync(kit, call, people[1], Guid.NewGuid());
            CallTransitionResult timeout = await kit.Transitions.RunAsync(call.CallId, static _ => new CallRingTimeoutEvent(), Ct);
            Assert.Equal(CallAnswer.Ended, accepted.Answer);
            Assert.False(timeout.Applied);
            CallSnapshot stored = (await kit.Store.ReadAsync(call.CallId, Ct))!;
            Assert.Equal((CallState.Ended, CallOutcome.Missed), (stored.State, stored.Outcome));
            Assert.Equal(CallParticipantState.Missed, stored.SeatOf(people[1])!.State);
        }
        else
        {
            CallTransitionResult accepted = await AcceptAsync(kit, call, people[1], Guid.NewGuid());
            fixture.Clock.Advance(deadline - kit.Transitions.Now() + TimeSpan.FromSeconds(1));
            CallTransitionResult timeout = await kit.Transitions.RunAsync(call.CallId, static _ => new CallRingTimeoutEvent(), Ct);
            Assert.Equal(CallAnswer.Ok, accepted.Answer);
            Assert.Equal(CallAnswer.Unchanged, timeout.Answer);
            CallSnapshot stored = (await kit.Store.ReadAsync(call.CallId, Ct))!;
            Assert.Equal((CallState.Active, CallParticipantState.Joined), (stored.State, stored.SeatOf(people[1])!.State));
            Assert.Null(stored.RingDeadline);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_second_start_in_the_conversation_loses_on_the_unique_index_and_answers_with_the_live_call()
    {
        var kit = new CallTestKit(fixture);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        DateTime now = kit.Transitions.Now();
        NewCall Start(Guid who, Guid other) => new(CallKind.Direct, conversation, who, Guid.NewGuid(), Guid.NewGuid(), now.AddSeconds(30), false, null, null, [other], now);

        // Both call each other at the same moment: one call, the other start is told it exists.
        CallCreateResult[] both = await Task.WhenAll(kit.Store.CreateAsync(Start(people[0], people[1]), Ct), kit.Store.CreateAsync(Start(people[1], people[0]), Ct));
        CallCreateResult created = Assert.Single(both, static r => r.Kind == CallCreateKind.Created);
        CallCreateResult lost = Assert.Single(both, static r => r.Kind == CallCreateKind.LiveCallExists);
        Assert.Equal(created.Call.CallId, lost.Call.CallId);

        // The same start request again names the same call; a later start once it ended makes a new one.
        NewCall repeated = Start(people[0], people[1]) with { StartRequestId = Guid.NewGuid() };
        await kit.Transitions.RunAsync(created.Call, _ => new CallCancelEvent(created.Call.StartedBy), null, null, Ct);
        CallCreateResult fresh = await kit.Store.CreateAsync(repeated, Ct);
        Assert.Equal(CallCreateKind.Created, fresh.Kind);
        Assert.Equal((CallCreateKind.Repeated, fresh.Call.CallId), ((await kit.Store.CreateAsync(repeated, Ct)).Kind, fresh.Call.CallId));
    }

    [RequiresSqlServerFact]
    public async Task A_person_who_is_not_a_member_can_neither_start_read_nor_act_and_a_removal_between_read_and_write_holds()
    {
        var kit = new CallTestKit(fixture);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(3, Ct);
        Guid outsider = (await fixture.CreateUsersAsync(1, "outsider-" + Guid.NewGuid().ToString("N")[..6], Ct))[0];
        DateTime now = kit.Transitions.Now();

        Assert.Null(await kit.Store.CreateAsMemberAsync(
            new NewCall(CallKind.Group, conversation, outsider, Guid.NewGuid(), Guid.NewGuid(), now.AddSeconds(30), false, null, null, people, now), Ct));
        Assert.Null(await kit.Store.ReadStartContextAsync(conversation, outsider, Guid.NewGuid(), 8, Ct));

        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Group, people[0], [people[1], people[2]], Ct);
        Assert.Null(await kit.Store.ReadVisibleAsync(call.CallId, outsider, Ct));
        Assert.True((await kit.Transitions.RunAsync(call, _ => new CallJoinEvent(outsider, Guid.NewGuid(), Guid.NewGuid()), outsider, null, Ct)).IsNotVisible);

        // Read as a member, removed from the conversation, then the write: the write itself refuses.
        CallSnapshot seen = (await kit.Store.ReadVisibleAsync(call.CallId, people[2], Ct))!;
        await kit.RemoveMemberAsync(conversation, people[2], Ct);
        CallTransitionResult late = await kit.Transitions.RunAsync(seen, _ => new CallAcceptEvent(people[2], Guid.NewGuid(), Guid.NewGuid()), people[2], null, Ct);
        Assert.True(late.IsNotVisible);
        Assert.Equal(CallParticipantState.Ringing, (await kit.Store.ReadAsync(call.CallId, Ct))!.SeatOf(people[2])!.State);
    }

    [RequiresSqlServerFact]
    public async Task A_media_event_of_another_room_or_an_old_session_changes_nothing()
    {
        var kit = new CallTestKit(fixture);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people[0], [people[1]], Ct);
        CallPlacement placed = (await kit.Store.SetPlacementAsync(call.CallId, null, new CallPlacement("media-1", "RM_current"), Ct))!;
        await AcceptAsync(kit, (await kit.Store.ReadAsync(call.CallId, Ct))!, people[1], Guid.NewGuid());
        long version = (await kit.Store.ReadAsync(call.CallId, Ct))!.Version;

        // The same room name on another node, and another room id on the same node: two other rooms.
        Assert.Equal(MediaEventOutcome.Ignored, await kit.Events.ParticipantJoinedAsync(new MediaEventSource("media-2", "RM_current", call.CallId), people[1], "PA_one", Ct));
        Assert.Equal(MediaEventOutcome.Ignored, await kit.Events.RoomFinishedAsync(new MediaEventSource("media-1", "RM_old", call.CallId), Ct));
        Assert.Equal(version, (await kit.Store.ReadAsync(call.CallId, Ct))!.Version);

        var here = new MediaEventSource(placed.NodeName, placed.RoomId, call.CallId);
        Assert.Equal(MediaEventOutcome.Applied, await kit.Events.ParticipantJoinedAsync(here, people[1], "PA_one", Ct));
        Assert.Equal(MediaEventOutcome.Ignored, await kit.Events.ParticipantLeftAsync(here, people[1], "PA_earlier", Ct));
        Assert.Equal(MediaEventOutcome.UnknownCall, await kit.Events.RoomFinishedAsync(new MediaEventSource("media-1", "RM_x", Guid.NewGuid()), Ct));
        Assert.Equal(CallState.Active, (await kit.Store.ReadAsync(call.CallId, Ct))!.State);

        // The seat's own session leaving is not a leave (P48): the seat stays joined, marked "media gone since" now (the
        // store writes and reads the mark to the millisecond), the 1:1 call goes on and nothing is deleted.
        DateTime before = kit.Transitions.Now();
        Assert.Equal(MediaEventOutcome.Applied, await kit.Events.ParticipantLeftAsync(here, people[1], "PA_one", Ct));
        CallSeat marked = (await kit.Store.ReadAsync(call.CallId, Ct))!.SeatOf(people[1])!;
        Assert.Equal((CallParticipantState.Joined, "PA_one"), (marked.State, marked.MediaSessionId));
        Assert.InRange(marked.MediaGoneAt!.Value, before, kit.Transitions.Now());
        Assert.Equal(CallState.Active, (await kit.Store.ReadAsync(call.CallId, Ct))!.State);
        Assert.DoesNotContain("delete media-1", kit.Rooms.Calls);

        // The same seat's new session clears the mark; the person's own leave ends the 1:1 call at once, and the room is
        // deleted on its node after the commit.
        Assert.Equal(MediaEventOutcome.Applied, await kit.Events.ParticipantJoinedAsync(here, people[1], "PA_two", Ct));
        Assert.Null((await kit.Store.ReadAsync(call.CallId, Ct))!.SeatOf(people[1])!.MediaGoneAt);
        await kit.Transitions.RunAsync(call.CallId, _ => new CallLeaveEvent(people[1]), Ct);
        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Completed), (ended.State, ended.Outcome));
        Assert.Contains("delete media-1", kit.Rooms.Calls);
    }

    [RequiresSqlServerFact]
    public async Task My_live_calls_are_the_rows_that_ring_or_hold_a_seat_and_the_live_calls_of_my_conversations()
    {
        var kit = new CallTestKit(fixture);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(4, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Group, people[0], [people[1], people[3]], Ct);

        // One of two rung people declines: the call still rings the other, and the decliner's entry says DECLINED (a
        // device of theirs that missed the hint stops ringing on its read), not "no row".
        CallTransitionResult declined = await kit.Transitions.RunAsync(call, _ => new CallDeclineEvent(people[3]), people[3], null, Ct);
        Assert.Equal(CallState.Ringing, declined.Call!.State);
        call = declined.Call;
        LiveCallSummary decliner = Assert.Single(await kit.Store.ReadLiveCallsForUserAsync(people[3], Ct));
        Assert.Equal((call.CallId, (CallParticipantState?)CallParticipantState.Declined, (Guid?)null), (decliner.CallId, decliner.MyState, decliner.MySeatRequestId));

        LiveCallSummary rung = Assert.Single(await kit.Store.ReadLiveCallsForUserAsync(people[1], Ct));
        Assert.Equal((call.CallId, CallParticipantState.Ringing, (Guid?)null), (rung.CallId, rung.MyState, rung.MySeatRequestId));
        Assert.NotNull(rung.RingDeadline);
        LiveCallSummary caller = Assert.Single(await kit.Store.ReadLiveCallsForUserAsync(people[0], Ct));
        Assert.Equal(call.SeatOf(people[0])!.SeatRequestId, caller.MySeatRequestId);

        // A member without a row sees the call of the conversation (the band, T11), without any seat.
        LiveCallSummary member = Assert.Single(await kit.Store.ReadLiveCallsForUserAsync(people[2], Ct));
        Assert.Equal((call.CallId, (CallParticipantState?)null), (member.CallId, member.MyState));

        await kit.Transitions.RunAsync(call, _ => new CallCancelEvent(people[0]), null, null, Ct);
        Assert.Empty(await kit.Store.ReadLiveCallsForUserAsync(people[1], Ct));
        Assert.Empty(await kit.Store.ReadLiveCallsForUserAsync(people[2], Ct));
        Assert.Empty(await kit.Store.ReadLiveCallsForUserAsync(people[3], Ct));
    }

    private static Task<CallTransitionResult> AcceptAsync(CallTestKit kit, CallSnapshot basis, Guid user, Guid request) =>
        kit.Transitions.RunAsync(basis, _ => new CallAcceptEvent(user, request, Guid.NewGuid()), user, null, Ct);

    /// <summary>Ends <paramref name="call"/> for everyone and rings a new 1:1 call in the conversation.</summary>
    private static async Task<CallSnapshot> EndAndRingAsync(CallTestKit kit, Guid conversation, CallSnapshot call, Guid[] people)
    {
        await kit.Transitions.RunAsync(call.CallId, _ => new CallEndEvent(people[0]), Ct);
        return await kit.RingAsync(conversation, CallKind.Direct, people[0], [people[1]], Ct);
    }
}
