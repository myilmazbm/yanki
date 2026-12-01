using Yanki.Core.Sessions;
using Yanki.Protocol.V1;

namespace Yanki.Realtime.Contracts;

// Frozen seams inside Yanki.Realtime (m2-contracts-seams). Folder ownership after wave 0:
//   Contracts/**          frozen; changes only through the lead
//   Hub/Delivery/**, Connections/**, Diagnostics/**   m2-hub-delivery (implements IHubDelivery,
//                         IPresenceDirectory, IClusterReceiver, IChatEventSink, IConversationMembership)
//   Hub/Inbound/**, Protocol/**, Configuration/** (not RealtimeOptions.cs)   m2-hub-inbound
//                         (implements IInboundFrameHandler)
//   Cluster/**            m2-mesh (implements IClusterBus over gRPC)

/// <summary>
/// The face of one realtime connection that code outside <c>Connections/**</c> may use. Implemented by
/// <c>Connections.ClientConnection</c> (m2-hub-delivery owns it and may change everything else about it).
/// Every member is thread-safe and never blocks.
/// </summary>
public interface IRealtimeConnection
{
    /// <summary>The connection id (UUIDv7), also <c>Welcome.sessionId</c>.</summary>
    Guid ConnectionId { get; }

    /// <summary>The authenticated principal; null before the handshake.</summary>
    SessionPrincipal? Principal { get; }

    /// <summary>The authenticated user; null before the handshake.</summary>
    Guid? UserId { get; }

    /// <summary><c>Hello.deviceId</c>; empty when none.</summary>
    string DeviceId { get; }

    /// <summary><c>Hello.client.platform</c>; empty when unknown.</summary>
    string Platform { get; }

    /// <summary>
    /// The client address the transport reported; null when unknown. For an audit row only (P20 bt: a moderator's
    /// delete over the WebSocket records it like the admin panel's removal); never logged with a user.
    /// </summary>
    string? RemoteAddress { get; }

    /// <summary>When the WebSocket was accepted.</summary>
    DateTimeOffset ConnectedAt { get; }

    /// <summary>True once a close was requested; enqueueing then fails.</summary>
    bool IsClosing { get; }

    /// <summary>Frames waiting in the outbound queue.</summary>
    int QueuedFrames { get; }

    /// <summary>
    /// Queues one frame for this connection only (replies: <c>Ack</c>, <c>Error</c>, <c>ResyncRequired</c>,
    /// <c>ReplayComplete</c>, the <c>PresenceUpdate</c> snapshot after a subscribe; and <c>Welcome</c>). Never
    /// blocks, never throws. Ephemeral frames are dropped first under load; a durable frame that does not
    /// fit triggers the overflow policy (conversation-scoped where the frame has a conversation, otherwise
    /// <c>ResyncRequired{full}</c>; docs/protocol.md "Sınırlar ve hız"). Shared event frames reach
    /// connections through the hub, not through this method.
    /// </summary>
    /// <returns>True when queued.</returns>
    bool Enqueue(ServerFrame frame, bool ephemeral = false);
}
