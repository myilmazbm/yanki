using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Data;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Endpoints.Admin;
using Yanki.Server.Endpoints.Calls;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-admin-media): the admin panel's media reads against real SQL and the product's media module over the fake
/// LiveKit (two nodes): the nodes with this node's last probe and the live calls and seats per node; the live calls newest
/// first, page by page, with every participant row, including a call whose node is no longer configured (P45: the list is
/// where an operator finds it). The handlers are called as the route calls them; the route's authorization is
/// <c>M5EndpointSkeletonTests</c>'.
/// </summary>
public sealed class AdminMediaReadTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task The_nodes_and_the_live_calls_are_what_the_records_and_this_nodes_probe_say()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        AdminMediaEndpointServices services = new(
            fixture.Clock,
            NullLogger<AdminMediaEndpointServices>.Instance,
            Options.Create(new PushOptions()),
            kit.Get<SqlConnectionSource>(),
            kit.Rooms);

        // Three live calls, oldest first: a meeting with two seats, a ringing direct call (one seat, one ringing row), and a
        // meeting moved by hand to a node no api node knows any more.
        (Guid groupConversation, Guid[] group, Guid[] groupSessions) = await kit.ConversationAsync(3, Ct);
        CallSnapshot meeting = await kit.MeetingAsync(groupConversation, group[0], groupSessions[0], Ct);
        await kit.ActAsync(meeting, group[1], new CallJoinEvent(group[1], Guid.NewGuid(), groupSessions[1]), Ct);
        (Guid directConversation, Guid[] pair, Guid[] pairSessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot ringing = await kit.RingAsync(directConversation, CallKind.Direct, pair, pairSessions, Ct);
        (Guid orphanConversation, Guid[] orphanPeople, Guid[] orphanSessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot orphan = await kit.MeetingAsync(orphanConversation, orphanPeople[0], orphanSessions[0], Ct);
        await kit.ExecAsync("UPDATE dbo.calls SET media_node = 'media-gone' WHERE id = @id;", Ct, ("@id", orphan.CallId));

        // Nodes: both configured nodes, healthy by the last probe, with their live calls and seats from our records (the
        // call on the unknown node is counted under no configured node).
        AdminMediaNodesResponse nodes = Ok(await AdminMediaEndpoints.ListMediaNodesAsync(services, Ct));
        Assert.Equal(["media-a", "media-b"], nodes.Nodes.Select(n => n.Name));
        Assert.All(nodes.Nodes, n => Assert.True(n.Healthy && n.CheckedAt is not null));
        Assert.Equal((2, 3), (nodes.Nodes.Sum(n => n.Rooms), nodes.Nodes.Sum(n => n.Participants)));
        AdminMediaNodeDto meetingNode = nodes.Nodes.Single(n => n.Name == meeting.MediaNode);
        AdminMediaNodeDto ringingNode = nodes.Nodes.Single(n => n.Name == ringing.MediaNode);
        Assert.Equal(meetingNode == ringingNode ? (2, 3) : (1, 2), (meetingNode.Rooms, meetingNode.Participants));

        // A node that stops answering is unhealthy after the probe's two failures, with the time of the last probe.
        FakeLiveKitNode dead = meeting.MediaNode == kit.A!.Name ? kit.A : kit.B!;
        dead.Die();
        await kit.ProbeAsync(2);
        AdminMediaNodeDto unhealthy = Ok(await AdminMediaEndpoints.ListMediaNodesAsync(services, Ct)).Nodes.Single(n => n.Name == dead.Name);
        Assert.False(unhealthy.Healthy);
        Assert.NotNull(unhealthy.CheckedAt);

        // Calls: newest first, two to a page; the cursor reads the rest; every participant row with its state and role.
        AdminLiveCallsResponse first = Ok(await AdminMediaEndpoints.ListLiveCallsAsync("2", null, services, Ct));
        Assert.Equal([orphan.CallId, ringing.CallId], first.Calls.Select(c => c.Id));
        Assert.NotNull(first.NextCursor);
        AdminLiveCallsResponse second = Ok(await AdminMediaEndpoints.ListLiveCallsAsync("2", first.NextCursor, services, Ct));
        Assert.Equal([meeting.CallId], second.Calls.Select(c => c.Id));
        Assert.Null(second.NextCursor);

        AdminLiveCallDto gone = first.Calls[0];
        Assert.Equal(("media-gone", orphanConversation, CallKindDto.Meeting, CallStateDto.Active), (gone.Node, gone.ConversationId, gone.Kind, gone.State));
        AdminLiveCallDto direct = first.Calls[1];
        Assert.Equal((CallKindDto.Direct, CallStateDto.Ringing, ringing.MediaNode), (direct.Kind, direct.State, direct.Node));
        Assert.Equal(
            new[] { (pair[0], CallParticipantStateDto.Joined), (pair[1], CallParticipantStateDto.Ringing) }.OrderBy(p => p.Item1),
            direct.Participants.Select(p => (p.UserId, p.State)).OrderBy(p => p.UserId));
        AdminLiveCallDto group0 = second.Calls[0];
        Assert.Equal(CallRoleDto.Host, group0.Participants.Single(p => p.UserId == group[0]).Role);
        Assert.Equal(meeting.StartedAt, group0.StartedAt.UtcDateTime);

        // A call that ends leaves the list.
        await kit.ActAsync(ringing, pair[0], new CallCancelEvent(pair[0]), Ct);
        AdminLiveCallsResponse after = Ok(await AdminMediaEndpoints.ListLiveCallsAsync(null, null, services, Ct));
        Assert.Equal([orphan.CallId, meeting.CallId], after.Calls.Select(c => c.Id));
    }

    private static T Ok<T>(Results<Ok<T>, ProblemHttpResult> answer) =>
        Assert.IsType<Ok<T>>(answer.Result).Value!;
}
