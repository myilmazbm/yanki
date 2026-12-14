using System.Collections.Concurrent;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// A connection that receives live delivery (after <see cref="IHubDelivery.ActivateLive"/>), with its resume
/// gate and focus set.
/// </summary>
internal sealed class DeliveryTarget(ClientConnection connection, Guid userId, Guid sessionId)
{
    private volatile ReplayGate? _gate;
    private volatile Guid[] _focus = [];

    public ClientConnection Connection { get; } = connection;

    public Guid UserId { get; } = userId;

    /// <summary>M5 (P22): the connection's session, as presence counted it when the connection went live.</summary>
    public Guid SessionId { get; } = sessionId;

    public ReplayGate? Gate
    {
        get => _gate;
        set => _gate = value;
    }

    /// <summary>The authorized focus set (at most <c>MaxFocus</c> ids). Replaced as a whole.</summary>
    public Guid[] Focus
    {
        get => _focus;
        set => _focus = value;
    }

    /// <summary>When the focus set was last checked against membership (node clock ticks, UTC).</summary>
    public long FocusValidatedTicks { get; set; }

    /// <summary>
    /// Queues one shared event frame, through the resume gate when it holds the conversation. Never blocks.
    /// </summary>
    public bool Deliver(EncodedFrame frame, Guid conversationId, GatedKind kind, long seq, long rev)
    {
        ReplayGate? gate = _gate;
        if (gate is not null && gate.TryHold(frame, conversationId, kind, seq, rev))
        {
            return true;
        }

        return Connection.EnqueueShared(frame, conversationId);
    }
}

/// <summary>
/// The live-delivery index of this node: targets by connection, by user and by focused conversation. Reads
/// are lock free (copy-on-write arrays); the rarer mutations take one lock.
/// </summary>
internal sealed class LocalTargets
{
    private readonly ConcurrentDictionary<Guid, DeliveryTarget> _byConnection = new();
    private readonly ConcurrentDictionary<Guid, DeliveryTarget[]> _byUser = new();
    private readonly ConcurrentDictionary<Guid, DeliveryTarget[]> _byFocus = new();
    private readonly Lock _gate = new();
    private int _userCount;

    /// <summary>Distinct users with at least one target (cheap, unlike <c>ConcurrentDictionary.Count</c>).</summary>
    public int UserCount => Volatile.Read(ref _userCount);

    /// <summary>Every target (lock-free walk; <c>ConcurrentDictionary.Values</c> would lock and copy).</summary>
    public IEnumerable<DeliveryTarget> All
    {
        get
        {
            foreach (KeyValuePair<Guid, DeliveryTarget> pair in _byConnection)
            {
                yield return pair.Value;
            }
        }
    }

    /// <summary>Users with targets and their targets (lock-free walk).</summary>
    public IEnumerable<KeyValuePair<Guid, DeliveryTarget[]>> ByUser => _byUser;

    public bool TryGet(Guid connectionId, [NotNullWhen(true)] out DeliveryTarget? target) =>
        _byConnection.TryGetValue(connectionId, out target);

    /// <summary>The targets of <paramref name="userId"/>; empty when none.</summary>
    public DeliveryTarget[] OfUser(Guid userId) =>
        _byUser.TryGetValue(userId, out DeliveryTarget[]? targets) ? targets : [];

    /// <summary>The targets focused on <paramref name="conversationId"/>; empty when none.</summary>
    public DeliveryTarget[] FocusedOn(Guid conversationId) =>
        _byFocus.TryGetValue(conversationId, out DeliveryTarget[]? targets) ? targets : [];


    /// <summary>Adds a target; true when it is the user's first one here.</summary>
    public bool Add(DeliveryTarget target)
    {
        lock (_gate)
        {
            if (!_byConnection.TryAdd(target.Connection.ConnectionId, target))
            {
                throw new InvalidOperationException("ActivateLive was called twice for one connection.");
            }

            DeliveryTarget[] existing = OfUser(target.UserId);
            _byUser[target.UserId] = [.. existing, target];
            if (existing.Length == 0)
            {
                _userCount++;
                return true;
            }

            return false;
        }
    }

    /// <summary>Removes the target of a connection; <paramref name="lastForUser"/> when it was the user's last one.</summary>
    public bool TryRemove(Guid connectionId, [NotNullWhen(true)] out DeliveryTarget? target, out bool lastForUser)
    {
        lastForUser = false;
        lock (_gate)
        {
            if (!_byConnection.TryRemove(connectionId, out target))
            {
                return false;
            }

            DeliveryTarget removed = target;
            DeliveryTarget[] remaining = Array.FindAll(OfUser(target.UserId), t => !ReferenceEquals(t, removed));
            if (remaining.Length == 0)
            {
                _byUser.TryRemove(target.UserId, out _);
                _userCount--;
                lastForUser = true;
            }
            else
            {
                _byUser[target.UserId] = remaining;
            }

            SetFocusLocked(target, []);
            return true;
        }
    }

    /// <summary>Replaces a target's focus set and the index.</summary>
    public void SetFocus(DeliveryTarget target, Guid[] conversationIds)
    {
        lock (_gate)
        {
            if (!_byConnection.ContainsKey(target.Connection.ConnectionId))
            {
                return;
            }

            SetFocusLocked(target, conversationIds);
        }
    }

    /// <summary>Removes one conversation from a target's focus set (membership lost).</summary>
    public void RemoveFocus(DeliveryTarget target, Guid conversationId)
    {
        lock (_gate)
        {
            Guid[] current = target.Focus;
            if (Array.IndexOf(current, conversationId) < 0)
            {
                return;
            }

            SetFocusLocked(target, Array.FindAll(current, id => id != conversationId));
        }
    }

    private void SetFocusLocked(DeliveryTarget target, Guid[] conversationIds)
    {
        foreach (Guid old in target.Focus)
        {
            if (Array.IndexOf(conversationIds, old) >= 0)
            {
                continue;
            }

            DeliveryTarget[] remaining = Array.FindAll(FocusedOn(old), t => !ReferenceEquals(t, target));
            if (remaining.Length == 0)
            {
                _byFocus.TryRemove(old, out _);
            }
            else
            {
                _byFocus[old] = remaining;
            }
        }

        foreach (Guid added in conversationIds)
        {
            if (Array.IndexOf(target.Focus, added) >= 0)
            {
                continue;
            }

            _byFocus[added] = [.. FocusedOn(added), target];
        }

        target.Focus = conversationIds;
    }
}
