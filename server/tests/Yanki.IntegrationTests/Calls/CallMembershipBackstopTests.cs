using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Data.Calls;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Endpoints.Meetings;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-meetings-merge; P19, P28): what the reconciliation does for the meetings, against the fake LiveKit and real SQL.
/// P19's backstop: a membership change the membership step's queue never saw (here: the row deleted in SQL, as after a
/// node that stopped before its queue was worked off) is acted on by the next pass. P28's second shield: a demoted
/// webinar co-host whose drop did not reach the media node.
/// </summary>
public sealed class CallMembershipBackstopTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly IReadOnlySet<string> NoGhosts = new HashSet<string>();

    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task A_membership_change_the_queue_never_saw_is_acted_on_by_the_reconciliation()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();

        // A conversation meeting: the host and bob seated, bob connected.
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(3, Ct);
        (Guid host, Guid bob) = (people[0], people[1]);
        CallSnapshot meeting = await kit.MeetingAsync(conversation, host, sessions[0], Ct);
        await kit.ActAsync(meeting, bob, new CallJoinEvent(bob, Guid.NewGuid(), sessions[1]), Ct);
        var room = new MediaRoomRef(meeting.MediaNode!, meeting.MediaRoomId!, meeting.CallId);
        FakeLiveKitNode node = meeting.MediaNode == kit.A!.Name ? kit.A : kit.B!;
        MediaSeat bobSeat = await kit.Rooms.IssueSeatAsync(room, bob, MediaGrants.For(CallParticipantRole.Participant), Ct);
        Assert.True((await node.JoinAsync(bobSeat.Token)).Joined);

        // bob stops being a member and nothing tells the call (no event reached any queue).
        await kit.ExecAsync("DELETE FROM dbo.conversation_members WHERE conversation_id = @c AND user_id = @u;", Ct, ("@c", conversation), ("@u", bob));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);

        // He has left the call (not removed), is out of the room, and the token he holds is revoked.
        CallSnapshot after = (await kit.Store.ReadAsync(meeting.CallId, Ct))!;
        Assert.Equal((CallState.Active, CallParticipantState.Left, (Guid?)null), (after.State, after.SeatOf(bob)!.State, after.SeatOf(bob)!.RemovedBy));
        Assert.DoesNotContain(node.Participants(MediaNames.RoomName(meeting.CallId)), p => p.Identity == bob.ToString("D"));
        Assert.Equal("invalid token: revoked", (await node.JoinAsync(bobSeat.Token)).Error);

        // A second pass finds nothing more to do.
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.Equal(after.Version, (await kit.Store.ReadAsync(meeting.CallId, Ct))!.Version);

        // Added back while the meeting lives, he joins again: nothing in the call kept him out.
        await kit.ExecAsync(
            """
            INSERT INTO dbo.conversation_members (conversation_id, user_id, role, last_read_seq, visible_from_seq, mention_count, muted, notify_level, joined_at)
            VALUES (@c, @u, 0, 0, 1, 0, 0, 0, SYSUTCDATETIME());
            """,
            Ct,
            ("@c", conversation),
            ("@u", bob));
        CallTransitionResult back = await kit.ActAsync(meeting, bob, new CallJoinEvent(bob, Guid.NewGuid(), sessions[1]), Ct);
        Assert.Equal((CallAnswer.Ok, CallParticipantState.Joined), (back.Answer, back.Call!.SeatOf(bob)!.State));

        // A step that read him as a former member before he came back (the backstop's read, or the queue's) leaves him seated.
        Assert.False(await CallMembershipEnd.TakeOutAsync(kit.Store, kit.Get<SqlMeetingStore>(), kit.Transitions, meeting.CallId, bob, Ct));
        Assert.Equal(CallParticipantState.Joined, (await kit.Store.ReadAsync(meeting.CallId, Ct))!.SeatOf(bob)!.State);

        // A ringing group call: a rung person who left stops ringing as if they hung up (no missed call for them); when
        // nobody is left to ring, the call ends unanswered and no row is missed.
        (Guid group, Guid[] members, Guid[] memberSessions) = await kit.ConversationAsync(3, Ct);
        CallSnapshot ringing = await kit.RingAsync(group, CallKind.Group, members, memberSessions, Ct);
        await kit.ExecAsync("DELETE FROM dbo.conversation_members WHERE conversation_id = @c AND user_id = @u;", Ct, ("@c", group), ("@u", members[2]));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot still = (await kit.Store.ReadAsync(ringing.CallId, Ct))!;
        Assert.Equal((CallState.Ringing, CallParticipantState.Declined, CallParticipantState.Ringing), (still.State, still.SeatOf(members[2])!.State, still.SeatOf(members[1])!.State));

        await kit.ExecAsync("DELETE FROM dbo.conversation_members WHERE conversation_id = @c AND user_id = @u;", Ct, ("@c", group), ("@u", members[1]));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        CallSnapshot over = (await kit.Store.ReadAsync(ringing.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Missed), (over.State, over.Outcome));
        Assert.DoesNotContain(over.Participants, p => p.State == CallParticipantState.Missed);
        Assert.DoesNotContain(kit.Hints.Published, h => h.Call.CallId == ringing.CallId && h.Changes.Any(c => c.To == CallParticipantState.Missed));
    }

    /// <summary>
    /// P28's second shield (docs/m5-plan.md P28, the m5-calls-jobs entry of section 4): when the demotion's drop does not
    /// reach the media node, the reconciliation closes publishing on the viewer's seat. On this tree it does not: the pass
    /// binds the still-connected publisher's session to the viewer's seat and leaves its permission as it is (the node's
    /// listing carries no permission). This test describes the rule and is turned on by the package that builds it.
    /// </summary>
    [RequiresSqlServerFact(Skip = "P28's second shield is not built yet (m5-calls-jobs-finish): the reconciliation leaves a demoted viewer publishing.")]
    public async Task A_demoted_cohost_whose_drop_did_not_reach_the_node_loses_publishing_by_the_reconciliation()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        (Guid host, Guid viewer) = (people[0], people[1]);
        DateTime now = kit.Transitions.Now();
        CallCreateResult created = await kit.Store.CreateAsync(
            new NewCall(CallKind.Meeting, conversation, host, Guid.NewGuid(), sessions[0], null, Webinar: true, null, null, [], now), Ct);
        CallSnapshot webinar = await kit.PlaceAsync(created.Call, Ct);
        await kit.ActAsync(webinar, viewer, new CallJoinEvent(viewer, Guid.NewGuid(), sessions[1]), Ct);
        await kit.ActAsync(webinar, host, new CallSetCohostEvent(host, viewer, Cohost: true), Ct);
        var room = new MediaRoomRef(webinar.MediaNode!, webinar.MediaRoomId!, webinar.CallId);
        FakeLiveKitNode node = webinar.MediaNode == kit.A!.Name ? kit.A : kit.B!;
        MediaSeat cohostSeat = await kit.Rooms.IssueSeatAsync(room, viewer, MediaGrants.For(CallParticipantRole.Cohost), Ct);
        Assert.True((await node.JoinAsync(cohostSeat.Token, publishMicrophone: true)).CanPublish);

        // The demotion commits while the node does not answer: its drop with the revocation is lost.
        node.Die();
        await kit.ActAsync(webinar, host, new CallSetCohostEvent(host, viewer, Cohost: false), Ct);
        node.Revive(keepState: true);
        Assert.Contains(node.Participants(MediaNames.RoomName(webinar.CallId)), p => p.Identity == viewer.ToString("D") && p.CanPublish);

        // After the seat's connect grace, two passes: the viewer's seat must not keep a connection that publishes.
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        await kit.Reconcile.PassAsync(NoGhosts, Ct);
        Assert.DoesNotContain(node.Participants(MediaNames.RoomName(webinar.CallId)), p => p.Identity == viewer.ToString("D") && p.CanPublish);
    }
}
