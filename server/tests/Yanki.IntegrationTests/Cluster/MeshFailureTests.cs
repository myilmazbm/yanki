using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Xunit.Abstractions;
using Yanki.Cluster.V1;
using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.IntegrationTests.Data;
using Yanki.Realtime.Contracts;

namespace Yanki.IntegrationTests.Cluster;

/// <summary>
/// The mesh's failure cases (plan §4 m2-mesh "Doğrulama"), each with real nodes, real mutual TLS on loopback and the
/// real registry: after every link incident each node's receiver ends up with every message the other nodes committed,
/// live or through the catch-up window the mesh raised, and the windows stay bounded (no window grows with the length
/// of an outage, so no node re-reads its history).
/// </summary>
public sealed class MeshFailureTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    /// <summary>Slack for scheduling on a busy machine (eight packages build and test here at once).</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(750);

    [RequiresSqlServerFact]
    public async Task A_lost_link_is_caught_up_and_restored_with_a_window_bounded_by_the_watermark()
    {
        await using var cluster = NewCluster("a", "b");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        await LinkedAsync(a, b);

        using var traffic = new CancellationTokenSource();
        Task sendA = a.SendLoopAsync(2, traffic.Token);
        Task sendB = b.SendLoopAsync(2, traffic.Token);

        // Each side has taken at least two live messages from the other before the drop (the condition, not a time).
        Assert.True(
            await MeshTestCluster.EventuallyAsync(() => LiveFrom(a, b).Length >= 2 && LiveFrom(b, a).Length >= 2, Settle),
            "no live traffic in both directions before the drop");
        var liveBeforeDrop = new Dictionary<string, TruthMessage[]> { [a.Name] = LiveFrom(a, b), [b.Name] = LiveFrom(b, a) };
        a.Mesh.DropLink(b.NodeId);
        await Task.Delay(700);
        await traffic.CancelAsync();
        await Task.WhenAll(sendA, sendB);

        await AssertConvergedAsync([a, b]);
        foreach ((MeshTestNode node, MeshTestNode peer) in new[] { (a, b), (b, a) })
        {
            ClusterLinkEvent[] events = node.Receiver.EventsFrom(peer.NodeId);
            ClusterLinkEvent lost = Assert.Single(events, static e => e.Kind == ClusterLinkEventKind.LostUncontrolled);
            ClusterLinkEvent restored = Assert.Single(events, static e => e.Kind == ClusterLinkEventKind.Restored);

            // The window starts at the watermark minus the margin, and the watermark covers what the link had delivered:
            // frames are read in order and an event moves the watermark right after its delivery, so once the latest
            // message delivered before the drop was seen, the one before it had moved the watermark to at least its own
            // id time. The floor is taken from what arrived, not from the clock at the drop: on a starved run the reader
            // took nothing in the second before the drop, and the product was right to start the window earlier.
            TruthMessage[] live = liveBeforeDrop[node.Name];
            DateTime floor = (live[^2].IdTime - TimeSpan.FromMilliseconds(MeshTestCluster.MarginMs)).UtcDateTime;
            Assert.True(lost.CatchUp!.Value.FromUtc >= floor, $"{node.Name}: window from {lost.CatchUp.Value.FromUtc:O}, floor {floor:O}");
            Assert.Equal(lost.CatchUp, restored.CatchUp);
        }

        // The messages of peer that node took over the live link, in commit order.
        static TruthMessage[] LiveFrom(MeshTestNode node, MeshTestNode peer) =>
            [.. node.Receiver.Truth.Snapshot().Where(m => m.OriginNodeId == peer.NodeId &&
                node.Receiver.Delivered.TryGetValue((m.ConversationId, m.Seq), out string? path) && path == "live")];
    }

    [RequiresSqlServerFact]
    public async Task A_link_seq_gap_triggers_catch_up_and_a_fresh_link()
    {
        await using var cluster = NewCluster("a", "b");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        await LinkedAsync(a, b);

        // Lose exactly one numbered Publish on the wire from a to b, and send nothing after it: the next Heartbeat
        // carries a's last link_seq and reveals the gap without relying on later traffic.
        int dropped = 0;
        a.Faults.DropOutgoing = (peer, frame) =>
            peer == b.NodeId && frame.BodyCase == MeshFrame.BodyOneofCase.Publish && frame.LinkSeq > 0 &&
            Interlocked.CompareExchange(ref dropped, 1, 0) == 0;

        TruthMessage lostMessage = a.Send();

        await AssertConvergedAsync([a, b]);
        Assert.Equal(1, Volatile.Read(ref dropped));
        Assert.Equal("catch_up", b.Receiver.Delivered[(lostMessage.ConversationId, lostMessage.Seq)]);

        // b accepts a's new link and raises Restored once a's first frame on it arrived.
        Assert.True(await MeshTestCluster.EventuallyAsync(
            () => b.Receiver.EventsFrom(a.NodeId).Any(static e => e.Kind == ClusterLinkEventKind.Restored), Settle));
        ClusterLinkEvent[] events = b.Receiver.EventsFrom(a.NodeId);
        Assert.Single(events, static e => e.Kind == ClusterLinkEventKind.Gap);
        Assert.Single(events, static e => e.Kind == ClusterLinkEventKind.Restored);
        Assert.DoesNotContain(events, static e => e.Kind == ClusterLinkEventKind.LostUncontrolled);
    }

    [RequiresSqlServerFact]
    public async Task What_the_dialler_publishes_between_the_two_attaches_reaches_the_acceptor_without_later_traffic()
    {
        await using var cluster = NewCluster("a", "b");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MeshTestNode a = await cluster.StartAsync("a");
        a.Faults.BeforeAttach = async (_, ct) =>
        {
            reached.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        MeshTestNode b = await cluster.StartAsync("b");

        // a read b's NodeHello, so b's link is up; a's is not, so nothing a publishes now is queued for b.
        await reached.Task.WaitAsync(Settle);
        TruthMessage between = a.Send();
        release.TrySetResult();

        await AssertConvergedAsync([b], [a.NodeId]);
        Assert.Equal("catch_up", b.Receiver.Delivered[(between.ConversationId, between.Seq)]);
    }

    [RequiresSqlServerFact]
    public async Task A_partition_that_lasts_is_covered_by_periodic_catch_up_whose_windows_do_not_grow()
    {
        await using var cluster = NewCluster("a", "b", "c");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        MeshTestNode c = await cluster.StartAsync("c");
        await LinkedAsync(a, b);
        await LinkedAsync(a, c);
        await LinkedAsync(b, c);

        using var traffic = new CancellationTokenSource();
        Task[] senders = [a.SendLoopAsync(5, traffic.Token), b.SendLoopAsync(5, traffic.Token), c.SendLoopAsync(5, traffic.Token)];

        a.Faults.Partition(b.NodeId);
        b.Faults.Partition(a.NodeId);
        a.Mesh.DropLink(b.NodeId);
        await Task.Delay(3_000);

        // While the partition lasts, the periodic runs already brought each side what the other wrote, up to about
        // one interval ago: a lasting partition is not repaired only at its end.
        DateTimeOffset healAt = DateTimeOffset.UtcNow;
        DateTimeOffset coveredUntil = healAt - TimeSpan.FromMilliseconds(2 * MeshTestCluster.UnreachableIntervalMs) - Slack;
        Assert.DoesNotContain(b.Receiver.Missing([a.NodeId]), m => m.IdTime < coveredUntil);
        Assert.DoesNotContain(a.Receiver.Missing([b.NodeId]), m => m.IdTime < coveredUntil);

        a.Faults.Heal(b.NodeId);
        b.Faults.Heal(a.NodeId);
        await Task.Delay(1_000);
        await traffic.CancelAsync();
        await Task.WhenAll(senders);

        await AssertConvergedAsync([a, b, c]);
        foreach ((MeshTestNode node, MeshTestNode peer) in new[] { (a, b), (b, a) })
        {
            (DateTimeOffset At, ClusterLinkEvent Event)[] events = node.Receiver.LinkEvents
                .Where(e => e.Event.PeerNodeId == peer.NodeId)
                .ToArray();
            Assert.True(events.Count(static e => e.Event.Kind == ClusterLinkEventKind.Unreachable) >= 3, $"{node.Name}: too few periodic runs");

            // Each periodic window reaches back to the previous run (the loss for the first) and the margin, never to the
            // partition's start. Measured from the previous event, not from the interval: a tick that a stalled process
            // raised late rightly covers the longer gap (on a starved run one came 1.3 s after the one before it, and a
            // bound of interval + margin + slack failed on a window the product was right to widen).
            for (int i = 1; i < events.Length; i++)
            {
                if (events[i].Event.Kind != ClusterLinkEventKind.Unreachable)
                {
                    continue;
                }

                TimeSpan width = events[i].At.UtcDateTime - events[i].Event.CatchUp!.Value.FromUtc;
                TimeSpan sincePrevious = events[i].At - events[i - 1].At;
                Assert.True(
                    width <= sincePrevious + TimeSpan.FromMilliseconds(MeshTestCluster.MarginMs) + Slack,
                    $"{node.Name}: periodic window of {width.TotalMilliseconds} ms, {sincePrevious.TotalMilliseconds} ms after the previous event");
            }
        }

        // The third node never lost a link.
        Assert.DoesNotContain(c.Receiver.LinkEvents, e => (e.Event.PeerNodeId == a.NodeId || e.Event.PeerNodeId == b.NodeId) &&
            e.Event.Kind is not ClusterLinkEventKind.Established);
    }

    [RequiresSqlServerFact]
    public async Task The_same_process_back_after_dropping_out_of_the_registry_is_restored_from_the_drop()
    {
        await using var cluster = NewCluster("a", "b");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        await LinkedAsync(a, b);

        // A host outage longer than the alive window: no link, and b's row out of a's alive list for one refresh.
        a.Faults.Partition(b.NodeId);
        b.Faults.Partition(a.NodeId);
        DateTimeOffset dropAt = DateTimeOffset.UtcNow;
        a.Mesh.DropLink(b.NodeId);
        IReadOnlyList<ClusterNodeInfo> alive = await cluster.Registry.ListAliveAsync(TimeSpan.FromMilliseconds(MeshTestCluster.AliveWindowMs), default);
        a.Mesh.UpdateMembership([.. alive.Where(n => n.NodeId != b.NodeId)]);
        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.Gone.Contains(b.Incarnation), Settle));
        b.Send();
        a.Faults.Heal(b.NodeId);
        b.Faults.Heal(a.NodeId);

        // Back with the same incarnation: Restored from the drop's bound, not Established from the process start.
        Assert.True(await MeshTestCluster.EventuallyAsync(
            () => a.Receiver.EventsFrom(b.NodeId).Any(static e => e.Kind == ClusterLinkEventKind.Restored), Settle));
        await AssertConvergedAsync([a, b]);
        ClusterLinkEvent[] events = a.Receiver.EventsFrom(b.NodeId);
        Assert.Single(events, static e => e.Kind == ClusterLinkEventKind.Established);
        ClusterLinkEvent restored = Assert.Single(events, static e => e.Kind == ClusterLinkEventKind.Restored);
        DateTime floor = (dropAt - TimeSpan.FromMilliseconds(MeshTestCluster.MarginMs + MeshTestCluster.HeartbeatMs) - Slack).UtcDateTime;
        Assert.True(restored.CatchUp!.Value.FromUtc >= floor, $"window from {restored.CatchUp.Value.FromUtc:O}, drop at {dropAt:O}");
    }

    [RequiresSqlServerFact]
    public async Task A_slow_peer_loses_its_link_without_blocking_the_publisher_and_catches_up()
    {
        await using var cluster = NewCluster("a", "b");
        MeshTestNode a = await cluster.StartAsync("a", configure: static s => s["Yanki:Cluster:PeerQueueCapacity"] = "64");
        MeshTestNode b = await cluster.StartAsync("b");
        await LinkedAsync(a, b);

        // b stops reading what a sends: the HTTP/2 windows fill, then a's queue.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Faults.BeforeReceive = (peer, ct) => peer == a.NodeId ? gate.Task.WaitAsync(ct) : Task.CompletedTask;
        await Task.Delay(100);

        const int Sends = 5_000;
        var publishMs = new double[Sends];
        var stopwatch = new Stopwatch();
        var loop = Stopwatch.StartNew();
        for (int i = 0; i < Sends; i++)
        {
            stopwatch.Restart();
            a.Send();
            publishMs[i] = stopwatch.Elapsed.TotalMilliseconds;
        }

        double loopMs = loop.Elapsed.TotalMilliseconds;
        Array.Sort(publishMs);
        double p99Ms = publishMs[(Sends * 99 / 100) - 1];
        double slowestPublishMs = publishMs[^1];
        output.WriteLine($"5,000 sends: loop {loopMs:F1} ms, p99 {p99Ms:F3} ms, slowest {slowestPublishMs:F3} ms");

        Assert.True(
            await MeshTestCluster.EventuallyAsync(
                () => a.Receiver.EventsFrom(b.NodeId).Any(static e => e.Kind == ClusterLinkEventKind.LostUncontrolled),
                Settle),
            "a never dropped the link to the slow peer");
        gate.TrySetResult();
        b.Faults.BeforeReceive = null;

        await AssertConvergedAsync([a, b]);
        // A publisher that waited for the slow peer would wait for the gate, which opens only after the loop, so the
        // loop would not end; one that waited even a millisecond per send once the 64-entry queue is full would
        // miss the loop's bound. One scheduler or collector pause on a shared runner moves the maximum, not the p99.
        Assert.True(loopMs < 2_500, $"5,000 sends took {loopMs} ms (p99 {p99Ms} ms, slowest {slowestPublishMs} ms)");
        Assert.True(p99Ms < 50, $"the p99 Publish took {p99Ms} ms (slowest {slowestPublishMs} ms)");

        // The link comes back after the catch-up of the loss may already have converged both nodes, and the
        // acceptor raises Restored only once the dialler's first frame arrives (or the link ends).
        Assert.True(
            await MeshTestCluster.EventuallyAsync(
                () => b.Receiver.EventsFrom(a.NodeId).Any(static e => e.Kind == ClusterLinkEventKind.Restored),
                Settle),
            "the link to the slow peer never came back as Restored");
    }

    [RequiresSqlServerFact]
    public async Task NodeBye_triggers_no_catch_up_while_a_killed_node_is_caught_up_and_its_presence_removed()
    {
        Guid userOfB = Guid.NewGuid();
        Guid userOfC = Guid.NewGuid();
        Guid laterUserOfC = Guid.NewGuid();
        await using var cluster = NewCluster("a", "b", "c");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b", onlineUsers: [userOfB]);
        MeshTestNode c = await cluster.StartAsync("c", onlineUsers: [userOfC], drain: TimeSpan.FromMilliseconds(1_500));
        await LinkedAsync(a, b);
        await LinkedAsync(a, c);
        await LinkedAsync(b, c);

        // Presence: the snapshot after the handshake, then a delta.
        c.Mesh.PublishPresence(ClusterPresence.Users([laterUserOfC], []));
        Assert.True(await MeshTestCluster.EventuallyAsync(
            () => a.Receiver.PresenceOf(c.Incarnation).Order().SequenceEqual(new[] { userOfC, laterUserOfC }.Order()), Settle));
        Assert.Equal([userOfB], a.Receiver.PresenceOf(b.Incarnation));

        // Controlled leave, stopped like a service (ApplicationStopping before the drain): what c's clients still send
        // during the drain reaches a live.
        for (int i = 0; i < 50; i++)
        {
            c.Send();
        }

        Task stopping = c.StopAsServiceAsync();
        Assert.True(await MeshTestCluster.EventuallyAsync(() => c.IsDraining, Settle), "c never drained");
        for (int i = 0; i < 50; i++)
        {
            c.Send();
        }

        await stopping;
        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.Gone.Contains(c.Incarnation), TimeSpan.FromSeconds(2)));
        Assert.All(
            cluster.Truth.Snapshot().Where(m => m.OriginNodeId == c.NodeId),
            m => Assert.Equal("live", a.Receiver.Delivered.GetValueOrDefault((m.ConversationId, m.Seq))));
        Assert.Empty(a.Receiver.PresenceOf(c.Incarnation));

        // Process death, right after a burst.
        for (int i = 0; i < 50; i++)
        {
            b.Send();
        }

        await b.KillAsync();
        Assert.True(await MeshTestCluster.EventuallyAsync(
            () => a.Receiver.Gone.Contains(b.Incarnation),
            TimeSpan.FromMilliseconds(MeshTestCluster.AliveWindowMs) + Settle));
        Assert.Empty(a.Receiver.PresenceOf(b.Incarnation));

        await AssertConvergedAsync([a], [b.NodeId, c.NodeId]);
        ClusterLinkEvent[] fromC = a.Receiver.EventsFrom(c.NodeId);
        Assert.Contains(fromC, static e => e.Kind == ClusterLinkEventKind.ClosedGracefully);
        Assert.All(fromC, static e => Assert.True(
            e.Kind is ClusterLinkEventKind.Established or ClusterLinkEventKind.ClosedGracefully, $"after NodeBye: {e.Kind}"));
        Assert.Contains(a.Receiver.EventsFrom(b.NodeId), static e => e.Kind == ClusterLinkEventKind.LostUncontrolled);
    }

    [RequiresSqlServerFact]
    public async Task A_write_that_fails_because_the_leaving_peer_ended_the_call_leaves_its_NodeBye_controlled()
    {
        await using var cluster = NewCluster("a", "c");

        // a dials c. a's reads of c are held below, so its link timeout is out of the way.
        MeshTestNode a = await cluster.StartAsync("a", configure: static s => s["Yanki:Cluster:LinkTimeoutMs"] = "20000");
        MeshTestNode c = await cluster.StartAsync("c");
        await LinkedAsync(a, c);

        // c's mesh leaves while a is not reading c: c's NodeBye and the clean end of its side wait in a's buffers, and
        // the call is over. Then a writes to c, and the write fails before a's reader got to the end of the stream (the
        // moment the runner hit on 2026-12-14 by chance, made certain here). Only the mesh leaves, not c's web server:
        // a host that stops closes its connections right after the leave, and a stream whose connection closed is
        // unreadable to a's HTTP/2 client, write or no write. The runner's write failed before that (RpcException
        // Cancelled: the call was over, the connection still open), which is the moment made certain here. A reader
        // that has not read c's end by the time c's web server closes the connection still ends the link as Transport,
        // with or without this change; that window is not closed here.
        // The hold ends only once the write has failed, so the test cannot pass without the race having happened.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Faults.BeforeReceive = (peer, ct) => peer == c.NodeId ? held.Task.WaitAsync(ct) : Task.CompletedTask;
        a.Faults.AfterWriteFailed = peer =>
        {
            if (peer == c.NodeId)
            {
                writeFailed.TrySetResult();
            }
        };
        await c.Mesh.LeaveAsync(TimeSpan.FromSeconds(5));
        a.Send();
        Assert.True(await MeshTestCluster.EventuallyAsync(() => writeFailed.Task.IsCompleted, Settle), "a's write to c never failed");
        held.TrySetResult();

        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.Gone.Contains(c.Incarnation), Settle), "c never went");
        ClusterLinkEvent[] fromC = a.Receiver.EventsFrom(c.NodeId);
        Assert.Contains(fromC, static e => e.Kind == ClusterLinkEventKind.ClosedGracefully);
        Assert.All(fromC, static e => Assert.True(
            e.Kind is ClusterLinkEventKind.Established or ClusterLinkEventKind.ClosedGracefully, $"after NodeBye: {e.Kind}"));
    }

    [RequiresSqlServerFact]
    public async Task A_reader_late_by_less_than_the_leave_grace_sees_a_stopping_node_leave_gracefully()
    {
        // a dials c; c stops like a service. a's reads of c are held until 100 ms after c's mesh left: c's NodeBye and
        // the clean end of its side wait in a's buffers while c's host goes on stopping. c keeps its web server up for
        // the leave grace (500 ms), so a reads the end and the leave is controlled. Without the grace c's web server
        // closed the connection about 15 ms after the leave and the buffered end was unreadable (a transport loss).
        ClusterLinkEvent[] fromC = await StopWithReaderHeldAsync(releaseAfterLeave: TimeSpan.FromMilliseconds(100));

        Assert.Contains(fromC, static e => e.Kind == ClusterLinkEventKind.ClosedGracefully);
        Assert.All(fromC, static e => Assert.True(
            e.Kind is ClusterLinkEventKind.Established or ClusterLinkEventKind.ClosedGracefully, $"after NodeBye: {e.Kind}"));
    }

    [RequiresSqlServerFact]
    public async Task A_reader_late_past_the_stopped_web_server_loses_a_leaving_node_uncontrolled_and_catches_up()
    {
        // The other half: the grace narrows the window, it does not close it. a's reads of c are held until c's host
        // has stopped completely (its web server closed the connection): c's end is unreadable, and a ends the link as
        // a transport loss with a catch-up. Nothing is lost; a costs one catch-up it did not owe. Closing this needs
        // the dialler to half-close its side (a wire change, M7's watch list).
        ClusterLinkEvent[] fromC = await StopWithReaderHeldAsync(releaseAfterLeave: null);

        ClusterLinkEvent lost = Assert.Single(fromC, static e => e.Kind == ClusterLinkEventKind.LostUncontrolled);
        Assert.NotNull(lost.CatchUp);
        Assert.DoesNotContain(fromC, static e => e.Kind == ClusterLinkEventKind.ClosedGracefully);
    }

    [RequiresSqlServerFact]
    public async Task A_new_incarnation_is_caught_up_from_its_start_and_replaces_the_old_one()
    {
        await using var cluster = NewCluster("a", "b");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        await LinkedAsync(a, b);
        string oldIncarnation = b.Incarnation;
        int port = b.Port;

        await b.KillAsync();
        MeshTestNode b2 = await cluster.StartAsync("b", port);

        // The new process serves clients before its first link: what it writes then reaches a only by catch-up.
        for (int i = 0; i < 30; i++)
        {
            b2.Send();
        }

        await LinkedAsync(a, b2);
        for (int i = 0; i < 30; i++)
        {
            a.Send();
            b2.Send();
        }

        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.Gone.Contains(oldIncarnation), Settle));
        await AssertConvergedAsync([a], [b2.NodeId]);
        Assert.True(await MeshTestCluster.EventuallyAsync(() => b2.Receiver.Missing([a.NodeId], b2.StartedAt).Length == 0, Settle));
        ClusterLinkEvent established = Assert.Single(
            a.Receiver.EventsFrom(b2.NodeId), e => e.Kind == ClusterLinkEventKind.Established && e.PeerIncarnation == b2.Incarnation);
        Assert.True(
            established.CatchUp!.Value.FromUtc >= UuidV7.TimeOf(Guid.Parse(b2.Incarnation)).UtcDateTime - TimeSpan.FromMilliseconds(MeshTestCluster.MarginMs) - TimeSpan.FromMilliseconds(1),
            "the window of a new incarnation starts at its incarnation time minus the margin");
    }

    [RequiresSqlServerFact]
    public async Task A_peer_whose_certificate_is_not_on_the_allow_list_can_publish_nothing()
    {
        await using var cluster = NewCluster("a");
        MeshTestNode a = await cluster.StartAsync("a", clientCertificateMode: ClientCertificateMode.AllowCertificate);

        // A dialer with a well-formed certificate that is not on a's list, and one with no certificate at all.
        using var rogueCertificate = MeshTestCluster.CreateCertificate("rogue");
        foreach (bool presentCertificate in new[] { true, false })
        {
            var handler = new SocketsHttpHandler();
            string expected = cluster.CertificateOf(a.NodeId).Thumbprint;
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is X509Certificate2 presented && presented.Thumbprint == expected;
            if (presentCertificate)
            {
                handler.SslOptions.ClientCertificates = [rogueCertificate];
            }

            using var channel = GrpcChannel.ForAddress($"https://127.0.0.1:{a.Port}", new GrpcChannelOptions { HttpHandler = handler });
            using var call = new MeshService.MeshServiceClient(channel).Stream();
            try
            {
                // The direction rule would refuse "0-rogue" too, but nothing is read before the identity check.
                await call.RequestStream.WriteAsync(new MeshFrame
                {
                    Hello = new NodeHello
                    {
                        NodeId = "0-rogue",
                        Version = "0.1.0",
                        Role = "api",
                        ClusterId = "mesh-tests",
                        MeshVersion = 1,
                        Incarnation = UuidV7.Shared.Next().ToString("D"),
                    },
                });
                await call.RequestStream.WriteAsync(new MeshFrame
                {
                    LinkSeq = 1,
                    Publish = new Publish
                    {
                        EventId = UuidV7.Shared.Next().ToString("D"),
                        Kind = EventKind.MessageAppended,
                        ConversationId = Guid.NewGuid().ToString("D"),
                        Seq = 1,
                    },
                });
            }
            catch (Exception ex) when (ex is RpcException or InvalidOperationException or IOException)
            {
                // The call may already be over when the frames are written.
            }

            RpcException refused = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext());
            Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
        }

        await Task.Delay(300);
        Assert.Empty(a.Receiver.Delivered);
        Assert.DoesNotContain(a.Receiver.LinkEvents, static e => e.Event.PeerNodeId == "0-rogue");
    }

    private MeshTestCluster NewCluster(params string[] names) =>
        new(fixture.Resolve<IClusterNodeRegistry>(), output, names);

    /// <summary>
    /// a dials c, c stops like a service (drain, leave, the rest of the host's stop) while a's reads of c are held:
    /// released <paramref name="releaseAfterLeave"/> after c's leave ended, or, when null, once c's host has stopped.
    /// Returns a's link events for c once c has gone.
    /// </summary>
    private async Task<ClusterLinkEvent[]> StopWithReaderHeldAsync(TimeSpan? releaseAfterLeave)
    {
        await using var cluster = NewCluster("a", "c");

        // a's reads of c are held below, so its link timeout is out of the way.
        MeshTestNode a = await cluster.StartAsync("a", configure: static s => s["Yanki:Cluster:LinkTimeoutMs"] = "20000");
        MeshTestNode c = await cluster.StartAsync("c", drain: TimeSpan.FromMilliseconds(200));
        await LinkedAsync(a, c);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.Faults.BeforeReceive = (peer, ct) => peer == c.NodeId ? held.Task.WaitAsync(ct) : Task.CompletedTask;
        c.Faults.AfterLeave = () => left.TrySetResult();

        Task stopping = c.StopAsServiceAsync();
        if (releaseAfterLeave is { } delay)
        {
            await left.Task.WaitAsync(Settle);
            await Task.Delay(delay);
            held.TrySetResult();
            await stopping;
        }
        else
        {
            await stopping;
            Assert.True(left.Task.IsCompleted, "c's mesh never left");
            held.TrySetResult();
        }

        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.Gone.Contains(c.Incarnation), Settle), "c never went");
        return a.Receiver.EventsFrom(c.NodeId);
    }

    private static async Task LinkedAsync(MeshTestNode first, MeshTestNode second)
    {
        bool linked = await MeshTestCluster.EventuallyAsync(
            () => Linked(first, second) && Linked(second, first),
            Settle);
        Assert.True(linked, $"{first.Name} and {second.Name} never linked");

        static bool Linked(MeshTestNode node, MeshTestNode peer) =>
            node.Receiver.LinkEvents.Any(e => e.Event.PeerIncarnation == peer.Incarnation &&
                e.Event.Kind is ClusterLinkEventKind.Established or ClusterLinkEventKind.Restored);
    }

    /// <summary>Every node in <paramref name="nodes"/> ends up with every message the other origins committed.</summary>
    private static async Task AssertConvergedAsync(MeshTestNode[] nodes, string[]? otherOrigins = null)
    {
        foreach (MeshTestNode node in nodes)
        {
            string[] origins = [.. nodes.Select(static n => n.NodeId), .. otherOrigins ?? []];
            bool converged = await MeshTestCluster.EventuallyAsync(() => node.Receiver.Missing(origins).Length == 0, Settle);
            TruthMessage[] missing = node.Receiver.Missing(origins);
            Assert.True(converged, $"{node.Name} is missing {missing.Length} messages, first {missing.FirstOrDefault()}");
        }
    }
}
