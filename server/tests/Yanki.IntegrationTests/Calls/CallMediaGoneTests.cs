using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Data;
using Yanki.Media.Nodes;
using Yanki.Server.CallJobs;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-media-gone; P48, P52 c): a media departure is not a leave. A seat whose media session left waits
/// <see cref="CallRules.MediaGoneGrace"/> for a new session of the same seat and is found left by the reconciliation after
/// it, from SQL, whatever its media node is doing. The fake LiveKit's webhooks reach nobody unless a test hands them on.
/// </summary>
public sealed class CallMediaGoneTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly IReadOnlySet<string> NoGhosts = new HashSet<string>();

    private static CancellationToken Ct => CancellationToken.None;

    /// <summary>
    /// P48 (5): everybody's media goes (both tabs closed: LiveKit reports both sessions left) and nobody returns. The call
    /// ends as completed by the product's rule within a pass after the grace, with its room deleted and one card, long
    /// before the room's own timers (120 s since m5-e2e-calls) could end it as failed; the room's late end changes nothing.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Everyones_media_goes_and_nobody_returns_the_call_ends_completed_by_the_grace_and_not_failed_by_the_room()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        (CallSnapshot call, FakeLiveKitNode node, string[] sids) = await ConnectedAsync(kit, conversation, CallKind.Direct, people, sessions);
        IMediaEvents events = kit.Get<IMediaEvents>();
        var source = new MediaEventSource(call.MediaNode!, call.MediaRoomId!, call.CallId);

        for (int i = 0; i < people.Length; i++)
        {
            await node.LeaveAsync(MediaNames.RoomName(call.CallId), people[i].ToString("D"));
            Assert.Equal(MediaEventOutcome.Applied, await events.ParticipantLeftAsync(source, people[i], sids[i], Ct));
        }

        // Inside the grace the call goes on, both seats joined and marked.
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot waiting = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal(CallState.Active, waiting.State);
        Assert.All(waiting.Participants, s => Assert.Equal(CallParticipantState.Joined, s.State));
        Assert.All(waiting.Participants, s => Assert.NotNull(s.MediaGoneAt));

        // The first pass at the grace: completed, the room deleted by the product, one card.
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Completed), (ended.State, ended.Outcome));
        Assert.DoesNotContain(node.Rooms, r => r.Name == MediaNames.RoomName(call.CallId));
        Assert.Single(await kit.MessagesAsync(conversation, Ct));
        Assert.Equal(MediaEventOutcome.Ignored, await events.RoomFinishedAsync(source, Ct));
        Assert.Equal(CallOutcome.Completed, (await kit.Store.ReadAsync(call.CallId, Ct))!.Outcome);
    }

    /// <summary>
    /// P48 (the reviewer's question): a mark is never left without a judge. One person's media leaves, then the call's
    /// media node becomes unreachable (the pass lists nothing on it): the seat is still found left after the grace, and
    /// the group call goes on for the others. A person who comes back within the grace keeps the seat.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_seat_marked_behind_a_node_that_went_away_is_still_found_left_after_the_grace()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(3, Ct);
        (CallSnapshot call, FakeLiveKitNode node, string[] sids) = await ConnectedAsync(kit, conversation, CallKind.Group, people, sessions);
        IMediaEvents events = kit.Get<IMediaEvents>();
        var source = new MediaEventSource(call.MediaNode!, call.MediaRoomId!, call.CallId);
        string roomName = MediaNames.RoomName(call.CallId);

        // people[1] and people[2] lose their media; people[1] comes back with a new session within the grace.
        foreach (int i in new[] { 1, 2 })
        {
            await node.LeaveAsync(roomName, people[i].ToString("D"));
            Assert.Equal(MediaEventOutcome.Applied, await events.ParticipantLeftAsync(source, people[i], sids[i], Ct));
        }

        FakeJoin back = await JoinAsync(kit, node, call, people[1]);
        Assert.Equal(MediaEventOutcome.Applied, await events.ParticipantJoinedAsync(source, people[1], back.Sid!, Ct));

        // The node goes away: unhealthy, its rooms are not listed. The seat still marked is judged from SQL.
        node.Die();
        await kit.ProbeAsync(MediaNodeRegistry.FailuresToUnhealthy);
        fixture.Clock.Advance(CallRules.MediaGoneGrace);
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot after = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal(
            (CallState.Active, CallParticipantState.Joined, CallParticipantState.Joined, CallParticipantState.Left),
            (after.State, after.SeatOf(people[0])!.State, after.SeatOf(people[1])!.State, after.SeatOf(people[2])!.State));
        Assert.Null(after.SeatOf(people[1])!.MediaGoneAt);

        // The class shares one database and every kit names its nodes alike: no live call is left behind.
        await kit.ActAsync(call, people[0], new CallLeaveEvent(people[0]), Ct);
        await kit.ActAsync(call, people[1], new CallLeaveEvent(people[1]), Ct);
        Assert.Equal(CallState.Ended, (await kit.Store.ReadAsync(call.CallId, Ct))!.State);
    }

    /// <summary>
    /// P48 (the review's F2): a media node that passes the health probe but does not answer the listing cannot keep the
    /// marked seats from being judged. Step 3 stops at its share of the pass, before the chain's budget would cancel the
    /// whole pass, and step 4 still finds the seat left: the 1:1 call ends.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_listing_that_hangs_stops_at_its_share_and_the_marked_seat_is_still_judged()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        call = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        IMediaEvents events = kit.Get<IMediaEvents>();
        var source = new MediaEventSource(call.MediaNode!, call.MediaRoomId!, call.CallId);
        Assert.Equal(MediaEventOutcome.Applied, await events.ParticipantJoinedAsync(source, people[0], "PA_hang0", Ct));
        Assert.Equal(MediaEventOutcome.Applied, await events.ParticipantJoinedAsync(source, people[1], "PA_hang1", Ct));
        Assert.Equal(MediaEventOutcome.Applied, await events.ParticipantLeftAsync(source, people[1], "PA_hang1", Ct));
        fixture.Clock.Advance(CallRules.MediaGoneGrace);

        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.StandIn.HangListing = began;
        Task<ReconcileResult> pass = kit.Reconcile.PassAsync(NoGhosts, Ct);
        await began.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.False(pass.IsCompleted);
        fixture.Clock.Advance(CallReconcilePass.NodesShare);
        ReconcileResult result = await pass.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(0, result.NodesListed);
        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Completed, CallParticipantState.Left), (ended.State, ended.Outcome, ended.SeatOf(people[1])!.State));
    }

    /// <summary>A call of <paramref name="people"/> in which everyone has answered, connected and been bound by a pass.</summary>
    private async Task<(CallSnapshot Call, FakeLiveKitNode Node, string[] Sids)> ConnectedAsync(
        CallJobsKit kit, Guid conversation, CallKind kind, Guid[] people, Guid[] sessions)
    {
        CallSnapshot call = await kit.RingAsync(conversation, kind, people, sessions, Ct);
        for (int i = 1; i < people.Length; i++)
        {
            await kit.ActAsync(call, people[i], new CallAcceptEvent(people[i], Guid.NewGuid(), sessions[i]), Ct);
        }

        call = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        FakeLiveKitNode node = call.MediaNode == kit.A!.Name ? kit.A : kit.B!;
        var sids = new string[people.Length];
        for (int i = 0; i < people.Length; i++)
        {
            sids[i] = (await JoinAsync(kit, node, call, people[i])).Sid!;
        }

        // Past the seats' connect grace: the pass binds every listed session.
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        call = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.All(call.Participants, s => Assert.NotNull(s.MediaSessionId));
        return (call, node, sids);
    }

    private static async Task<FakeJoin> JoinAsync(CallJobsKit kit, FakeLiveKitNode node, CallSnapshot call, Guid person)
    {
        var room = new MediaRoomRef(call.MediaNode!, call.MediaRoomId!, call.CallId);
        MediaSeat seat = await kit.Rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), Ct);
        FakeJoin joined = await node.JoinAsync(seat.Token);
        Assert.True(joined.Joined, joined.Error);
        return joined;
    }
}
