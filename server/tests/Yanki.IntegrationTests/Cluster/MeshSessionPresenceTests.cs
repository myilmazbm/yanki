using Xunit.Abstractions;
using Yanki.Cluster.V1;
using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Contracts;

namespace Yanki.IntegrationTests.Cluster;

/// <summary>
/// M5 (P22): the sessions in the mesh's <c>NodePresence</c>, between real nodes (real links, mutual TLS on loopback, the
/// real registry) and each node's real presence directory: what the push rule's node answers to "is this session
/// connected to any node" after a session's connections come and go on other nodes, move between them, a delta is lost,
/// a link is down, a node dies, and a reconnect wave passes. The rule's use of the answer is <c>PushAcrossNodesTests</c>.
/// </summary>
public sealed class MeshSessionPresenceTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    [RequiresSqlServerFact]
    public async Task A_session_on_other_nodes_is_connected_until_its_last_connection_anywhere_closes()
    {
        await using var cluster = NewCluster("a", "b", "c");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        MeshTestNode c = await cluster.StartAsync("c");
        await LinkedAsync(a, b, c);
        Guid user = UuidV7.Shared.Next();
        Guid session = UuidV7.Shared.Next();

        // Two connections of one session on b: one session. Closing one leaves it connected (the marker that follows on the
        // same ordered link shows that a has seen the close).
        Guid first = Connect(b, user, session);
        Guid second = Connect(b, user, session);
        await ConnectedAsync(a, session, true);
        Close(b, first, user, session);
        await MarkerAsync(a, b);
        Assert.True(a.Receiver.Directory.IsSessionConnected(session));

        // The client moves from b to c (it opens on c, then b's connection closes): connected throughout.
        Guid onC = Connect(c, user, session);
        await MarkerAsync(a, c);
        Close(b, second, user, session);
        await MarkerAsync(a, b);
        Assert.True(a.Receiver.Directory.IsSessionConnected(session));
        Assert.Equal(PresenceStatus.Online, a.Receiver.Directory.GetStatus(user));

        // Its last connection anywhere closes.
        Close(c, onC, user, session);
        await ConnectedAsync(a, session, false);
        Assert.Equal(PresenceStatus.Offline, a.Receiver.Directory.GetStatus(user));
    }

    [RequiresSqlServerFact]
    public async Task A_lost_delta_and_a_link_that_was_down_are_repaired_by_the_next_snapshot()
    {
        await using var cluster = NewCluster("a", "b");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        await LinkedAsync(a, b);
        Guid user = UuidV7.Shared.Next();
        Guid closed = UuidV7.Shared.Next();
        Guid kept = UuidV7.Shared.Next();
        Guid connection = Connect(b, user, closed);
        Guid keptConnection = Connect(b, user, kept);
        await ConnectedAsync(a, closed, true);
        await ConnectedAsync(a, kept, true);

        // The delta of closed's last disconnection is lost on the wire: the next Heartbeat shows the gap, the link is made
        // again and its snapshot no longer holds the session.
        int dropped = 0;
        b.Faults.DropOutgoing = (peer, frame) =>
            peer == a.NodeId && frame.BodyCase == MeshFrame.BodyOneofCase.Presence && frame.LinkSeq > 0 &&
            Interlocked.CompareExchange(ref dropped, 1, 0) == 0;
        Close(b, connection, user, closed);
        await ConnectedAsync(a, closed, false);
        Assert.Equal(1, Volatile.Read(ref dropped));
        Assert.Contains(a.Receiver.EventsFrom(b.NodeId), static e => e.Kind == ClusterLinkEventKind.Gap);
        Assert.True(a.Receiver.Directory.IsSessionConnected(kept));

        // A partition: nothing is queued for a peer whose link is down, so a keeps b's last lists (kept stays connected,
        // fresh is not yet known) until the link is back and its snapshot replaces them.
        a.Faults.Partition(b.NodeId);
        b.Faults.Partition(a.NodeId);
        a.Mesh.DropLink(b.NodeId);
        Close(b, keptConnection, user, kept);
        Guid fresh = UuidV7.Shared.Next();
        Connect(b, user, fresh);
        await Task.Delay(500);
        Assert.True(a.Receiver.Directory.IsSessionConnected(kept));
        Assert.False(a.Receiver.Directory.IsSessionConnected(fresh));

        a.Faults.Heal(b.NodeId);
        b.Faults.Heal(a.NodeId);
        await ConnectedAsync(a, fresh, true);
        Assert.False(a.Receiver.Directory.IsSessionConnected(kept));
    }

    [RequiresSqlServerFact]
    public async Task A_link_that_comes_up_while_sessions_churn_ends_with_exactly_the_live_sessions()
    {
        await using var cluster = NewCluster("a", "b");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        await LinkedAsync(a, b);
        Guid user = UuidV7.Shared.Next();
        Guid[] sessions = [.. Enumerable.Range(0, MeshNode.SnapshotReads + 1).Select(_ => UuidV7.Shared.Next())];
        Guid[] connections = [.. sessions.Select(s => Connect(b, user, s))];
        foreach (Guid session in sessions)
        {
            await ConnectedAsync(a, session, true);
        }

        // The link is made again, and every read of b's snapshot for it is followed by a session closing on b (a wave): no
        // read stays clear, so the snapshot goes as read, behind the delta of the last close, and would leave that session
        // connected on a. The read b makes again a moment later repairs it.
        int reads = 0;
        b.Faults.AfterSnapshotRead = peer =>
        {
            if (peer != a.NodeId)
            {
                return;
            }

            int i = Interlocked.Increment(ref reads) - 1;
            if (i < MeshNode.SnapshotReads)
            {
                Close(b, connections[i], user, sessions[i]);
            }
        };
        a.Mesh.DropLink(b.NodeId);

        Assert.True(
            await MeshTestCluster.EventuallyAsync(
                () => Volatile.Read(ref reads) > MeshNode.SnapshotReads && a.Receiver.Directory.SessionCounts.Peers == 1, Settle),
            $"a holds {a.Receiver.Directory.SessionCounts.Peers} sessions after {Volatile.Read(ref reads)} reads");
        Assert.All(sessions[..^1], s => Assert.False(a.Receiver.Directory.IsSessionConnected(s)));
        Assert.True(a.Receiver.Directory.IsSessionConnected(sessions[^1]));
    }

    [RequiresSqlServerFact]
    public async Task A_dead_node_takes_its_sessions_and_a_node_of_an_older_build_has_none()
    {
        Guid userOfOld = UuidV7.Shared.Next();
        await using var cluster = NewCluster("a", "b", "c");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");

        // c plays a build before P22: its snapshot and its delta carry users only.
        MeshTestNode c = await cluster.StartAsync("c", onlineUsers: [userOfOld]);
        await LinkedAsync(a, b, c);
        Guid user = UuidV7.Shared.Next();
        Guid session = UuidV7.Shared.Next();
        Connect(b, user, session);
        await ConnectedAsync(a, session, true);

        c.Mesh.PublishPresence(ClusterPresence.Users([user], []));
        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.PresenceOf(c.Incarnation).Contains(user), Settle));
        Assert.Equal(PresenceStatus.Online, a.Receiver.Directory.GetStatus(userOfOld));
        Assert.Equal(1, a.Receiver.Directory.SessionCounts.Peers);

        // b dies without NodeBye: its sessions stay until it is gone from the registry, then go.
        await b.KillAsync();
        await ConnectedAsync(a, session, false, TimeSpan.FromMilliseconds(MeshTestCluster.AliveWindowMs) + Settle);
        Assert.Equal(PresenceStatus.Online, a.Receiver.Directory.GetStatus(user));
        Assert.Equal(0, a.Receiver.Directory.SessionCounts.Peers);
    }

    [RequiresSqlServerFact]
    public async Task A_reconnect_wave_over_two_nodes_leaves_no_session_behind_on_a_third()
    {
        await using var cluster = NewCluster("a", "b", "c");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        MeshTestNode c = await cluster.StartAsync("c");
        await LinkedAsync(a, b, c);
        const int Sessions = 2_000;
        Guid[] users = [.. Enumerable.Range(0, Sessions / 2).Select(_ => UuidV7.Shared.Next())];
        Guid[] sessions = [.. Enumerable.Range(0, Sessions).Select(_ => UuidV7.Shared.Next())];

        // Every session opens on one node, half of them move to the other (open there, then close the first), and some
        // stay. Then everything closes, in any order, from many threads at once.
        var open = new System.Collections.Concurrent.ConcurrentBag<(MeshTestNode Node, Guid Connection, Guid User, Guid Session)>();
        await Parallel.ForAsync(0, Sessions, new ParallelOptions { MaxDegreeOfParallelism = 32 }, (i, _) =>
        {
            (MeshTestNode from, MeshTestNode to) = i % 2 == 0 ? (b, c) : (c, b);
            Guid user = users[i % users.Length];
            Guid connection = Connect(from, user, sessions[i]);
            if (i % 4 < 2)
            {
                open.Add((to, Connect(to, user, sessions[i]), user, sessions[i]));
                Close(from, connection, user, sessions[i]);
            }
            else
            {
                open.Add((from, connection, user, sessions[i]));
            }

            return ValueTask.CompletedTask;
        });
        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.Directory.SessionCounts.Peers == Sessions, Settle),
            $"a holds {a.Receiver.Directory.SessionCounts.Peers} of {Sessions} sessions");

        await Parallel.ForEachAsync(open, new ParallelOptions { MaxDegreeOfParallelism = 32 }, (o, _) =>
        {
            Close(o.Node, o.Connection, o.User, o.Session);
            return ValueTask.CompletedTask;
        });

        Assert.True(await MeshTestCluster.EventuallyAsync(() => a.Receiver.Directory.SessionCounts.Peers == 0, Settle),
            $"a still holds {a.Receiver.Directory.SessionCounts.Peers} sessions");
        Assert.Equal(0, b.Receiver.Directory.SessionCounts.Local);
        Assert.Equal(0, c.Receiver.Directory.SessionCounts.Local);
        Assert.All(users, u => Assert.Equal(PresenceStatus.Offline, a.Receiver.Directory.GetStatus(u)));
    }

    private static Guid Connect(MeshTestNode node, Guid user, Guid session)
    {
        node.Receiver.Directory.LocalConnectionActivated(user, session);
        return UuidV7.Shared.Next();
    }

    private static void Close(MeshTestNode node, Guid connection, Guid user, Guid session) =>
        node.Receiver.Directory.LocalConnectionClosed(connection, user, session);

    private static async Task ConnectedAsync(MeshTestNode node, Guid session, bool connected, TimeSpan? limit = null) =>
        Assert.True(
            await MeshTestCluster.EventuallyAsync(() => node.Receiver.Directory.IsSessionConnected(session) == connected, limit ?? Settle),
            $"{node.Name}: the session never became {(connected ? "connected" : "not connected")}");

    /// <summary>A marker session opened and closed on <paramref name="from"/>: once <paramref name="at"/> saw it go, it saw every earlier delta of that link.</summary>
    private static async Task MarkerAsync(MeshTestNode at, MeshTestNode from)
    {
        Guid user = UuidV7.Shared.Next();
        Guid marker = UuidV7.Shared.Next();
        Guid connection = Connect(from, user, marker);
        await ConnectedAsync(at, marker, true);
        Close(from, connection, user, marker);
        await ConnectedAsync(at, marker, false);
    }

    private MeshTestCluster NewCluster(params string[] names) =>
        new(fixture.Resolve<IClusterNodeRegistry>(), output, names);

    private static async Task LinkedAsync(params MeshTestNode[] nodes)
    {
        foreach (MeshTestNode first in nodes)
        {
            foreach (MeshTestNode second in nodes.Where(n => !ReferenceEquals(n, first)))
            {
                Assert.True(
                    await MeshTestCluster.EventuallyAsync(
                        () => first.Receiver.LinkEvents.Any(e => e.Event.PeerIncarnation == second.Incarnation &&
                            e.Event.Kind is ClusterLinkEventKind.Established or ClusterLinkEventKind.Restored),
                        Settle),
                    $"{first.Name} and {second.Name} never linked");
            }
        }
    }
}
