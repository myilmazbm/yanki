using Microsoft.AspNetCore.Http.HttpResults;
using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Data;
using Yanki.Media.Nodes;
using Yanki.Server.Endpoints.Calls;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-move-grace; P29, P46, T6): after a call's placement changes (its room made again, or moved to another
/// node), its people come back one by one, each when its own connection notices. The change marks every seat "media gone
/// since" (P48, whose special case P46 is): no seat is found left for forty-five seconds after the change, and a seat whose
/// person is back loses its mark. The fake LiveKit's webhooks reach nobody: every difference is the reconciliation's to find.
/// </summary>
public sealed class CallMoveGraceTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly IReadOnlySet<string> NoGhosts = new HashSet<string>();

    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task A_one_to_one_call_whose_room_was_made_again_waits_for_the_person_not_back_yet_and_a_second_change_starts_the_time_again()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await ConnectedAsync(kit, conversation, CallKind.Direct, people, sessions);
        FakeLiveKitNode node = NodeOf(kit, call);

        // The other node is down, so the room is made again on the same node. The node restarts between two probes
        // (healthy all along, its rooms gone) and the next pass makes the room again (P29).
        (node == kit.A ? kit.B! : kit.A!).Die();
        await kit.ProbeAsync(MediaNodeRegistry.FailuresToUnhealthy);
        CallSnapshot rebuilt = await RebuildAsync(kit, node, call);
        Assert.NotEqual(call.MediaRoomId, rebuilt.MediaRoomId);

        // The caller is back at once; the callee's connection has not noticed yet. The next pass (thirty seconds on)
        // binds the caller's new session and finds nobody absent: the call goes on.
        await JoinAsync(kit, node, rebuilt, people[0]);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        AssertSeated(await ReadAsync(kit, call), people);

        // The node restarts again inside the time: the room is made once more, and the time starts again from there.
        CallSnapshot again = await RebuildAsync(kit, node, call);
        Assert.NotEqual(rebuilt.MediaRoomId, again.MediaRoomId);
        await JoinAsync(kit, node, again, people[0]);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        AssertSeated(await ReadAsync(kit, call), people);

        // The callee never comes back: the first pass after the time finds the seat absent and the 1:1 call ends as an
        // ordinary call, with its room deleted and one card.
        fixture.Clock.Advance(TimeSpan.FromSeconds(16));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot ended = await ReadAsync(kit, call);
        Assert.Equal((CallState.Ended, CallOutcome.Completed, CallParticipantState.Left), (ended.State, ended.Outcome, ended.SeatOf(people[1])!.State));
        Assert.DoesNotContain(node.Rooms, r => r.Name == MediaNames.RoomName(call.CallId));
        Assert.Single(await kit.MessagesAsync(conversation, Ct));
    }

    [RequiresSqlServerFact]
    public async Task A_one_to_one_call_moved_to_another_node_waits_for_the_person_not_back_yet_and_the_same_placement_written_again_does_not_extend_it()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await ConnectedAsync(kit, conversation, CallKind.Direct, people, sessions);
        FakeLiveKitNode first = NodeOf(kit, call);
        FakeLiveKitNode other = first == kit.A ? kit.B! : kit.A!;

        // The call's node dies; the caller's "where is my call" (the endpoint's own move off an unhealthy node, T6) moves
        // the room to the other node and stamps the change.
        first.Die();
        await kit.ProbeAsync(MediaNodeRegistry.FailuresToUnhealthy);
        Results<Ok<CallJoinResponse>, ProblemHttpResult> located = await CallLocateTests.LocateAsync(
            CallLocateTests.Requests(kit), call.CallId, people[0], sessions[0], call.SeatOf(people[0])!.SeatRequestId!.Value);
        Assert.EndsWith("/" + other.Name, Assert.IsType<Ok<CallJoinResponse>>(located.Result).Value!.Media.Url, StringComparison.Ordinal);
        CallSnapshot moved = await ReadAsync(kit, call);
        Assert.Equal(other.Name, moved.MediaNode);

        // The caller is back in the new room, the callee not yet: the next pass ends nobody.
        await JoinAsync(kit, other, moved, people[0]);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        AssertSeated(await ReadAsync(kit, call), people);

        // A request that lost the race on the same room writes the same placement again: that is no change and does not
        // start the time again. The first pass after the time ends the callee's seat and the call.
        CallPlacement? found = await kit.Store.SetPlacementAsync(call.CallId, other.Name, new CallPlacement(moved.MediaNode!, moved.MediaRoomId!), Ct);
        Assert.Equal(new CallPlacement(moved.MediaNode!, moved.MediaRoomId!), found);
        fixture.Clock.Advance(TimeSpan.FromSeconds(16));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot ended = await ReadAsync(kit, call);
        Assert.Equal((CallState.Ended, CallOutcome.Completed, CallParticipantState.Left), (ended.State, ended.Outcome, ended.SeatOf(people[1])!.State));
        Assert.Single(await kit.MessagesAsync(conversation, Ct));
    }

    [RequiresSqlServerFact]
    public async Task Inside_the_time_a_leave_and_an_ended_session_still_end_their_seats_at_once_and_only_absence_waits()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(4, Ct);
        CallSnapshot call = await ConnectedAsync(kit, conversation, CallKind.Group, people, sessions);
        FakeLiveKitNode node = NodeOf(kit, call);
        (node == kit.A ? kit.B! : kit.A!).Die();
        await kit.ProbeAsync(MediaNodeRegistry.FailuresToUnhealthy);
        CallSnapshot rebuilt = await RebuildAsync(kit, node, call);

        // people[0] and people[1] are back. people[1] hangs up at once: the seat is left at once. people[3]'s session
        // ends (signed out elsewhere): the next pass takes the seat out despite the time. people[2], not back yet with a
        // live session, keeps the seat.
        await JoinAsync(kit, node, rebuilt, people[0]);
        await JoinAsync(kit, node, rebuilt, people[1]);
        await kit.ActAsync(call, people[1], new CallLeaveEvent(people[1]), Ct);
        Assert.Equal(CallParticipantState.Left, (await ReadAsync(kit, call)).SeatOf(people[1])!.State);
        await kit.ExecAsync("UPDATE dbo.sessions SET revoked_at = SYSUTCDATETIME() WHERE id = @s;", Ct, ("@s", sessions[3]));
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot after = await ReadAsync(kit, call);
        Assert.Equal(
            (CallState.Active, CallParticipantState.Joined, CallParticipantState.Left, CallParticipantState.Joined, CallParticipantState.Left),
            (after.State, after.SeatOf(people[0])!.State, after.SeatOf(people[1])!.State, after.SeatOf(people[2])!.State, after.SeatOf(people[3])!.State));

        // The class shares one database and every kit names its nodes alike: no live call is left behind.
        await kit.ActAsync(call, people[0], new CallLeaveEvent(people[0]), Ct);
        await kit.ActAsync(call, people[2], new CallLeaveEvent(people[2]), Ct);
        Assert.Equal(CallState.Ended, (await ReadAsync(kit, call)).State);
    }

    /// <summary>A call of <paramref name="people"/> in which everyone has answered, connected and been bound by a pass.</summary>
    private async Task<CallSnapshot> ConnectedAsync(CallJobsKit kit, Guid conversation, CallKind kind, Guid[] people, Guid[] sessions)
    {
        CallSnapshot call = await kit.RingAsync(conversation, kind, people, sessions, Ct);
        for (int i = 1; i < people.Length; i++)
        {
            await kit.ActAsync(call, people[i], new CallAcceptEvent(people[i], Guid.NewGuid(), sessions[i]), Ct);
        }

        call = await ReadAsync(kit, call);
        FakeLiveKitNode node = NodeOf(kit, call);
        foreach (Guid person in people)
        {
            await JoinAsync(kit, node, call, person);
        }

        // Past the seats' connect grace: the pass binds every listed session.
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        call = await ReadAsync(kit, call);
        Assert.All(call.Participants, s => Assert.NotNull(s.MediaSessionId));
        return call;
    }

    /// <summary>The node restarts between two probes (its rooms gone) and a pass makes the call's room again on it.</summary>
    private static async Task<CallSnapshot> RebuildAsync(CallJobsKit kit, FakeLiveKitNode node, CallSnapshot call)
    {
        node.Die();
        node.Revive();
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot rebuilt = await ReadAsync(kit, call);
        Assert.Equal((CallState.Active, node.Name), (rebuilt.State, rebuilt.MediaNode));
        Assert.Contains(node.Rooms, r => r.Sid == rebuilt.MediaRoomId);
        return rebuilt;
    }

    private static void AssertSeated(CallSnapshot call, Guid[] people)
    {
        Assert.Equal(CallState.Active, call.State);
        Assert.All(people, p => Assert.Equal(CallParticipantState.Joined, call.SeatOf(p)!.State));
    }

    private static async Task<CallSnapshot> ReadAsync(CallJobsKit kit, CallSnapshot call) => (await kit.Store.ReadAsync(call.CallId, Ct))!;

    private static FakeLiveKitNode NodeOf(CallJobsKit kit, CallSnapshot call) => call.MediaNode == kit.A!.Name ? kit.A : kit.B!;

    private static async Task JoinAsync(CallJobsKit kit, FakeLiveKitNode node, CallSnapshot call, Guid person)
    {
        var room = new MediaRoomRef(call.MediaNode!, call.MediaRoomId!, call.CallId);
        MediaSeat seat = await kit.Rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), Ct);
        FakeJoin joined = await node.JoinAsync(seat.Token);
        Assert.True(joined.Joined, joined.Error);
    }
}
