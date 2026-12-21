using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Yanki.Core.Hosting;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Integration;
using Yanki.Protocol.V1;
using Yanki.Realtime.Cluster;
using Yanki.Server.CallJobs;
using Xunit.Abstractions;
using Yanki.Testing.Realtime;
using static Yanki.IntegrationTests.Calls.CallNodeTests;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// m5-ring-own-node (P70; §1.3 line 4 d; docs/protocol.md "Arama ipucu (T1)", the server's rule (i)): with the mesh link
/// between two api nodes cut and kept cut, every node rings its own connections from SQL. A callee on the other node rings
/// within a pass, a cancel stops that ring within a pass, and an accept on one node stops the person's device on the other
/// while the group's other members ring on. Real composition roots (<see cref="SeamCluster"/>), the system clock.
/// </summary>
public sealed class CallRingOwnNodeTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(120);

    /// <summary>Exit line 4 (d): the callee rings within ten seconds.</summary>
    private static readonly TimeSpan RingBound = TimeSpan.FromSeconds(10);

    /// <summary>A stop: one pass of the announcer (3 s) and the pass's own time, with room for a slow runner.</summary>
    private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(6);

    [RequiresSqlServerFact]
    public async Task With_the_link_down_the_callee_on_the_other_node_rings_and_a_cancel_stops_it_within_a_pass()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(2, "ringown-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        (Guid alice, Guid bob) = (users[0], users[1]);
        await using SeamCluster cluster = await StartAsync();
        string aliceToken = await cluster.IssueTokenAsync(alice, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, aliceToken, [bob], ct);
        await using RealtimeTestClient aliceOnA = await cluster.ConnectAsync(0, aliceToken, ct);
        await using RealtimeTestClient bobOnB = await cluster.ConnectAsync(1, await cluster.IssueTokenAsync(bob, ct), ct);
        await LinkedAsync(aliceOnA, bobOnB, conversation, ct);
        await CutAsync(cluster, ct);

        // alice rings bob on node A: the write's hint goes to a mesh without a link to B; B's own pass rings bob.
        using HttpClient aliceHttp = cluster.Http(0, aliceToken);
        long started = Stopwatch.GetTimestamp();
        Guid callId = await StartCallAsync(aliceHttp, conversation, ct);
        CallHint ring = await WithinAsync(RingBound, t => NextCallHintAsync(bobOnB, callId, t), ct);
        Assert.Equal(CallParticipantState.Ringing, ring.OwnState);
        Assert.True(ring.RingRemainingMs > 0, $"rang {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms after the start with no time left");

        output.WriteLine($"rang {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms after the start");

        // alice cancels on A: B's pass finds bob's row no longer ringing and tells his device the call ended.
        long cancelling = Stopwatch.GetTimestamp();
        using HttpResponseMessage cancelled = await aliceHttp.PostAsync(new Uri($"/api/v1/calls/{callId:D}/cancel", UriKind.Relative), null, ct);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        CallHint stop = await WithinAsync(StopBound, t => NextCallHintAsync(bobOnB, callId, t, static h => h.State == CallState.Ended), ct);
        Assert.Equal(CallOutcome.Cancelled, stop.Outcome);
        output.WriteLine($"stopped {Stopwatch.GetElapsedTime(cancelling).TotalMilliseconds:0} ms after the cancel was sent");
    }

    [RequiresSqlServerFact]
    public async Task With_the_link_down_an_accept_on_one_node_stops_the_persons_device_on_the_other_and_the_group_rings_on()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(3, "ringown-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        await using SeamCluster cluster = await StartAsync();
        string aliceToken = await cluster.IssueTokenAsync(alice, ct);
        string bobToken = await cluster.IssueTokenAsync(bob, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, aliceToken, [bob, carol], ct);
        await using RealtimeTestClient aliceOnA = await cluster.ConnectAsync(0, aliceToken, ct);
        await using RealtimeTestClient bobOnB = await cluster.ConnectAsync(1, bobToken, ct);
        await using RealtimeTestClient carolOnB = await cluster.ConnectAsync(1, await cluster.IssueTokenAsync(carol, ct), ct);
        await LinkedAsync(aliceOnA, bobOnB, conversation, ct);
        await CutAsync(cluster, ct);

        // A group call from node A rings bob's and carol's devices on node B.
        using HttpClient aliceHttp = cluster.Http(0, aliceToken);
        Guid callId = await StartCallAsync(aliceHttp, conversation, ct);
        Assert.Equal(CallParticipantState.Ringing, (await WithinAsync(RingBound, t => NextCallHintAsync(bobOnB, callId, t), ct)).OwnState);
        Assert.Equal(CallParticipantState.Ringing, (await WithinAsync(RingBound, t => NextCallHintAsync(carolOnB, callId, t), ct)).OwnState);

        // bob answers on another device, through node A: his device on B is told his seat is that request's.
        using HttpClient bobHttp = cluster.Http(0, bobToken);
        Guid request = Guid.NewGuid();
        long accepting = Stopwatch.GetTimestamp();
        using HttpResponseMessage accepted = await bobHttp.PostAsJsonAsync(new Uri($"/api/v1/calls/{callId:D}/accept", UriKind.Relative), new { requestId = request }, ct);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        CallHint seat = await WithinAsync(StopBound, t => NextCallHintAsync(bobOnB, callId, t, static h => h.OwnState == CallParticipantState.Joined), ct);
        Assert.Equal((CallState.Active, request.ToString("D")), (seat.State, seat.SeatRequestId));
        output.WriteLine($"the other device stopped {Stopwatch.GetElapsedTime(accepting).TotalMilliseconds:0} ms after the accept was sent");

        // carol rings on: her next announcement says the call is active and her own row still rings.
        CallHint carols = await WithinAsync(StopBound, t => NextCallHintAsync(carolOnB, callId, t, static h => h.State == CallState.Active), ct);
        Assert.Equal(CallParticipantState.Ringing, carols.OwnState);
        Assert.True(carols.RingRemainingMs > 0);
    }

    private async Task<SeamCluster> StartAsync() =>
        await SeamCluster.StartAsync(
            fixture.ConnectionString,
            2,
            services: static (_, services) =>
            {
                AddCalls(services, new StandInMediaRooms());
                services.AddYankiCallJobs();
                FeatureLevelTestHost.UseFeatureLevel(services, NodeFeatureLevel.M5);
            },
            settings: MediaSettings);

    /// <summary>Cuts the link both ways and keeps it cut (the partition refuses a new link).</summary>
    private static async Task CutAsync(SeamCluster cluster, CancellationToken ct)
    {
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
    }

    private static async Task<Guid> StartCallAsync(HttpClient http, Guid conversation, CancellationToken ct)
    {
        using HttpResponseMessage started = await http.PostAsJsonAsync(new Uri($"/api/v1/conversations/{conversation:D}/calls", UriKind.Relative), new { requestId = Guid.NewGuid(), mode = "ring" }, ct);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        using JsonDocument body = JsonDocument.Parse(await started.Content.ReadAsStringAsync(ct));
        return body.RootElement.GetProperty("call").GetProperty("id").GetGuid();
    }

    private static async Task<T> WithinAsync<T>(TimeSpan bound, Func<CancellationToken, Task<T>> wait, CancellationToken ct)
    {
        using var within = CancellationTokenSource.CreateLinkedTokenSource(ct);
        within.CancelAfter(bound);
        return await wait(within.Token);
    }
}
