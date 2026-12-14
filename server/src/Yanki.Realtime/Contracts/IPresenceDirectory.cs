using Yanki.Protocol.V1;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// Presence as the inbound pipeline sees it (docs/protocol.md "Presence"). m2-hub-delivery implements it
/// over local connections and the peers' <c>NodePresence</c> (received through
/// <see cref="IClusterReceiver"/>); m2-hub-inbound calls it for <c>PresenceSubscribe</c>. K8: every
/// signed-in user of the organisation may subscribe to anyone, so there is no "who may subscribe" check.
/// </summary>
public interface IPresenceDirectory
{
    /// <summary>
    /// Replaces the connection's subscription set. <paramref name="userIds"/> is distinct, in first-occurrence
    /// order of the request, and within <c>RealtimeOptions.MaxPresenceSubscriptions</c> (checked by the
    /// caller). Returns <see cref="PresenceSubscribeResult.LimitExceeded"/>, changing nothing and not calling
    /// <paramref name="writeReply"/>, when the user's subscriptions on this node would exceed
    /// <c>MaxPresenceSubscriptionsPerUser</c>. Otherwise calls <paramref name="writeReply"/> exactly once
    /// with the current status of every requested user (unknown users are <c>OFFLINE</c>), in request
    /// order, under the directory's lock for this connection: the caller queues <c>Ack</c> and the
    /// non-ephemeral <c>PresenceUpdate</c> snapshot inside it, so no transition of the new set can reach the
    /// connection before them. Later transitions arrive as single-entry ephemeral <c>PresenceUpdate</c>s.
    /// </summary>
    PresenceSubscribeResult ReplaceSubscriptions(
        IRealtimeConnection connection,
        IReadOnlyList<Guid> userIds,
        Action<IReadOnlyList<PresenceEntry>> writeReply);

    /// <summary>Cluster-wide status of <paramref name="userId"/>: online while any live node holds an authenticated connection of theirs.</summary>
    PresenceStatus GetStatus(Guid userId);

    /// <summary>
    /// M5 (P22; the push rule's question, docs/protocol.md "Push kuralı" rule 2): whether <paramref name="sessionId"/> has
    /// a live, authenticated connection on this node or on any live peer incarnation (the mesh's <c>NodePresence</c>
    /// carries sessions since P22). A peer of an older build sends no sessions: its sessions are not connected here.
    /// Never seen by a client.
    /// </summary>
    bool IsSessionConnected(Guid sessionId);
}

/// <summary>Outcome of <see cref="IPresenceDirectory.ReplaceSubscriptions"/>.</summary>
public enum PresenceSubscribeResult
{
    /// <summary>Replaced; the reply was written.</summary>
    Accepted = 0,

    /// <summary>The per-user, per-node total would be exceeded (<c>LIMIT_EXCEEDED</c>); nothing changed.</summary>
    LimitExceeded = 1,
}
