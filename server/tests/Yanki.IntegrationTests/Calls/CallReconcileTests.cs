using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Data;
using Yanki.Media.Nodes;
using Yanki.Server.CallJobs;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-jobs; T4, T5, P1, P29, P30): the reconciliation against the fake LiveKit (two nodes, the product's media
/// module, real SQL, the fake clock). The fake's webhooks reach nobody unless a test hands them on: every webhook is
/// lost, and the late, repeated and reordered ones are delivered by the test through <see cref="IMediaEvents"/>.
/// </summary>
public sealed class CallReconcileTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly IReadOnlySet<string> NoGhosts = new HashSet<string>();

    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task Lost_late_repeated_and_reordered_webhooks_leave_the_seats_right_and_a_lost_leave_ends_the_call()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        (MediaRoomRef room, FakeLiveKitNode node) = Room(kit, call);
        IMediaEvents events = kit.Get<IMediaEvents>();
        var source = new MediaEventSource(room.NodeName, room.RoomId, call.CallId);

        // Both connect; every webhook is lost. Within the grace the pass binds nothing and finds nobody absent.
        FakeJoin caller = await JoinAsync(kit, node, room, people[0]);
        FakeJoin laptop = await JoinAsync(kit, node, room, people[1]);
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot seen = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.All(seen.Participants, s => Assert.Equal((CallParticipantState.Joined, (string?)null), (s.State, s.MediaSessionId)));

        // After it, the lost joins are reported: each seat holds its LiveKit session.
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        seen = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((caller.Sid, laptop.Sid), (seen.SeatOf(people[0])!.MediaSessionId, seen.SeatOf(people[1])!.MediaSessionId));

        // The callee moves the call to the phone (a join takes the seat over); LiveKit drops the laptop's connection. The
        // two webhooks are held; the pass binds the phone's session once its grace is over.
        await kit.ActAsync(call, people[1], new CallJoinEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        FakeJoin phone = await JoinAsync(kit, node, room, people[1]);
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.Null((await kit.Store.ReadAsync(call.CallId, Ct))!.SeatOf(people[1])!.MediaSessionId);
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.Equal(phone.Sid, (await kit.Store.ReadAsync(call.CallId, Ct))!.SeatOf(people[1])!.MediaSessionId);

        // The held webhooks arrive late, in reverse order, and twice: none of them changes the seat.
        Assert.Equal(MediaEventOutcome.Ignored, await events.ParticipantJoinedAsync(source, people[1], phone.Sid!, Ct));
        Assert.Equal(MediaEventOutcome.Ignored, await events.ParticipantLeftAsync(source, people[1], laptop.Sid!, Ct));
        Assert.Equal(MediaEventOutcome.Ignored, await events.ParticipantJoinedAsync(source, people[1], phone.Sid!, Ct));
        Assert.Equal(MediaEventOutcome.Ignored, await events.ParticipantLeftAsync(source, people[1], laptop.Sid!, Ct));
        seen = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Active, CallParticipantState.Joined, phone.Sid), (seen.State, seen.SeatOf(people[1])!.State, seen.SeatOf(people[1])!.MediaSessionId));

        // The phone leaves and that webhook is lost too: the next pass finds the seat absent and marks it (P48), the call
        // goes on; the first pass at least the grace later finds it left, the 1:1 call ends, its room is deleted and its
        // card written.
        await node.LeaveAsync(MediaNames.RoomName(call.CallId), people[1].ToString("D"));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        seen = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Active, CallParticipantState.Joined), (seen.State, seen.SeatOf(people[1])!.State));
        Assert.NotNull(seen.SeatOf(people[1])!.MediaGoneAt);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.Equal(CallState.Active, (await kit.Store.ReadAsync(call.CallId, Ct))!.State);
        fixture.Clock.Advance(TimeSpan.FromSeconds(15));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Completed, CallParticipantState.Left), (ended.State, ended.Outcome, ended.SeatOf(people[1])!.State));
        Assert.DoesNotContain(node.Rooms, r => r.Name == MediaNames.RoomName(call.CallId));
        Assert.Single(await kit.MessagesAsync(conversation, Ct));
    }

    [RequiresSqlServerFact]
    public async Task A_removed_person_back_in_the_room_is_removed_again_with_the_revocation_and_a_seat_whose_session_ended_is_dropped_without()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(3, Ct);
        CallSnapshot meeting = await kit.MeetingAsync(conversation, people[0], sessions[0], Ct);
        await kit.ActAsync(meeting, people[1], new CallJoinEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        await kit.ActAsync(meeting, people[2], new CallJoinEvent(people[2], Guid.NewGuid(), sessions[2]), Ct);
        (MediaRoomRef room, FakeLiveKitNode node) = Room(kit, meeting);
        string roomName = MediaNames.RoomName(meeting.CallId);
        await JoinAsync(kit, node, room, people[0]);
        MediaSeat removedSeat = await kit.Rooms.IssueSeatAsync(room, people[1], MediaGrants.For(CallParticipantRole.Participant), Ct);
        Assert.True((await node.JoinAsync(removedSeat.Token)).Joined);
        await JoinAsync(kit, node, room, people[2]);

        // The host removes people[1]; LiveKit later loses its revocation list (a restart of its process) and the person
        // comes back with the token they still hold. The pass removes them again and writes the revocation moment.
        await kit.ActAsync(meeting, people[0], new CallRemoveEvent(people[0], people[1]), Ct);
        node.RevocationEnabled = false;
        Assert.True((await node.JoinAsync(removedSeat.Token)).Joined);
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.DoesNotContain(node.Participants(roomName), p => p.Identity == people[1].ToString("D"));
        node.RevocationEnabled = true;
        Assert.Equal("invalid token: revoked", (await node.JoinAsync(removedSeat.Token)).Error);

        // people[2]'s session is revoked (sign-out elsewhere, P1): the pass takes the seat out and drops the connection
        // without a revocation of the last minute: a token issued now admits the person again.
        await kit.ExecAsync("UPDATE dbo.sessions SET revoked_at = SYSUTCDATETIME() WHERE id = @s;", Ct, ("@s", sessions[2]));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot after = (await kit.Store.ReadAsync(meeting.CallId, Ct))!;
        Assert.Equal((CallState.Active, CallParticipantState.Left, CallParticipantState.Removed), (after.State, after.SeatOf(people[2])!.State, after.SeatOf(people[1])!.State));
        Assert.DoesNotContain(node.Participants(roomName), p => p.Identity == people[2].ToString("D"));
        MediaSeat fresh = await kit.Rooms.IssueSeatAsync(room, people[2], MediaGrants.For(CallParticipantRole.Participant), Ct);
        Assert.True((await node.JoinAsync(fresh.Token)).Joined);
    }

    [RequiresSqlServerFact]
    public async Task A_ghost_room_on_a_node_that_came_back_and_an_ended_calls_room_are_deleted_and_a_foreign_room_is_left_alone()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        FakeLiveKitNode first = call.MediaNode == kit.A!.Name ? kit.A : kit.B!;
        FakeLiveKitNode other = first == kit.A ? kit.B! : kit.A;

        // An ended call whose room was left on that node, an operator's room, a room named like a call we do not have, and
        // a doctor's probe room.
        CallSnapshot ended = await kit.RingAsync((await kit.ConversationAsync(2, Ct)).Conversation, CallKind.Direct, people, sessions, Ct, place: false);
        await kit.Transitions.RunAsync(ended.CallId, _ => new CallCancelEvent(people[0]), Ct);
        first.CreateRoom(MediaNames.RoomName(ended.CallId));
        first.CreateRoom("operator-standup");
        string stranger = Guid.NewGuid().ToString("D");
        first.CreateRoom(stranger);
        first.CreateRoom("yanki-doctor-00112233aabbccdd");

        // The node goes away, the call moves to the other node, and the node comes back with its rooms (only unreachable).
        first.Die();
        await kit.ProbeAsync(MediaNodeRegistry.FailuresToUnhealthy);
        CallSnapshot live = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal(Yanki.Media.Rooms.MediaPlacementOutcome.Placed, (await kit.Placements.PlaceAsync(call.CallId, new CallPlacement(live.MediaNode!, live.MediaRoomId!), Ct)).Outcome);
        first.Revive(keepState: true);
        await kit.ProbeAsync();
        string ghost = first.Rooms.Single(r => r.Name == MediaNames.RoomName(call.CallId)).Sid;

        // First pass: the ended call's room goes; the ghost is noted, not deleted; the foreign rooms stay.
        ReconcileResult once = await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.Contains(first.Name + "|" + ghost, once.Ghosts);
        Assert.Equal(
            new[] { "operator-standup", stranger, "yanki-doctor-00112233aabbccdd", MediaNames.RoomName(call.CallId) }.Order(StringComparer.Ordinal),
            first.Rooms.Select(r => r.Name).Order(StringComparer.Ordinal));

        // Second pass with the first's hand-on: the ghost goes; the call's room on its node is untouched; nothing foreign goes.
        await kit.Reconcile.PassAsync(once.Ghosts, Ct);
        Assert.Equal(
            new[] { "operator-standup", stranger, "yanki-doctor-00112233aabbccdd" }.Order(StringComparer.Ordinal),
            first.Rooms.Select(r => r.Name).Order(StringComparer.Ordinal));
        CallSnapshot moved = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal(other.Name, moved.MediaNode);
        Assert.Contains(other.Rooms, r => r.Sid == moved.MediaRoomId);
        Assert.Equal(CallState.Active, moved.State);
    }

    [RequiresSqlServerFact]
    public async Task A_live_call_whose_room_vanished_gets_its_room_again_and_does_not_end()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        CallSnapshot before = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        FakeLiveKitNode node = before.MediaNode == kit.A!.Name ? kit.A : kit.B!;
        FakeLiveKitNode other = node == kit.A ? kit.B! : kit.A;

        // The other node is down; the call's node restarts between two probes: healthy all along, its rooms gone.
        other.Die();
        await kit.ProbeAsync(MediaNodeRegistry.FailuresToUnhealthy);
        node.Die();
        node.Revive();
        Assert.Empty(node.Rooms);

        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot after = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Active, node.Name, before.Version), (after.State, after.MediaNode, after.Version));
        Assert.NotEqual(before.MediaRoomId, after.MediaRoomId);
        Assert.Contains(node.Rooms, r => r.Name == MediaNames.RoomName(call.CallId) && r.Sid == after.MediaRoomId);
        Assert.All(after.Participants, s => Assert.Equal(CallParticipantState.Joined, s.State));
    }

    [RequiresSqlServerFact]
    public async Task A_webinar_viewer_whose_connection_may_publish_has_publishing_switched_off()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        DateTime now = kit.Transitions.Now();
        CallSnapshot webinar = await kit.PlaceAsync((await kit.Store.CreateAsync(
            new NewCall(CallKind.Meeting, conversation, people[0], Guid.NewGuid(), sessions[0], null, true, null, null, [], now), Ct)).Call, Ct);
        await kit.ActAsync(webinar, people[1], new CallJoinEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        Assert.Equal(CallParticipantRole.Viewer, (await kit.Store.ReadAsync(webinar.CallId, Ct))!.SeatOf(people[1])!.Role);
        (MediaRoomRef room, FakeLiveKitNode node) = Room(kit, webinar);
        string roomName = MediaNames.RoomName(webinar.CallId);
        string viewer = people[1].ToString("D");

        // The viewer is in the room with a publisher's token (an old one, from before a demotion): the pass switches
        // publishing off and counts it; the host keeps publishing.
        await JoinAsync(kit, node, room, people[0]);
        await JoinAsync(kit, node, room, people[1]);
        Assert.True(node.Participants(roomName).Single(p => p.Identity == viewer).CanPublish);
        ReconcileResult result = await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.Equal(1, result.Differences);
        Assert.False(node.Participants(roomName).Single(p => p.Identity == viewer).CanPublish);
        Assert.True(node.Participants(roomName).Single(p => p.Identity == people[0].ToString("D")).CanPublish);

        // Nothing more to do on the next pass.
        Assert.Equal(0, (await kit.Reconcile.PassAsync(NoGhosts, Ct)).Differences);
    }

    [RequiresSqlServerFact]
    public async Task A_viewer_promoted_while_the_pass_runs_keeps_publishing()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(3, Ct);
        DateTime now = kit.Transitions.Now();
        CallSnapshot webinar = await kit.PlaceAsync((await kit.Store.CreateAsync(
            new NewCall(CallKind.Meeting, conversation, people[0], Guid.NewGuid(), sessions[0], null, true, null, null, [], now), Ct)).Call, Ct);
        await kit.ActAsync(webinar, people[1], new CallJoinEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        await kit.ActAsync(webinar, people[2], new CallJoinEvent(people[2], Guid.NewGuid(), sessions[2]), Ct);
        (MediaRoomRef room, FakeLiveKitNode node) = Room(kit, webinar);
        string roomName = MediaNames.RoomName(webinar.CallId);
        foreach (Guid person in people)
        {
            await JoinAsync(kit, node, room, person);
        }

        // people[1] is promoted after the pass's SQL read and before its listing; people[2] after the guard's own read
        // and before its switch reaches the node. Neither promotion is undone.
        int stage = 0;
        node.BeforeAnswer = async (method, _) =>
        {
            if (stage == 0 && method == "ListRooms")
            {
                stage = 1;
                await kit.ActAsync(webinar, people[0], new CallSetCohostEvent(people[0], people[1], Cohost: true), Ct);
                stage = 2;
            }
            else if (stage == 2 && method == "UpdateParticipant")
            {
                stage = 3;
                await kit.ActAsync(webinar, people[0], new CallSetCohostEvent(people[0], people[2], Cohost: true), Ct);
            }
        };

        ReconcileResult result = await kit.Reconcile.PassAsync(NoGhosts, Ct);
        node.BeforeAnswer = null;
        Assert.Equal(3, stage);
        Assert.Equal(0, result.Differences);
        Assert.All(node.Participants(roomName), p => Assert.True(p.CanPublish, p.Identity));
        CallSnapshot after = (await kit.Store.ReadAsync(webinar.CallId, Ct))!;
        Assert.Equal((CallParticipantRole.Cohost, CallParticipantRole.Cohost), (after.SeatOf(people[1])!.Role, after.SeatOf(people[2])!.Role));

        // The class shares one database and every kit names its nodes alike: a live call left behind would be "missing" on
        // the next test's node and made again there.
        await kit.ActAsync(webinar, people[0], new CallEndEvent(people[0]), Ct);
    }

    private static (MediaRoomRef Room, FakeLiveKitNode Node) Room(CallJobsKit kit, CallSnapshot call)
    {
        var room = new MediaRoomRef(call.MediaNode!, call.MediaRoomId!, call.CallId);
        return (room, call.MediaNode == kit.A!.Name ? kit.A : kit.B!);
    }

    private static async Task<FakeJoin> JoinAsync(CallJobsKit kit, FakeLiveKitNode node, MediaRoomRef room, Guid person)
    {
        MediaSeat seat = await kit.Rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), Ct);
        FakeJoin joined = await node.JoinAsync(seat.Token);
        Assert.True(joined.Joined, joined.Error);
        return joined;
    }
}
