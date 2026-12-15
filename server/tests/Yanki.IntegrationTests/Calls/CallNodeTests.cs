using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Hosting;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Integration;
using Yanki.Protocol.V1;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Hub.Delivery;
using Yanki.Server.CallJobs;
using Yanki.Server.Endpoints.Calls;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls): calls through real composition roots of <c>yanki.exe</c> (<see cref="SeamCluster"/>: real Kestrel, real
/// mesh, one SQL database), with the call module added the way <c>Modules.cs</c> will add it (<see cref="CallsRegistration"/>)
/// and the small media stand-in behind <c>IMediaRooms</c>: the routes' answers to whoever may not see a call, the hint a
/// device gets, the announcement at connection open, and the repair of a hint lost while a mesh link was down.
/// </summary>
public sealed class CallNodeTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);

    private static readonly string[] MediaSettings =
    [
        "Yanki:Media:Nodes:0:Name=media-1",
        "Yanki:Media:Nodes:0:Url=http://127.0.0.1:1",
    ];

    [RequiresSqlServerFact]
    public async Task The_routes_answer_404_to_whoever_may_not_see_the_call_and_a_level_5_node_announces_calls()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(3, "callnode-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);

        // Both nodes run the call module with media configured; node 0 announces the build's level 5, node 1 is a node of
        // the older build at level 4 (no peer pinning: they do not link, the second is here for its Welcome only).
        await using SeamCluster cluster = await SeamCluster.StartAsync(
            fixture.ConnectionString,
            2,
            pins: static (node, peer) => node == peer,
            services: (index, services) =>
            {
                AddCalls(services, new StandInMediaRooms());
                if (index == 1)
                {
                    FeatureLevelTestHost.UseFeatureLevel(services, NodeFeatureLevel.M4);
                }
            },
            settings: MediaSettings);
        string aliceToken = await cluster.IssueTokenAsync(alice, ct);
        string bobToken = await cluster.IssueTokenAsync(bob, ct);
        string carolToken = await cluster.IssueTokenAsync(carol, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, aliceToken, [bob], ct);

        // The announcement: level 5 fills the call fields; level 4 keeps its Welcome as it was.
        await using RealtimeTestClient bobOnLevel5 = await cluster.ConnectAsync(0, bobToken, ct);
        await using var level4Socket = new RealtimeTestClient(await OpenAsync(cluster, 1, ct));
        Welcome level4 = await level4Socket.HandshakeAsync(bobToken, ct);
        await using var level5Socket = new RealtimeTestClient(await OpenAsync(cluster, 0, ct));
        Welcome level5 = await level5Socket.HandshakeAsync(bobToken, ct);
        Assert.Equal((5u, 30u, 8u, 50u, true, string.Empty), (level5.FeatureLevel, level5.Limits.RingSeconds, level5.Limits.RingMaxMembers, level5.Limits.MaxCallParticipants, level5.Limits.CallsEnabled, level5.Limits.WebPushPublicKey));
        Assert.Equal((4u, 0u, 0u, 0u, false, string.Empty), (level4.FeatureLevel, level4.Limits.RingSeconds, level4.Limits.RingMaxMembers, level4.Limits.MaxCallParticipants, level4.Limits.CallsEnabled, level4.Limits.WebPushPublicKey));

        // alice rings bob: 201 with the media pair; bob's connection rings with no seat request of anybody.
        using HttpClient aliceHttp = cluster.Http(0, aliceToken);
        Guid aliceRequest = Guid.NewGuid();
        using HttpResponseMessage started = await aliceHttp.PostAsJsonAsync(new Uri($"/api/v1/conversations/{conversation:D}/calls", UriKind.Relative), new { requestId = aliceRequest, mode = "ring" }, ct);
        string startedText = await started.Content.ReadAsStringAsync(ct);
        Assert.True(started.StatusCode == HttpStatusCode.Created, startedText);
        using JsonDocument startedBody = JsonDocument.Parse(startedText);
        Guid callId = startedBody.RootElement.GetProperty("call").GetProperty("id").GetGuid();
        Assert.Equal(aliceRequest, startedBody.RootElement.GetProperty("call").GetProperty("seat").GetProperty("requestId").GetGuid());
        Assert.StartsWith("wss://", startedBody.RootElement.GetProperty("media").GetProperty("url").GetString(), StringComparison.Ordinal);

        CallHint ring = await NextCallHintAsync(bobOnLevel5, callId, ct);
        Assert.Equal((CallKind.Group, CallParticipantState.Ringing, string.Empty), (ring.Kind, ring.OwnState, ring.SeatRequestId));
        Assert.True(ring.RingRemainingMs is > 0 and <= 30_000);

        // carol is not a member: every route is 404, never 403; a malformed id is 404 too.
        using HttpClient carolHttp = cluster.Http(0, carolToken);
        foreach ((string method, string path, object? body) in new (string, string, object?)[]
        {
            ("GET", $"/api/v1/calls/{callId:D}", null),
            ("POST", $"/api/v1/calls/{callId:D}/accept", new { requestId = Guid.NewGuid() }),
            ("POST", $"/api/v1/calls/{callId:D}/decline", null),
            ("POST", $"/api/v1/calls/{callId:D}/cancel", null),
            ("POST", $"/api/v1/calls/{callId:D}/leave", null),
            ("POST", $"/api/v1/calls/{callId:D}/end", null),
            ("POST", $"/api/v1/calls/{callId:D}/locate", new { requestId = Guid.NewGuid() }),
            ("POST", $"/api/v1/conversations/{conversation:D}/calls", new { requestId = Guid.NewGuid(), mode = "ring" }),
            ("GET", "/api/v1/calls/not-an-id", null),
        })
        {
            using HttpResponseMessage answer = await SendAsync(carolHttp, method, path, body, ct);
            Assert.True(answer.StatusCode == HttpStatusCode.NotFound, $"{method} {path}: {(int)answer.StatusCode}");
        }

        using HttpResponseMessage carolsList = await carolHttp.GetAsync(new Uri("/api/v1/calls", UriKind.Relative), ct);
        Assert.Equal(0, JsonDocument.Parse(await carolsList.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("calls").GetArrayLength());

        // bob answers on one device; the second device's accept is told the call was answered elsewhere.
        using HttpClient bobHttp = cluster.Http(0, bobToken);
        using HttpResponseMessage accepted = await SendAsync(bobHttp, "POST", $"/api/v1/calls/{callId:D}/accept", new { requestId = Guid.NewGuid() }, ct);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using HttpResponseMessage second = await SendAsync(bobHttp, "POST", $"/api/v1/calls/{callId:D}/accept", new { requestId = Guid.NewGuid() }, ct);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("\"code\":\"seat_moved\"", await second.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

        // bob's devices learn the call is active and which request holds his seat (his own hint only).
        CallHint active = await NextCallHintAsync(bobOnLevel5, callId, ct, static h => h.State == CallState.Active && h.OwnState == CallParticipantState.Joined);
        Assert.NotEqual(string.Empty, active.SeatRequestId);
    }

    [RequiresSqlServerFact]
    public async Task A_call_started_while_the_mesh_link_was_down_rings_on_the_other_nodes_client_when_the_link_returns()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(2, "callrepair-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        (Guid alice, Guid bob) = (users[0], users[1]);

        // Three paths can ring bob on node B: the hint over the mesh, B's repair after a link event, and the ring pass of
        // the call jobs, which announces every ringing call to the connections of whichever node claims it (rule (i);
        // correctness does not rest on the mesh). This test pins the repair, so the call jobs' worker does not run here:
        // with it, B's chain could claim a pass during the partition and ring bob without the mesh (it did on the CI
        // runner, 0.87 s after the call began). The re-announce across nodes is the call jobs' tests' to pin.
        await using SeamCluster cluster = await SeamCluster.StartAsync(
            fixture.ConnectionString,
            2,
            services: (_, services) =>
            {
                AddCalls(services, new StandInMediaRooms());
                RemoveCallJobsWorker(services);
                FeatureLevelTestHost.UseFeatureLevel(services, NodeFeatureLevel.M5);
            },
            settings: MediaSettings);
        string aliceToken = await cluster.IssueTokenAsync(alice, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, aliceToken, [bob], ct);
        await using RealtimeTestClient aliceOnA = await cluster.ConnectAsync(0, aliceToken, ct);
        await using RealtimeTestClient bobOnB = await cluster.ConnectAsync(1, await cluster.IssueTokenAsync(bob, ct), ct);
        await LinkedAsync(aliceOnA, bobOnB, conversation, ct);

        // The link goes down; alice rings bob on node A: the hint is published to a mesh without a link to B.
        MeshNode a = Mesh(cluster, 0);
        MeshNode b = Mesh(cluster, 1);
        string aId = NodeId(cluster, 0);
        string bId = NodeId(cluster, 1);
        a.Faults = new MeshFaults();
        b.Faults = new MeshFaults();
        a.Faults.Partition(bId);
        b.Faults.Partition(aId);
        a.DropLink(bId);
        b.DropLink(aId);
        await Task.Delay(TimeSpan.FromSeconds(1), ct);

        // A repair pass of an earlier link event (the cluster's start) that still ran would read the call too: wait for
        // both nodes' passes to end. No new one can start: a pass needs an established link, and the partition refuses one.
        await Repair(cluster, 0).Current.WaitAsync(ct);
        await Repair(cluster, 1).Current.WaitAsync(ct);

        using HttpClient aliceHttp = cluster.Http(0, aliceToken);
        using HttpResponseMessage started = await aliceHttp.PostAsJsonAsync(new Uri($"/api/v1/conversations/{conversation:D}/calls", UriKind.Relative), new { requestId = Guid.NewGuid(), mode = "ring" }, ct);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        using JsonDocument body = JsonDocument.Parse(await started.Content.ReadAsStringAsync(ct));
        Guid callId = body.RootElement.GetProperty("call").GetProperty("id").GetGuid();
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        Assert.DoesNotContain(await SeamCluster.BarrierAsync(bobOnB, ct), static f => f.BodyCase == ServerFrame.BodyOneofCase.CallHint);

        // The link returns: B's repair reads the live calls and rings bob within the exit line's ten seconds.
        DateTime healed = DateTime.UtcNow;
        a.Faults.Heal(bId);
        b.Faults.Heal(aId);
        using var within = CancellationTokenSource.CreateLinkedTokenSource(ct);
        within.CancelAfter(TimeSpan.FromSeconds(10));
        CallHint ring = await NextCallHintAsync(bobOnB, callId, within.Token);
        Assert.Equal(CallParticipantState.Ringing, ring.OwnState);
        Assert.True(ring.RingRemainingMs > 0, $"rang {(DateTime.UtcNow - healed).TotalMilliseconds:0} ms after the heal with no time left");
    }

    [RequiresSqlServerFact]
    public async Task The_routes_take_their_steps_in_the_protocols_order_buckets_included()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(3, "callsteps-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        var rooms = new StandInMediaRooms();

        // One token in each bucket, refilled far slower than the test runs.
        await using SeamCluster cluster = await SeamCluster.StartAsync(
            fixture.ConnectionString,
            1,
            services: (_, services) =>
            {
                AddCalls(services, rooms);
                FeatureLevelTestHost.UseFeatureLevel(services, NodeFeatureLevel.M5);
            },
            settings:
            [
                .. MediaSettings,
                "Yanki:Media:CallStartsPerMinute=0.1",
                "Yanki:Media:CallStartBurst=1",
                "Yanki:Media:CallRequestsPerSecond=0.1",
                "Yanki:Media:CallRequestBurst=1",
            ]);
        string aliceToken = await cluster.IssueTokenAsync(alice, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, aliceToken, [bob, carol], ct);
        using HttpClient aliceHttp = cluster.Http(0, aliceToken);
        using HttpClient bobHttp = cluster.Http(0, await cluster.IssueTokenAsync(bob, ct));
        using HttpClient carolHttp = cluster.Http(0, await cluster.IssueTokenAsync(carol, ct));
        string start = $"/api/v1/conversations/{conversation:D}/calls";

        // No healthy media node: 503 and the start token stays (only a 201 draws): the second try is 503 again, not 429.
        rooms.SetHealthy("media-1", false);
        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage down = await SendAsync(aliceHttp, "POST", start, new { requestId = Guid.NewGuid(), mode = "ring" }, ct);
            Assert.True(down.StatusCode == HttpStatusCode.ServiceUnavailable, $"try {i}: {(int)down.StatusCode}");
        }

        rooms.SetHealthy("media-1", true);
        using HttpResponseMessage created = await SendAsync(aliceHttp, "POST", start, new { requestId = Guid.NewGuid(), mode = "ring" }, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Guid callId = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("call").GetProperty("id").GetGuid();

        // bob starts in the conversation while the call rings him: 200, his accept (the call becomes active, the seat his).
        Guid bobsRequest = Guid.NewGuid();
        using HttpResponseMessage met = await SendAsync(bobHttp, "POST", start, new { requestId = bobsRequest, mode = "ring" }, ct);
        string metText = await met.Content.ReadAsStringAsync(ct);
        Assert.True(met.StatusCode == HttpStatusCode.OK, metText);
        JsonElement metCall = JsonDocument.Parse(metText).RootElement.GetProperty("call");
        Assert.Equal(callId, metCall.GetProperty("id").GetGuid());
        Assert.Equal("CALL_STATE_ACTIVE", metCall.GetProperty("state").GetString());
        Assert.Equal(("CALL_PARTICIPANT_STATE_JOINED", bobsRequest), (metCall.GetProperty("seat").GetProperty("state").GetString(), metCall.GetProperty("seat").GetProperty("requestId").GetGuid()));

        // carol spends her one call token on a decline; cancel and end are not hers: 403 before the bucket, then 429.
        using HttpResponseMessage declined = await SendAsync(carolHttp, "POST", $"/api/v1/calls/{callId:D}/decline", null, ct);
        Assert.Equal(HttpStatusCode.OK, declined.StatusCode);
        foreach (string action in new[] { "cancel", "end" })
        {
            using HttpResponseMessage refused = await SendAsync(carolHttp, "POST", $"/api/v1/calls/{callId:D}/{action}", null, ct);
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{action}: {(int)refused.StatusCode}");
        }

        using HttpResponseMessage limited = await SendAsync(carolHttp, "POST", $"/api/v1/calls/{callId:D}/leave", null, ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    private static void AddCalls(IServiceCollection services, IMediaRooms rooms)
    {
        services.RemoveAll<IMediaRooms>();
        services.AddSingleton(rooms);
        services.AddYankiCalls();
    }

    /// <summary>
    /// Removes the call jobs' worker (the ring and reconciliation chains) as the flows' host does: AddHostedServiceForRole
    /// registers a factory of <c>RoleGatedHostedService&lt;CallJobsWorker&gt;</c>, and its return type names it.
    /// </summary>
    private static void RemoveCallJobsWorker(IServiceCollection services)
    {
        int removed = 0;
        for (int i = services.Count - 1; i >= 0; i--)
        {
            ServiceDescriptor d = services[i];
            if (d.ServiceType == typeof(IHostedService)
                && d.ImplementationFactory?.Method.ReturnType == typeof(RoleGatedHostedService<CallJobsWorker>))
            {
                services.RemoveAt(i);
                removed++;
            }
        }

        Assert.Equal(1, removed);
    }

    private static CallLinkRepair Repair(SeamCluster cluster, int node) => cluster[node].Services.GetRequiredService<CallLinkRepair>();

    private static MeshNode Mesh(SeamCluster cluster, int node) => (MeshNode)cluster[node].Services.GetRequiredService<IClusterBus>();

    private static string NodeId(SeamCluster cluster, int node) => cluster[node].Services.GetRequiredService<INodeInfo>().NodeId;

    private static async Task<System.Net.WebSockets.ClientWebSocket> OpenAsync(SeamCluster cluster, int node, CancellationToken ct)
    {
        var socket = new System.Net.WebSockets.ClientWebSocket();
        await socket.ConnectAsync(new UriBuilder(RoleHost.ClientAddress(cluster[node])) { Scheme = "ws", Path = "/ws" }.Uri, ct);
        return socket;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await http.SendAsync(request, ct);
    }

    /// <summary>The next call hint of <paramref name="callId"/> (matching <paramref name="match"/>), skipping every other frame.</summary>
    private static async Task<CallHint> NextCallHintAsync(RealtimeTestClient client, Guid callId, CancellationToken ct, Func<CallHint, bool>? match = null)
    {
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            if (frame.BodyCase == ServerFrame.BodyOneofCase.CallHint && frame.CallHint.CallId == callId.ToString("D") &&
                frame.CallHint.OwnState != CallParticipantState.Unspecified && (match is null || match(frame.CallHint)))
            {
                return frame.CallHint;
            }
        }
    }

    /// <summary>Sends until a message crosses the mesh on the live path: the link is up.</summary>
    private static async Task LinkedAsync(RealtimeTestClient sender, RealtimeTestClient receiver, Guid conversation, CancellationToken ct)
    {
        while (true)
        {
            Ack probe = await SeamCluster.SendAsync(sender, conversation, "warm-up", ct);
            MessageAppended appended;
            do
            {
                appended = await SeamCluster.NextAppendedAsync(receiver, conversation, ct);
            }
            while (appended.Message.Seq < probe.Seq);

            if (appended.Path == DeliveryPath.Unspecified)
            {
                return;
            }

            await Task.Delay(200, ct);
        }
    }
}
