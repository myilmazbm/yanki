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
/// </summary>
/// <remarks>
/// One lock for all of it: transitions are rare (a connect or a disconnect), and holding it while queueing
/// (never blocks) keeps a subscriber's snapshot ahead of every later transition. Deltas for the mesh are
/// numbered under the lock and published outside it, in order, so the mesh never sees a user's offline before
/// that user's online, and no lock of this node is held while a peer's receiver runs (in-process buses call
/// it synchronously).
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

    private readonly Queue<(Guid UserId, bool Online)> _outgoing = new();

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

    /// <summary>Users with at least one activated connection here.</summary>
    public IReadOnlyCollection<Guid> GetLocalOnlineUsers()
    {
        lock (_gate)
        {
            return [.. _localConnections.Keys];
        }
    }

    /// <summary>A connection of <paramref name="userId"/> became a live target here.</summary>
    public void LocalConnectionActivated(Guid userId)
    {
        lock (_gate)
        {
            int count = _localConnections.GetValueOrDefault(userId);
            _localConnections[userId] = count + 1;
            if (count == 0)
            {
                _outgoing.Enqueue((userId, true));
                AddSourceLocked(userId);
            }
        }

        PublishOutgoing();
    }

    /// <summary>A live connection of <paramref name="userId"/> closed; its subscriptions are dropped.</summary>
    public void LocalConnectionClosed(IRealtimeConnection connection, Guid userId)
    {
        lock (_gate)
        {
            RemoveSubscriptionLocked(connection.ConnectionId);
            if (!_localConnections.TryGetValue(userId, out int count))
            {
                return;
            }

            if (count > 1)
            {
                _localConnections[userId] = count - 1;
                return;
            }

            _localConnections.Remove(userId);
            _outgoing.Enqueue((userId, false));
            RemoveSourceLocked(userId);
        }

        PublishOutgoing();
    }

    /// <summary>A peer's <c>NodePresence</c>.</summary>
    public void OnPeerPresence(string peerIncarnation, bool snapshot, IReadOnlyCollection<Guid> onlineUserIds, IReadOnlyCollection<Guid> offlineUserIds)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(peerIncarnation, out HashSet<Guid>? held))
            {
                _peers[peerIncarnation] = held = [];
            }

            if (snapshot)
            {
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

            foreach (Guid user in onlineUserIds)
            {
                if (held.Add(user))
                {
                    AddSourceLocked(user);
                }
            }

            foreach (Guid user in offlineUserIds)
            {
                if (held.Remove(user))
                {
                    RemoveSourceLocked(user);
                }
            }
        }
    }

    /// <summary>A peer incarnation is gone: its users go offline unless online elsewhere.</summary>
    public void OnPeerGone(string peerIncarnation)
    {
        lock (_gate)
        {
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
                (Guid UserId, bool Online) delta;
                lock (_gate)
                {
                    if (!_outgoing.TryDequeue(out delta))
                    {
                        return;
                    }
                }

                _bus.PublishPresence(delta.Online ? [delta.UserId] : [], delta.Online ? [] : [delta.UserId]);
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
