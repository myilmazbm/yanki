using Microsoft.Extensions.Logging;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Source-generated log messages of the mesh. Never a payload, a user, a conversation, a certificate or a proof (a
/// refused certificate is named by its thumbprint only); peers are named by node id only. Nothing here is logged per
/// event.
/// </summary>
internal static partial class MeshLog
{
    [LoggerMessage(EventId = 1600, Level = LogLevel.Information,
        Message = "Mesh link to {PeerNodeId} is up ({Kind}, dialer: {Dialer}).")]
    public static partial void LinkUp(ILogger logger, string peerNodeId, ClusterLinkEventKind kind, bool dialer);

    [LoggerMessage(EventId = 1601, Level = LogLevel.Warning,
        Message = "Mesh link to {PeerNodeId} lost ({Reason}); catch-up from {FromUtc:O}.")]
    public static partial void LinkLost(ILogger logger, string peerNodeId, MeshLinkEndReason reason, DateTime fromUtc);

    [LoggerMessage(EventId = 1602, Level = LogLevel.Information,
        Message = "Mesh link to {PeerNodeId} closed after NodeBye.")]
    public static partial void LinkClosedGracefully(ILogger logger, string peerNodeId);

    // The thumbprint names the certificate an operator has to look at; the certificate itself is never logged.
    [LoggerMessage(EventId = 1603, Level = LogLevel.Warning,
        Message = "Mesh TLS: refused the peer's certificate as {Purpose} ({Verdict}, thumbprint {Thumbprint}).")]
    public static partial void PeerCertificateRefused(ILogger logger, MeshCertificatePurpose purpose, MeshPeerVerdict verdict, string thumbprint);

    [LoggerMessage(EventId = 1604, Level = LogLevel.Warning,
        Message = "Mesh handshake with {PeerNodeId} refused: {Reason}.")]
    public static partial void HandshakeRefused(ILogger logger, string peerNodeId, string reason);

    [LoggerMessage(EventId = 1605, Level = LogLevel.Debug,
        Message = "Mesh dial to {PeerNodeId} failed.")]
    public static partial void DialFailed(ILogger logger, string peerNodeId, Exception exception);

    [LoggerMessage(EventId = 1606, Level = LogLevel.Error,
        Message = "Clock skew to mesh peer {PeerNodeId} is {SkewMs} ms, above the allowed {AllowedMs} ms; the catch-up margin on this node's clock grows by it.")]
    public static partial void ClockSkewExceeded(ILogger logger, string peerNodeId, long skewMs, int allowedMs);

    [LoggerMessage(EventId = 1607, Level = LogLevel.Information,
        Message = "Clock skew to mesh peer {PeerNodeId} is back within the allowed bound ({SkewMs} ms).")]
    public static partial void ClockSkewRecovered(ILogger logger, string peerNodeId, long skewMs);

    [LoggerMessage(EventId = 1608, Level = LogLevel.Warning,
        Message = "Mesh queue to {PeerNodeId} is full ({Capacity} frames); dropping the link.")]
    public static partial void QueueOverflow(ILogger logger, string peerNodeId, int capacity);

    [LoggerMessage(EventId = 1609, Level = LogLevel.Information,
        Message = "Mesh peer {PeerNodeId} is gone ({Reason}).")]
    public static partial void PeerGone(ILogger logger, string peerNodeId, string reason);

    [LoggerMessage(EventId = 1610, Level = LogLevel.Warning,
        Message = "Cluster membership refresh failed; keeping the previous peer list.")]
    public static partial void MembershipFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1611, Level = LogLevel.Information,
        Message = "Mesh left the cluster: NodeBye sent on {LinkCount} links.")]
    public static partial void Left(ILogger logger, int linkCount);

    [LoggerMessage(EventId = 1612, Level = LogLevel.Debug,
        Message = "Mesh link to {PeerNodeId}: peer last link_seq {PeerLastLinkSeq}, own last link_seq {OwnLastLinkSeq}.")]
    public static partial void LinkSequences(ILogger logger, string peerNodeId, ulong peerLastLinkSeq, ulong ownLastLinkSeq);

    [LoggerMessage(EventId = 1613, Level = LogLevel.Error,
        Message = "The cluster receiver threw; the event was not delivered locally.")]
    public static partial void ReceiverFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1614, Level = LogLevel.Warning,
        Message = "Mesh link to {PeerNodeId} had a link_seq gap; catch-up from {FromUtc:O} and re-establishing the link.")]
    public static partial void LinkGap(ILogger logger, string peerNodeId, DateTime fromUtc);

    [LoggerMessage(EventId = 1615, Level = LogLevel.Information,
        Message = "Mesh peer {PeerNodeId} unreachable while alive in cluster_nodes; periodic catch-up from {FromUtc:O}.")]
    public static partial void Unreachable(ILogger logger, string peerNodeId, DateTime fromUtc);

    [LoggerMessage(EventId = 1616, Level = LogLevel.Error,
        Message = "The mesh is enabled but no IMeshCertificateProvider is registered; the mesh does not start.")]
    public static partial void NoCertificateProvider(ILogger logger);

    [LoggerMessage(EventId = 1617, Level = LogLevel.Warning,
        Message = "Cluster heartbeat failed.")]
    public static partial void HeartbeatFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1619, Level = LogLevel.Debug,
        Message = "Mesh link to {PeerNodeId} failed in its {Loop} loop.")]
    public static partial void LinkFailed(ILogger logger, string peerNodeId, string loop, Exception exception);

    [LoggerMessage(EventId = 1618, Level = LogLevel.Warning,
        Message = "Removing this node from cluster_nodes failed.")]
    public static partial void RemoveFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1620, Level = LogLevel.Critical,
        Message = "The mesh {Loop} loop failed; the host stops.")]
    public static partial void LoopFaulted(ILogger logger, string loop, Exception exception);

    [LoggerMessage(EventId = 1621, Level = LogLevel.Error,
        Message = "The mesh maintenance (link heartbeats, link timeouts, periodic catch-up) of peer {PeerNodeId} failed; the next tick runs it again ({Suppressed} more since the last line).")]
    public static partial void MaintenanceFailed(ILogger logger, string peerNodeId, long suppressed, Exception exception);
}
