using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Data;
using Yanki.IntegrationTests.Data;
using Yanki.Media.Nodes;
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
    private static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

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

        // P47 b: a removed row says who removed the person (the meeting's host); no other row carries it.
        Assert.All(first.Calls.Concat(second.Calls).SelectMany(c => c.Participants), p => Assert.Null(p.RemovedBy));
        await kit.ActAsync(meeting, group[0], new CallRemoveEvent(group[0], group[1]), Ct);
        AdminLiveCallDto removedIn = Ok(await AdminMediaEndpoints.ListLiveCallsAsync(null, null, services, Ct)).Calls.Single(c => c.Id == meeting.CallId);
        Assert.Equal((CallParticipantStateDto.Removed, (Guid?)group[0]), removedIn.Participants.Where(p => p.UserId == group[1]).Select(p => (p.State, p.RemovedBy)).Single());
        Assert.Null(removedIn.Participants.Single(p => p.UserId == group[0]).RemovedBy);

        // A call that ends leaves the list.
        await kit.ActAsync(ringing, pair[0], new CallCancelEvent(pair[0]), Ct);
        AdminLiveCallsResponse after = Ok(await AdminMediaEndpoints.ListLiveCallsAsync(null, null, services, Ct));
        Assert.Equal([orphan.CallId, meeting.CallId], after.Calls.Select(c => c.Id));
    }

    [RequiresSqlServerFact]
    public async Task A_node_that_is_not_healthy_says_why_from_its_last_probe_and_no_other_node_does()
    {
        // P47 b: the reason is the registry's for the node's last failed probe, given only for a node that is not healthy.
        // media-a: its key is missing (not healthy); media-b: healthy, though its last single probe failed (healthy until a
        // second failure); media-c: not healthy by the rooms' word but never probed by the registry (no reason to give).
        var rooms = new StandInMediaRooms("media-a", "media-b", "media-c");
        rooms.SetHealthy("media-a", false);
        rooms.SetHealthy("media-c", false);
        var registry = new MediaNodeRegistry(
            Options.Create(new MediaOptions
            {
                Nodes = [.. new[] { "media-a", "media-b", "media-c" }.Select(n => new MediaNodeOptions { Name = n, Url = "http://127.0.0.1:1/" })],
            }),
            fixture.Clock,
            NullLogger<MediaNodeRegistry>.Instance);
        registry.RecordProbe("media-a", MediaNodeFailure.KeyMissing);
        registry.RecordProbe("media-b", null);
        registry.RecordProbe("media-b", MediaNodeFailure.Unreachable);
        AdminMediaEndpointServices services = new(
            fixture.Clock,
            NullLogger<AdminMediaEndpointServices>.Instance,
            Options.Create(new PushOptions()),
            fixture.Resolve<SqlConnectionSource>(),
            rooms,
            registry);

        AdminMediaNodesResponse nodes = Ok(await AdminMediaEndpoints.ListMediaNodesAsync(services, Ct));
        Assert.Equal(
            new (string, bool, AdminMediaNodeFailureDto?)[] { ("media-a", false, AdminMediaNodeFailureDto.KeyMissing), ("media-b", true, null), ("media-c", false, null) },
            nodes.Nodes.Select(n => (n.Name, n.Healthy, n.Failure)));
        Assert.Contains(
            "\"failure\":\"key_missing\"",
            System.Text.Json.JsonSerializer.Serialize(nodes.Nodes[0], Web),
            StringComparison.Ordinal);
    }

    private static T Ok<T>(Results<Ok<T>, ProblemHttpResult> answer) =>
        Assert.IsType<Ok<T>>(answer.Result).Value!;
}
