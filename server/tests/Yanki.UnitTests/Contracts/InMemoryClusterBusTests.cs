using Yanki.Cluster.V1;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// The single-node bus is the default of every host, and the in-process network is what hub tests use
/// for two nodes without the mesh: a node must never receive its own event back, and peers must.
/// </summary>
public sealed class InMemoryClusterBusTests
{
    [Fact]
    public void A_single_node_publishes_to_nobody()
    {
        var bus = new InMemoryClusterBus(new InMemoryClusterNetwork(), "a");
        var receiver = new RecordingReceiver();
        using IDisposable subscription = bus.Subscribe(receiver);

        bus.Publish(Event());
        bus.PublishPresence([Guid.NewGuid()], []);

        Assert.Empty(receiver.Events);
        Assert.Empty(receiver.Presence);
    }

    [Fact]
    public void Peers_receive_each_other_and_never_their_own_events()
    {
        var network = new InMemoryClusterNetwork();
        var a = new InMemoryClusterBus(network, "a");
        var b = new InMemoryClusterBus(network, "b");
        var onA = new RecordingReceiver([Guid.Parse("0190f0a1-0000-7000-8000-00000000000a")]);
        var onB = new RecordingReceiver([Guid.Parse("0190f0a1-0000-7000-8000-00000000000b")]);
        using IDisposable sa = a.Subscribe(onA);
        using IDisposable sb = b.Subscribe(onB);

        // The join exchanged snapshots both ways.
        Assert.Contains(onA.Presence, p => p.Incarnation == b.Incarnation && p.Snapshot && p.Online.SequenceEqual(onB.LocalOnline));
        Assert.Contains(onB.Presence, p => p.Incarnation == a.Incarnation && p.Snapshot && p.Online.SequenceEqual(onA.LocalOnline));

        ClusterEvent published = Event();
        a.Publish(published);

        Assert.Empty(onA.Events);
        (string from, ClusterEvent received) = Assert.Single(onB.Events);
        Assert.Equal("a", from);
        Assert.Same(published, received);

        sb.Dispose();
        Assert.Contains(b.Incarnation, onA.Gone);
        a.Publish(Event());
        Assert.Single(onB.Events);
    }

    [Fact]
    public void A_bus_takes_one_subscriber()
    {
        var bus = new InMemoryClusterBus(new InMemoryClusterNetwork(), "a");
        using IDisposable subscription = bus.Subscribe(new RecordingReceiver());

        Assert.Throws<InvalidOperationException>(() => bus.Subscribe(new RecordingReceiver()));
    }

    private static ClusterEvent Event()
    {
        var frame = new ServerFrame { Id = Guid.CreateVersion7().ToString("D"), ReadUpdated = new ReadUpdated { ConversationId = Guid.Empty.ToString("D"), LastReadSeq = 1 } };
        return new ClusterEvent(EventKind.ReadUpdated, Guid.CreateVersion7(), Guid.Empty, 0, 0, 0, [Guid.NewGuid()], null, EncodedFrame.Encode(frame));
    }

    private sealed class RecordingReceiver(IReadOnlyCollection<Guid>? localOnline = null) : IClusterReceiver
    {
        public IReadOnlyCollection<Guid> LocalOnline { get; } = localOnline ?? [];

        public List<(string From, ClusterEvent Event)> Events { get; } = [];

        public List<(string Incarnation, bool Snapshot, IReadOnlyCollection<Guid> Online)> Presence { get; } = [];

        public List<string> Gone { get; } = [];

        public void OnPeerEvent(string peerNodeId, ClusterEvent clusterEvent) => Events.Add((peerNodeId, clusterEvent));

        public void OnPeerPresence(string peerIncarnation, bool snapshot, IReadOnlyCollection<Guid> onlineUserIds, IReadOnlyCollection<Guid> offlineUserIds) =>
            Presence.Add((peerIncarnation, snapshot, onlineUserIds));

        public void OnPeerGone(string peerIncarnation) => Gone.Add(peerIncarnation);

        public void OnLinkEvent(ClusterLinkEvent linkEvent)
        {
        }

        public IReadOnlyCollection<Guid> GetLocalOnlineUsers() => LocalOnline;
    }
}
