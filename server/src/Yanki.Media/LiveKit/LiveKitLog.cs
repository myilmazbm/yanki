using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;

namespace Yanki.Media.LiveKit;

/// <summary>
/// The LiveKit integration's log lines (5300–5399): node names, method names, call ids, reasons from closed sets, status
/// codes, counts and exception type names. Never a key, a secret, a token, a webhook body or header, a signalling
/// address with its query, an exception message, or a user id together with a room or a call.
/// </summary>
internal static partial class LiveKitLog
{
    /// <summary>5300: a media node became healthy (Information).</summary>
    public const int NodeHealthyId = YankiLogEventIds.LiveKitFirst;

    /// <summary>5301: a media node became unhealthy (Warning): new calls go elsewhere, its calls move when asked.</summary>
    public const int NodeUnhealthyId = YankiLogEventIds.LiveKitFirst + 1;

    /// <summary>5302: a room service call failed (Warning, at most one line a minute per node).</summary>
    public const int RoomServiceFailedId = YankiLogEventIds.LiveKitFirst + 2;

    /// <summary>5303: a webhook request was refused (Warning, at most one line a minute per node and reason).</summary>
    public const int WebhookRefusedId = YankiLogEventIds.LiveKitFirst + 3;

    /// <summary>5304: a webhook event could not be queued, the queue is full (Warning, at most one line a minute).</summary>
    public const int WebhookQueueFullId = YankiLogEventIds.LiveKitFirst + 4;

    /// <summary>5305: handling a webhook event failed (Warning, at most one line a minute; the reconciliation repairs).</summary>
    public const int WebhookEventFailedId = YankiLogEventIds.LiveKitFirst + 5;

    /// <summary>5306: no healthy media node could take a call (Warning, at most one line a minute).</summary>
    public const int NoHealthyNodeId = YankiLogEventIds.LiveKitFirst + 6;

    /// <summary>5307: a call's room moved to another node (Information).</summary>
    public const int RoomMovedId = YankiLogEventIds.LiveKitFirst + 7;

    /// <summary>5308: a room left behind by a move could not be deleted (Debug; the reconciliation deletes ghost rooms).</summary>
    public const int RoomLeftBehindId = YankiLogEventIds.LiveKitFirst + 8;

    [LoggerMessage(EventId = NodeHealthyId, Level = LogLevel.Information,
        Message = "Media node {Node} is healthy: it answers the room service with its key.")]
    public static partial void NodeHealthy(ILogger logger, string node);

    [LoggerMessage(EventId = NodeUnhealthyId, Level = LogLevel.Warning,
        Message = "Media node {Node} is unhealthy ({Reason}): new calls are placed on other nodes, and its calls move to another node when their clients ask.")]
    public static partial void NodeUnhealthy(ILogger logger, string node, string reason);

    [LoggerMessage(EventId = RoomServiceFailedId, Level = LogLevel.Warning,
        Message = "Media node {Node} failed a room service call: method {Method}, failure {Failure}, status {StatusCode} ({ExceptionType}); {Suppressed} more failures of this node since the last line.")]
    public static partial void RoomServiceFailed(
        ILogger logger, string node, string method, string failure, int statusCode, string exceptionType, long suppressed);

    [LoggerMessage(EventId = WebhookRefusedId, Level = LogLevel.Warning,
        Message = "A media webhook request for node {Node} was refused ({Reason}), answered {StatusCode}; {Suppressed} more since the last line.")]
    public static partial void WebhookRefused(ILogger logger, string node, string reason, int statusCode, long suppressed);

    [LoggerMessage(EventId = WebhookQueueFullId, Level = LogLevel.Warning,
        Message = "A media webhook event of node {Node} was not taken: the queue is full; answered 503 so the media node retries; {Suppressed} more since the last line.")]
    public static partial void WebhookQueueFull(ILogger logger, string node, long suppressed);

    [LoggerMessage(EventId = WebhookEventFailedId, Level = LogLevel.Warning,
        Message = "A media webhook event ({Event}) of node {Node} for call {CallId} failed ({ExceptionType}); the reconciliation repairs it; {Suppressed} more since the last line.")]
    public static partial void WebhookEventFailed(ILogger logger, string @event, string node, Guid callId, string exceptionType, long suppressed);

    [LoggerMessage(EventId = NoHealthyNodeId, Level = LogLevel.Warning,
        Message = "No healthy media node could take a call ({Configured} configured): calls answer 503; chat is not affected; {Suppressed} more since the last line.")]
    public static partial void NoHealthyNode(ILogger logger, int configured, long suppressed);

    [LoggerMessage(EventId = RoomMovedId, Level = LogLevel.Information,
        Message = "Call {CallId}'s room moved from media node {From} to {To}.")]
    public static partial void RoomMoved(ILogger logger, Guid callId, string from, string to);

    [LoggerMessage(EventId = RoomLeftBehindId, Level = LogLevel.Debug,
        Message = "Call {CallId}'s room on media node {Node} was not deleted ({ExceptionType}); the reconciliation deletes it when the node answers again.")]
    public static partial void RoomLeftBehind(ILogger logger, Guid callId, string node, string exceptionType);
}
