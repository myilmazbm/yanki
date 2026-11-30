using Yanki.Cluster.V1;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// The node-to-node bus as local delivery sees it (plan T9; docs/protocol.md "Mesh (M2)"). m2-mesh
/// implements it over gRPC; <see cref="InMemoryClusterBus"/> is the single-node (and in-process test)
/// implementation registered when nothing else is. m2-hub-delivery is the only publisher and the only
/// subscriber. Correctness never depends on it: everything published here is already committed to SQL,
/// and losses are repaired by catch-up (<see cref="IClusterReceiver.OnLinkEvent"/>) and client
/// reconciliation.
/// </summary>
public interface IClusterBus
{
    /// <summary>
    /// Attaches the node's single receiver (m2-hub-delivery, at startup). Peer events, peer presence and
    /// link events reach it from the mesh's receive loops; nothing is delivered before this call and
    /// nothing after the returned handle is disposed. A second subscription throws.
    /// </summary>
    IDisposable Subscribe(IClusterReceiver handler);

    /// <summary>
    /// Publishes a locally originated event to every peer whose link is up (T9: every event to every peer,
    /// the receiver filters). Never blocks, never throws: nothing is queued or numbered for a peer whose link
    /// is down; a full peer queue drops ephemeral events first and drops the link when a durable one does
    /// not fit (the peer then catches up). Events received from a peer are never re-published.
    /// </summary>
    void Publish(ClusterEvent clusterEvent);

    /// <summary>
    /// Publishes this node's presence transitions (users whose first connection here authenticated, users
    /// whose last connection here closed) as a non-ephemeral <c>NodePresence</c> delta. The full snapshot
    /// after every link handshake is the mesh's, from <see cref="IClusterReceiver.GetLocalOnlineUsers"/>.
    /// </summary>
    void PublishPresence(IReadOnlyCollection<Guid> onlineUserIds, IReadOnlyCollection<Guid> offlineUserIds);

    /// <summary>
    /// The catch-up runner started reading the window of <paramref name="linkEvent"/> (an event this bus raised) at
    /// <paramref name="startedUtc"/> (decision S9). The bus records that moment as the run's upper bound, the base of
    /// the next periodic run's lower bound (<see cref="CatchUpWindow"/>). Never blocks, never throws; an event the bus
    /// no longer tracks is ignored.
    /// </summary>
    void CatchUpRunStarted(ClusterLinkEvent linkEvent, DateTime startedUtc);
}

/// <summary>
/// A bus event: the routing header of <c>Publish</c> and the frame every recipient receives. The header is
/// all a receiving node reads; it never decodes <see cref="Frame"/>.
/// </summary>
/// <param name="Kind">Event kind (<c>yanki.cluster.v1.EventKind</c>).</param>
/// <param name="EventId">The frame's <c>ServerFrame.id</c> (<c>Publish.event_id</c>), a UUIDv7 from <see cref="Yanki.Core.Ids.UuidV7"/>.</param>
/// <param name="ConversationId">The conversation (every kind has one; for <c>READ_UPDATED</c> and M3's <c>USER_HINT</c> it routes
/// nothing).</param>
/// <param name="Seq">MESSAGE_APPENDED: the message seq (the receiving sequencer orders on it); MESSAGE_CHANGED: the changed
/// message's seq (the receiving node applies each recipient's visibility frontier, K7, to it); else 0.</param>
/// <param name="Rev">MESSAGE_CHANGED: the new rev; else 0.</param>
/// <param name="MembersRev">The <c>members_rev</c> of the event's write (T4); 0 for TYPING and READ_UPDATED.</param>
/// <param name="UserIds">READ_UPDATED and M3's USER_HINT: the only recipients; MEMBERSHIP_CHANGED and M3's CONVERSATION_HINT:
/// extra recipients besides the members (removed users); else empty.</param>
/// <param name="SenderUserId">TYPING: the typing user; else null.</param>
/// <param name="Frame">The encoded <c>ServerFrame</c>; ephemeral exactly for TYPING and (M3) <c>TeamUpdated</c>, whatever
/// its kind (docs/protocol.md "Mesh (M3)"). M3's hint kinds carry seq and rev 0 and never reach the sequencer or the
/// replay gate (m3-hub).</param>
public sealed record ClusterEvent(
    EventKind Kind,
    Guid EventId,
    Guid ConversationId,
    long Seq,
    long Rev,
    long MembersRev,
    IReadOnlyList<Guid> UserIds,
    Guid? SenderUserId,
    EncodedFrame Frame)
{
    /// <summary>Ephemeral events carry <c>link_seq</c> 0 and are dropped first.</summary>
    public bool Ephemeral => Frame.Ephemeral;
}

/// <summary>
/// The receiving side of the bus, implemented by m2-hub-delivery. Called from the mesh's receive loops
/// (one per peer, concurrently across peers); every method must return quickly and never throw.
/// </summary>
public interface IClusterReceiver
{
    /// <summary>An event a peer published. Delivered to local recipients only (never re-published).</summary>
    void OnPeerEvent(string peerNodeId, ClusterEvent clusterEvent);

    /// <summary>
    /// A peer's presence (<c>NodePresence</c>): with <paramref name="snapshot"/> the complete online list of
    /// that incarnation, replacing what was held for it; otherwise a delta.
    /// </summary>
    void OnPeerPresence(string peerIncarnation, bool snapshot, IReadOnlyCollection<Guid> onlineUserIds, IReadOnlyCollection<Guid> offlineUserIds);

    /// <summary>
    /// A peer incarnation is gone: it said <c>NodeBye</c>, or it is no longer alive in <c>cluster_nodes</c>,
    /// or a new incarnation of that node replaced it. Its presence entries are removed (its users go
    /// <c>OFFLINE</c> unless online elsewhere).
    /// </summary>
    void OnPeerGone(string peerIncarnation);

    /// <summary>A link event; catch-up runs when <see cref="ClusterLinkEvent.CatchUp"/> is set (T3 i).</summary>
    void OnLinkEvent(ClusterLinkEvent linkEvent);

    /// <summary>Users with at least one authenticated connection on this node, for the snapshot after a link handshake.</summary>
    IReadOnlyCollection<Guid> GetLocalOnlineUsers();
}

/// <summary>What happened to a link.</summary>
public enum ClusterLinkEventKind
{
    /// <summary>
    /// A link came up for the first time with this peer incarnation, or for the first time since this node
    /// started (catch-up: nothing is queued for a peer while its link is down, so what the peer wrote before
    /// the link came up reaches this node only this way).
    /// </summary>
    Established = 0,

    /// <summary>
    /// The link dropped without <c>NodeBye</c> (catch-up). Also raised for an old incarnation's link that still
    /// looked up when a <c>NodeHello</c> from a new incarnation of the same node arrived, unless the old one said
    /// <c>NodeBye</c>.
    /// </summary>
    LostUncontrolled = 1,

    /// <summary>A numbered frame arrived with <c>link_seq</c> other than last + 1 (catch-up).</summary>
    Gap = 2,

    /// <summary>The link came back after an uncontrolled drop; always triggers catch-up, whatever <c>NodeHello.last_link_seq</c> says.</summary>
    Restored = 3,

    /// <summary>Periodic while the peer is alive in <c>cluster_nodes</c> but unreachable (catch-up).</summary>
    Unreachable = 4,

    /// <summary>The link ended after <c>NodeBye</c> (no catch-up).</summary>
    ClosedGracefully = 5,
}

/// <summary>A link event from the mesh.</summary>
/// <param name="PeerNodeId">The peer.</param>
/// <param name="PeerIncarnation">The peer incarnation the event is about.</param>
/// <param name="Kind">What happened.</param>
/// <param name="CatchUp">The window to read with <c>IDeliveryReader.ReadRecentAsync</c>, or null when none is needed.</param>
public sealed record ClusterLinkEvent(string PeerNodeId, string PeerIncarnation, ClusterLinkEventKind Kind, CatchUpWindow? CatchUp);

/// <summary>
/// A catch-up window, computed by the mesh (docs/protocol.md "Mesh (M2)", <c>ClusterOptions.CatchUpMarginMs</c>).
/// It has no upper bound: the reader reads every message whose id time is at or after <see cref="FromUtc"/>, to
/// the end.
/// <list type="bullet">
/// <item>Link triggers (<see cref="ClusterLinkEventKind.LostUncontrolled"/>, <see cref="ClusterLinkEventKind.Gap"/>,
/// <see cref="ClusterLinkEventKind.Restored"/>): the link's watermark minus the margin. The watermark is the later
/// of the time inside the <c>event_id</c> (UUIDv7, the publishing node's clock) of the last in-order
/// <c>Publish</c> and the <c>ts</c> of the last in-order <c>Heartbeat</c> received on that link; the peer puts a
/// <c>Heartbeat</c> into the same ordered queue as its <c>Publish</c> frames with its clock time at that moment,
/// never out of band, so every frame after it was enqueued at or after that time. A <c>Heartbeat</c> is in order
/// when no gap was seen on the link before it; for a <see cref="ClusterLinkEventKind.Gap"/> the watermark is taken
/// from what arrived before the frame that revealed the gap. The watermark belongs to one link: for
/// <see cref="ClusterLinkEventKind.Restored"/> it is that of the link that dropped. With neither a <c>Publish</c>
/// nor a <c>Heartbeat</c> in order on the link since it was established: this node's time of link establishment minus (the margin in effect, enlarged by
/// measured skew above the allowed one, plus <c>ClusterOptions.MaxClockSkewMs</c>).</item>
/// <item><see cref="ClusterLinkEventKind.Established"/>: the later of the time inside the peer's
/// <c>NodeHello.incarnation</c> (UUIDv7 from the peer's <see cref="Yanki.Core.Ids.UuidV7"/>, its clock at process start) minus the margin, and this node's
/// own process start minus (the margin in effect plus <c>ClusterOptions.MaxClockSkewMs</c>).</item>
/// <item><see cref="ClusterLinkEventKind.Unreachable"/> ticks: the previous run's upper bound minus the margin in
/// effect (enlarged by measured skew above the allowed one). A run's upper bound is this node's time when the run
/// started reading (<see cref="IClusterBus.CatchUpRunStarted"/>; until it starts, when its event was raised); the first
/// tick follows the run of the link loss, and when the peer was never reached it starts at the time this node first
/// tried to reach it minus the margin. The mesh keeps these upper bounds itself. A row that commits while a run is
/// paging and falls behind a page boundary is not lost: its publish follows its commit, so it reaches this node
/// through the link, through the <see cref="ClusterLinkEventKind.Restored"/> run (from the dropped link's bound), or
/// through the next periodic run (from the previous start minus the margin, which its id time is above).</item>
/// </list>
/// The bounds taken from a peer's ids assume that peer's id clock never goes back (one monotonic UUIDv7 source per
/// process, <see cref="Yanki.Core.Ids.UuidV7"/>, docs/protocol.md "Mesh (M2)"). Scope: catch-up re-delivers messages whose id time is in the window, in
/// their current state; lost changes to older messages and non-message events (<c>MESSAGE_CHANGED</c> of an older
/// message, a T3 ii re-broadcast of one, <c>MEMBERSHIP_CHANGED</c>, <c>READ_UPDATED</c>) come only through client
/// reconciliation (T3 iii), on any link loss.
/// </summary>
/// <param name="FromUtc">Inclusive lower bound on the time component of the message id (the writing node's clock, T13).</param>
public readonly record struct CatchUpWindow(DateTime FromUtc);
