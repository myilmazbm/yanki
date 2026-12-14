using Yanki.Core.Ids;
using Yanki.Protocol.V1;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>
/// M5 (P22): the presence directory's sessions, which the push rule asks about ("is this session connected to any node").
/// Locally a session counts while any of its connections is live and is published once on its first connection and once
/// on its last disconnection, in the user's delta when both change; a peer's sessions are kept per incarnation exactly
/// as its users are; a peer that sends none (an older build) has no connected session. The mesh's links, gaps and node
/// deaths are the integration suite's (<c>MeshSessionPresenceTests</c>).
/// </summary>
public sealed class PresenceSessionTests
{
    [Fact]
    public async Task A_session_is_connected_from_its_first_live_connection_to_its_last_and_each_event_is_one_delta()
    {
        await using var kit = new DeliveryTestKit();
        Guid user = UuidV7.Shared.Next();
        Guid session = UuidV7.Shared.Next();

        ClientConnection first = kit.ConnectLive(user, sessionId: session);
        ClientConnection second = kit.ConnectLive(user, sessionId: session);
        Assert.True(kit.Presence.IsSessionConnected(session));

        kit.Delivery.OnConnectionClosed(first);
        Assert.True(kit.Presence.IsSessionConnected(session));
        kit.Delivery.OnConnectionClosed(second);
        Assert.False(kit.Presence.IsSessionConnected(session));

        // The user's transition and the session's travel together; the second connection and the first close send nothing.
        ClusterPresence[] deltas = [.. kit.Bus.Deltas];
        Assert.Equal(2, deltas.Length);
        Assert.Equal([user], deltas[0].OnlineUserIds);
        Assert.Equal([session], deltas[0].ConnectedSessionIds);
        Assert.Equal([user], deltas[1].OfflineUserIds);
        Assert.Equal([session], deltas[1].DisconnectedSessionIds);
        Assert.Equal((0, 0), kit.Presence.SessionCounts);
    }

    [Fact]
    public async Task A_second_session_of_an_online_user_is_a_delta_of_its_own_without_a_user_transition()
    {
        await using var kit = new DeliveryTestKit();
        Guid user = UuidV7.Shared.Next();
        kit.ConnectLive(user);
        Guid tablet = UuidV7.Shared.Next();

        ClientConnection connection = kit.ConnectLive(user, sessionId: tablet);
        kit.Delivery.OnConnectionClosed(connection);

        ClusterPresence[] deltas = [.. kit.Bus.Deltas.Skip(1)];
        Assert.Equal(2, deltas.Length);
        Assert.Empty(deltas[0].OnlineUserIds);
        Assert.Equal([tablet], deltas[0].ConnectedSessionIds);
        Assert.Empty(deltas[1].OfflineUserIds);
        Assert.Equal([tablet], deltas[1].DisconnectedSessionIds);
        Assert.Equal(PresenceStatus.Online, kit.Presence.GetStatus(user));
    }

    [Fact]
    public async Task A_peers_sessions_follow_its_snapshot_and_deltas_and_go_with_it()
    {
        await using var kit = new DeliveryTestKit();
        Guid user = UuidV7.Shared.Next();
        Guid tab = UuidV7.Shared.Next();
        Guid phone = UuidV7.Shared.Next();

        // A delta before any snapshot of that incarnation is older than the snapshot that follows: dropped.
        kit.Presence.OnPeerPresence("peer-1", snapshot: false, new ClusterPresence([user], [], [tab], []));
        Assert.False(kit.Presence.IsSessionConnected(tab));
        Assert.Equal(PresenceStatus.Offline, kit.Presence.GetStatus(user));

        kit.Presence.OnPeerPresence("peer-1", snapshot: true, new ClusterPresence([user], [], [tab], []));
        kit.Presence.OnPeerPresence("peer-1", snapshot: false, new ClusterPresence([], [], [phone], []));
        Assert.True(kit.Presence.IsSessionConnected(tab) && kit.Presence.IsSessionConnected(phone));

        // A session connected to two nodes stays connected until the last of them says so.
        kit.Presence.OnPeerPresence("peer-2", snapshot: true, new ClusterPresence([user], [], [tab], []));
        kit.Presence.OnPeerPresence("peer-1", snapshot: false, new ClusterPresence([], [], [], [tab]));
        Assert.True(kit.Presence.IsSessionConnected(tab));
        kit.Presence.OnPeerPresence("peer-2", snapshot: true, new ClusterPresence([], [], [], []));
        Assert.False(kit.Presence.IsSessionConnected(tab));

        // The incarnation is gone; a late delta of its ended link cannot bring it back.
        kit.Presence.OnPeerGone("peer-1");
        kit.Presence.OnPeerPresence("peer-1", snapshot: false, new ClusterPresence([user], [], [phone], []));
        Assert.False(kit.Presence.IsSessionConnected(phone));
        Assert.Equal(PresenceStatus.Offline, kit.Presence.GetStatus(user));
        Assert.Equal((0, 0), kit.Presence.SessionCounts);
    }

    [Fact]
    public async Task A_peer_of_an_older_build_has_users_online_and_no_connected_session()
    {
        await using var kit = new DeliveryTestKit();
        Guid user = UuidV7.Shared.Next();
        Guid session = UuidV7.Shared.Next();

        // What a build before P22 puts on the wire: the user lists only. It parses with empty session lists.
        var old = new Yanki.Cluster.V1.NodePresence { Snapshot = true, OnlineUserIds = { user.ToString("D") } };
        var read = Yanki.Cluster.V1.NodePresence.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(old));
        Assert.True(MeshNode.TryParseSessionIds(read.ConnectedSessionIds, out Guid[] connected));
        kit.Presence.OnPeerPresence("old-peer", read.Snapshot, ClusterPresence.Users([user], []) with { ConnectedSessionIds = connected });

        Assert.Equal(PresenceStatus.Online, kit.Presence.GetStatus(user));
        Assert.False(kit.Presence.IsSessionConnected(session));
    }

    [Fact]
    public void Sessions_travel_as_sixteen_bytes_in_network_order_and_another_length_is_refused()
    {
        Guid session = UuidV7.Shared.Next();
        Yanki.Cluster.V1.NodePresence frame = MeshNode.PresenceFrame(snapshot: false, new ClusterPresence([], [], [session], []));

        Assert.Equal(session.ToByteArray(bigEndian: true), frame.ConnectedSessionIds[0].ToByteArray());
        Assert.True(MeshNode.TryParseSessionIds(frame.ConnectedSessionIds, out Guid[] parsed));
        Assert.Equal([session], parsed);

        frame.DisconnectedSessionIds.Add(Google.Protobuf.ByteString.CopyFromUtf8(session.ToString("D")));
        Assert.False(MeshNode.TryParseSessionIds(frame.DisconnectedSessionIds, out _));
    }

    [Fact]
    public async Task A_reconnect_wave_leaves_no_session_behind()
    {
        await using var kit = new DeliveryTestKit();
        const int Sessions = 400;
        Guid[] users = [.. Enumerable.Range(0, Sessions / 4).Select(_ => UuidV7.Shared.Next())];
        Guid[] sessions = [.. Enumerable.Range(0, Sessions).Select(_ => UuidV7.Shared.Next())];

        // Every session opens two connections and closes them in a random order, from many threads at once, while a peer
        // keeps sending snapshots and deltas for the same sessions (a session that also sits on another node).
        Task peer = Task.Run(() =>
        {
            for (int round = 0; round < 50; round++)
            {
                kit.Presence.OnPeerPresence("peer-1", snapshot: true, new ClusterPresence([], [], [.. sessions.Take(round * 8)], []));
                kit.Presence.OnPeerPresence("peer-1", snapshot: false, new ClusterPresence([], [], [], [.. sessions.Take(round * 4)]));
            }
        });
        await Parallel.ForAsync(0, Sessions, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) =>
        {
            Guid user = users[i % users.Length];
            ClientConnection a = kit.ConnectLive(user, sessionId: sessions[i]);
            ClientConnection b = kit.ConnectLive(user, sessionId: sessions[i]);
            await Task.Yield();
            kit.Delivery.OnConnectionClosed(Random.Shared.Next(2) == 0 ? a : b);
            kit.Delivery.OnConnectionClosed(Random.Shared.Next(2) == 0 ? b : a);
            kit.Delivery.OnConnectionClosed(a);
            kit.Delivery.OnConnectionClosed(b);
        });
        await peer;
        kit.Presence.OnPeerGone("peer-1");

        Assert.Equal((0, 0), kit.Presence.SessionCounts);
        Assert.All(sessions, s => Assert.False(kit.Presence.IsSessionConnected(s)));
        Assert.All(users, u => Assert.Equal(PresenceStatus.Offline, kit.Presence.GetStatus(u)));

        // What the mesh was told balances per session: one connected, then one disconnected.
        foreach (Guid session in sessions)
        {
            string[] told = [.. kit.Bus.Deltas
                .Where(d => d.ConnectedSessionIds.Contains(session) || d.DisconnectedSessionIds.Contains(session))
                .Select(d => d.ConnectedSessionIds.Contains(session) ? "on" : "off")];
            Assert.Equal(["on", "off"], told);
        }
    }
}
