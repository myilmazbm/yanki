using Microsoft.Extensions.Options;
using Yanki.Core.Ids;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// Presence of the cluster as this node sees it (<see cref="IPresenceDirectory"/>, docs/protocol.md "Presence"):
/// users with an activated connection here, plus every live peer incarnation's online list. A user is online
/// while any of those sources holds them. Transitions (offline to online and back) go to the subscribers on
/// this node as single-entry ephemeral <c>PresenceUpdate</c>s, and this node's own transitions to the mesh.
/// M5 (P22): the same for sessions, for the push rule only (<see cref="IsSessionConnected"/>): the sessions with an
/// activated connection here and every live peer incarnation's connected sessions, kept per incarnation exactly as
/// its users are. No client sees them.
/// </summary>
/// <remarks>
/// One lock for the users and the subscriptions: transitions are rare (a connect or a disconnect), and holding it
/// while queueing (never blocks) keeps a subscriber's snapshot ahead of every later transition. Deltas for the mesh
/// are made under the lock (a user's and a session's transition of one connection in one delta) and published
/// outside it, in order, so the mesh never sees a user's offline before that user's online, and no lock of this node
/// is held while a peer's receiver runs (in-process buses call it synchronously). The sessions have their own lock,
/// taken inside the first for a local transition and alone for a peer's sessions and for the push rule's question:
/// neither waits for a subscriber fan-out, and a peer's snapshot set is built before the lock is taken. A delta for
/// an incarnation this node holds nothing for is dropped: every link's presence starts with a snapshot, and a delta
/// queued before it is older than the lists it carries; so a late delta of a link that already ended cannot bring a
/// gone incarnation back. A late snapshot does create the entry again; the mesh reports that incarnation gone once
/// more after delivering it (<c>MeshNode.DeliverPresence</c>), which removes it.
/// </remarks>
internal sealed class PresenceDirectory : IPresenceDirectory
{
    private readonly Lock _gate = new();
    private readonly Lock _publishGate = new();
    private readonly IClusterBus _bus;
    private readonly DeliveryMetrics _metrics;
    private readonly int _maxPerUser;

    private readonly Dictionary<Guid, int> _localConnections = [];
    private readonly Dictionary<string, HashSet<Guid>> _peers = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, int> _sources = [];

    private readonly Dictionary<Guid, Subscription> _byConnection = [];
    private readonly Dictionary<Guid, List<IRealtimeConnection>> _subscribers = [];
    private readonly Dictionary<Guid, int> _subscriptionsPerUser = [];

    private readonly Queue<ClusterPresence> _outgoing = new();

    private readonly Lock _sessionGate = new();
    private readonly Dictionary<Guid, int> _localSessions = [];
    private readonly Dictionary<string, HashSet<Guid>> _peerSessions = new(StringComparer.Ordinal);

    public PresenceDirectory(IClusterBus bus, DeliveryMetrics metrics, IOptions<RealtimeOptions> options)
    {
        _bus = bus;
        _metrics = metrics;
        _maxPerUser = options.Value.MaxPresenceSubscriptionsPerUser;
    }

    /// <inheritdoc />
    public PresenceSubscribeResult ReplaceSubscriptions(
        IRealtimeConnection connection,
        IReadOnlyList<Guid> userIds,
        Action<IReadOnlyList<PresenceEntry>> writeReply)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(userIds);
        ArgumentNullException.ThrowIfNull(writeReply);
        Guid subscriber = connection.UserId ?? throw new InvalidOperationException("Presence needs an authenticated connection.");

        lock (_gate)
        {
            int previous = _byConnection.TryGetValue(connection.ConnectionId, out Subscription? old) ? old.UserIds.Length : 0;
            int total = _subscriptionsPerUser.GetValueOrDefault(subscriber) - previous + userIds.Count;
            if (total > _maxPerUser)
            {
                return PresenceSubscribeResult.LimitExceeded;
            }

            RemoveSubscriptionLocked(connection.ConnectionId);
            Guid[] users = [.. userIds];
            if (users.Length > 0)
            {
                _byConnection[connection.ConnectionId] = new Subscription(connection, subscriber, users);
                _subscriptionsPerUser[subscriber] = _subscriptionsPerUser.GetValueOrDefault(subscriber) + users.Length;
                foreach (Guid user in users)
                {
                    if (!_subscribers.TryGetValue(user, out List<IRealtimeConnection>? list))
                    {
                        _subscribers[user] = list = [];
                    }

                    list.Add(connection);
                }
            }

            var entries = new PresenceEntry[users.Length];
            for (int i = 0; i < users.Length; i++)
            {
                entries[i] = Entry(users[i], _sources.ContainsKey(users[i]));
            }

            writeReply(entries);
            return PresenceSubscribeResult.Accepted;
        }
    }

    /// <inheritdoc />
    public PresenceStatus GetStatus(Guid userId)
    {
        lock (_gate)
        {
            return _sources.ContainsKey(userId) ? PresenceStatus.Online : PresenceStatus.Offline;
        }
    }

    /// <inheritdoc />
    public bool IsSessionConnected(Guid sessionId)
    {
        lock (_sessionGate)
        {
            if (_localSessions.ContainsKey(sessionId))
            {
                return true;
            }

            foreach (HashSet<Guid> sessions in _peerSessions.Values)
            {
                if (sessions.Contains(sessionId))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Sessions held: connected here, and summed over the peer incarnations (diagnostic, tests).</summary>
    internal (int Local, int Peers) SessionCounts
    {
        get
        {
            lock (_sessionGate)
            {
                return (_localSessions.Count, _peerSessions.Values.Sum(static s => s.Count));
            }
        }
    }

    /// <summary>Users and sessions with at least one activated connection here, read together (the mesh's snapshot).</summary>
    public ClusterPresence GetLocalPresence()
    {
        lock (_gate)
        {
            lock (_sessionGate)
            {
                return new ClusterPresence([.. _localConnections.Keys], [], [.. _localSessions.Keys], []);
            }
        }
    }

    /// <summary>
    /// A connection of <paramref name="userId"/> in <paramref name="sessionId"/> became a live target here. The user's
    /// first connection here and the session's first here go to the mesh as one delta.
    /// </summary>
    public void LocalConnectionActivated(Guid userId, Guid sessionId)
    {
        lock (_gate)
        {
            int count = _localConnections.GetValueOrDefault(userId);
            _localConnections[userId] = count + 1;
            bool sessionFirst;
            lock (_sessionGate)
            {
                int sessions = _localSessions.GetValueOrDefault(sessionId);
                _localSessions[sessionId] = sessions + 1;
                sessionFirst = sessions == 0;
            }

            if (count == 0 || sessionFirst)
            {
                _outgoing.Enqueue(new ClusterPresence(count == 0 ? [userId] : [], [], sessionFirst ? [sessionId] : [], []));
            }

            if (count == 0)
            {
                AddSourceLocked(userId);
            }
        }

        PublishOutgoing();
    }

    /// <summary>
    /// A live connection (<paramref name="connectionId"/>) of <paramref name="userId"/> in <paramref name="sessionId"/>
    /// closed; its subscriptions are dropped. The user's last connection here and the session's last here go to the
    /// mesh as one delta.
    /// </summary>
    public void LocalConnectionClosed(Guid connectionId, Guid userId, Guid sessionId)
    {
        lock (_gate)
        {
            RemoveSubscriptionLocked(connectionId);
            bool sessionLast = false;
            lock (_sessionGate)
            {
                if (_localSessions.TryGetValue(sessionId, out int sessions))
                {
                    if (sessions > 1)
                    {
                        _localSessions[sessionId] = sessions - 1;
                    }
                    else
                    {
                        _localSessions.Remove(sessionId);
                        sessionLast = true;
                    }
                }
            }

            bool userLast = false;
            if (_localConnections.TryGetValue(userId, out int count))
            {
                if (count > 1)
                {
                    _localConnections[userId] = count - 1;
                }
                else
                {
                    _localConnections.Remove(userId);
                    userLast = true;
                }
            }

            if (!userLast && !sessionLast)
            {
                return;
            }

            _outgoing.Enqueue(new ClusterPresence([], userLast ? [userId] : [], [], sessionLast ? [sessionId] : []));
            if (userLast)
            {
                RemoveSourceLocked(userId);
            }
        }

        PublishOutgoing();
    }

    /// <summary>A peer's <c>NodePresence</c>.</summary>
    public void OnPeerPresence(string peerIncarnation, bool snapshot, ClusterPresence presence)
    {
        ArgumentNullException.ThrowIfNull(presence);
        OnPeerUsers(peerIncarnation, snapshot, presence.OnlineUserIds, presence.OfflineUserIds);
        OnPeerSessions(peerIncarnation, snapshot, presence.ConnectedSessionIds, presence.DisconnectedSessionIds);
    }

    private void OnPeerUsers(string peerIncarnation, bool snapshot, IReadOnlyCollection<Guid> onlineUserIds, IReadOnlyCollection<Guid> offlineUserIds)
    {
        lock (_gate)
        {
            if (snapshot)
            {
                HashSet<Guid> held = _peers.GetValueOrDefault(peerIncarnation) ?? [];
                var next = new HashSet<Guid>(onlineUserIds);
                foreach (Guid user in held)
                {
                    if (!next.Contains(user))
                    {
                        RemoveSourceLocked(user);
                    }
                }

                foreach (Guid user in next)
                {
                    if (!held.Contains(user))
                    {
                        AddSourceLocked(user);
                    }
                }

                _peers[peerIncarnation] = next;
                return;
            }

            if (!_peers.TryGetValue(peerIncarnation, out HashSet<Guid>? current))
            {
                // No snapshot of this incarnation (it is gone, or its link's snapshot is still on the way): see the remarks.
                return;
            }

            foreach (Guid user in onlineUserIds)
            {
                if (current.Add(user))
                {
                    AddSourceLocked(user);
                }
            }

            foreach (Guid user in offlineUserIds)
            {
                if (current.Remove(user))
                {
                    RemoveSourceLocked(user);
                }
            }
        }
    }

    private void OnPeerSessions(string peerIncarnation, bool snapshot, IReadOnlyCollection<Guid> connected, IReadOnlyCollection<Guid> disconnected)
    {
        if (snapshot)
        {
            // Built before the lock: a large node's snapshot holds tens of thousands of sessions.
            var next = new HashSet<Guid>(connected);
            lock (_sessionGate)
            {
                _peerSessions[peerIncarnation] = next;
            }

            return;
        }

        if (connected.Count == 0 && disconnected.Count == 0)
        {
            return;
        }

        lock (_sessionGate)
        {
            if (!_peerSessions.TryGetValue(peerIncarnation, out HashSet<Guid>? held))
            {
                return;
            }

            held.UnionWith(connected);
            held.ExceptWith(disconnected);
        }
    }

    /// <summary>A peer incarnation is gone: its users go offline unless online elsewhere; its sessions are no longer connected.</summary>
    public void OnPeerGone(string peerIncarnation)
    {
        lock (_gate)
        {
            lock (_sessionGate)
            {
                _peerSessions.Remove(peerIncarnation);
            }

            if (!_peers.Remove(peerIncarnation, out HashSet<Guid>? held))
            {
                return;
            }

            foreach (Guid user in held)
            {
                RemoveSourceLocked(user);
            }
        }
    }

    private void AddSourceLocked(Guid userId)
    {
        int count = _sources.GetValueOrDefault(userId);
        _sources[userId] = count + 1;
        if (count == 0)
        {
            NotifyLocked(userId, online: true);
        }
    }

    private void RemoveSourceLocked(Guid userId)
    {
        if (!_sources.TryGetValue(userId, out int count))
        {
            return;
        }

        if (count > 1)
        {
            _sources[userId] = count - 1;
            return;
        }

        _sources.Remove(userId);
        NotifyLocked(userId, online: false);
    }

    private void NotifyLocked(Guid userId, bool online)
    {
        if (!_subscribers.TryGetValue(userId, out List<IRealtimeConnection>? list) || list.Count == 0)
        {
            return;
        }

        var frame = new ServerFrame { Id = UuidV7.Shared.Next().ToString("D"), PresenceUpdate = new PresenceUpdate() };
        frame.PresenceUpdate.Entries.Add(Entry(userId, online));
        EncodedFrame encoded = EncodedFrame.Encode(frame, ephemeral: true);
        _metrics.Encoded(DeliveryMetrics.Values.Presence);

        int delivered = 0;
        foreach (IRealtimeConnection connection in list)
        {
            bool queued = connection is ClientConnection client
                ? client.EnqueueShared(encoded, Guid.Empty)
                : connection.Enqueue(frame, ephemeral: true);
            if (queued)
            {
                delivered++;
            }
        }

        _metrics.Delivered(DeliveryMetrics.Values.Presence, DeliveryMetrics.Values.Live, delivered);
    }

    private void RemoveSubscriptionLocked(Guid connectionId)
    {
        if (!_byConnection.Remove(connectionId, out Subscription? old))
        {
            return;
        }

        int remaining = _subscriptionsPerUser.GetValueOrDefault(old.SubscriberUserId) - old.UserIds.Length;
        if (remaining <= 0)
        {
            _subscriptionsPerUser.Remove(old.SubscriberUserId);
        }
        else
        {
            _subscriptionsPerUser[old.SubscriberUserId] = remaining;
        }

        foreach (Guid user in old.UserIds)
        {
            if (_subscribers.TryGetValue(user, out List<IRealtimeConnection>? list))
            {
                list.Remove(old.Connection);
                if (list.Count == 0)
                {
                    _subscribers.Remove(user);
                }
            }
        }
    }

    private void PublishOutgoing()
    {
        lock (_publishGate)
        {
            while (true)
            {
                ClusterPresence? delta;
                lock (_gate)
                {
                    if (!_outgoing.TryDequeue(out delta))
                    {
                        return;
                    }
                }

                _bus.PublishPresence(delta);
            }
        }
    }

    private static PresenceEntry Entry(Guid userId, bool online) => new()
    {
        UserId = userId.ToString("D"),
        Status = online ? PresenceStatus.Online : PresenceStatus.Offline,
    };

    private sealed record Subscription(IRealtimeConnection Connection, Guid SubscriberUserId, Guid[] UserIds);
}
