using Yanki.Core.Ids;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// The in-process <see cref="IClusterBus"/>: every bus joined to one <see cref="InMemoryClusterNetwork"/>
/// hands what it publishes synchronously to the subscriber of every other bus of that network. A node
/// whose network has no other member (the default registration: a single-node deployment) publishes to
/// nobody, which is complete there: local delivery already reached every local connection.
/// </summary>
/// <remarks>
/// It has no links, so it raises no link events and loses nothing; tests that need link failures use
/// the real mesh (m2-mesh) or a fake. The presence snapshot a real link sends after its handshake is sent
/// once, when a bus subscribes, to every other subscribed bus and back.
/// </remarks>
public sealed class InMemoryClusterBus : IClusterBus
{
    private readonly InMemoryClusterNetwork _network;
    private IClusterReceiver? _handler;

    /// <summary>Joins <paramref name="network"/> as <paramref name="nodeId"/> with a fresh incarnation.</summary>
    public InMemoryClusterBus(InMemoryClusterNetwork network, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        _network = network;
        NodeId = nodeId;
        Incarnation = UuidV7.Shared.Next().ToString("D");
    }

    /// <summary>The node this bus belongs to.</summary>
    public string NodeId { get; }

    /// <summary>The incarnation peers see.</summary>
    public string Incarnation { get; }

    internal IClusterReceiver? Handler => Volatile.Read(ref _handler);

    /// <inheritdoc />
    public IDisposable Subscribe(IClusterReceiver handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (Interlocked.CompareExchange(ref _handler, handler, null) is not null)
        {
            throw new InvalidOperationException("The cluster bus already has a subscriber.");
        }

        _network.Join(this);
        return new Subscription(this);
    }

    /// <inheritdoc />
    public void Publish(ClusterEvent clusterEvent)
    {
        ArgumentNullException.ThrowIfNull(clusterEvent);
        foreach (InMemoryClusterBus peer in _network.PeersOf(this))
        {
            peer.Handler?.OnPeerEvent(NodeId, clusterEvent);
        }
    }

    /// <inheritdoc />
    /// <remarks>The in-process bus raises no link events, so there is no run to record.</remarks>
    public void CatchUpRunStarted(ClusterLinkEvent linkEvent, DateTime startedUtc)
    {
    }

    /// <inheritdoc />
    public void PublishPresence(IReadOnlyCollection<Guid> onlineUserIds, IReadOnlyCollection<Guid> offlineUserIds)
    {
        ArgumentNullException.ThrowIfNull(onlineUserIds);
        ArgumentNullException.ThrowIfNull(offlineUserIds);
        foreach (InMemoryClusterBus peer in _network.PeersOf(this))
        {
            peer.Handler?.OnPeerPresence(Incarnation, snapshot: false, onlineUserIds, offlineUserIds);
        }
    }

    private void Leave()
    {
        _network.Leave(this);
        Volatile.Write(ref _handler, null);
    }

    private sealed class Subscription(InMemoryClusterBus bus) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                bus.Leave();
            }
        }
    }
}

/// <summary>A set of <see cref="InMemoryClusterBus"/> instances that see each other (one per in-process node).</summary>
public sealed class InMemoryClusterNetwork
{
    private readonly Lock _gate = new();
    private InMemoryClusterBus[] _members = [];

    internal IReadOnlyList<InMemoryClusterBus> PeersOf(InMemoryClusterBus bus)
    {
        InMemoryClusterBus[] members = Volatile.Read(ref _members);
        if (members.Length <= 1)
        {
            return [];
        }

        return Array.FindAll(members, m => !ReferenceEquals(m, bus));
    }

    internal void Join(InMemoryClusterBus bus)
    {
        InMemoryClusterBus[] others;
        lock (_gate)
        {
            others = _members;
            _members = [.. _members, bus];
        }

        // The handshake snapshot, both ways.
        IClusterReceiver? joined = bus.Handler;
        foreach (InMemoryClusterBus other in others)
        {
            if (other.Handler is { } existing && joined is not null)
            {
                existing.OnPeerPresence(bus.Incarnation, snapshot: true, joined.GetLocalOnlineUsers(), []);
                joined.OnPeerPresence(other.Incarnation, snapshot: true, existing.GetLocalOnlineUsers(), []);
            }
        }
    }

    internal void Leave(InMemoryClusterBus bus)
    {
        InMemoryClusterBus[] remaining;
        lock (_gate)
        {
            _members = Array.FindAll(_members, m => !ReferenceEquals(m, bus));
            remaining = _members;
        }

        foreach (InMemoryClusterBus other in remaining)
        {
            other.Handler?.OnPeerGone(bus.Incarnation);
        }
    }
}
