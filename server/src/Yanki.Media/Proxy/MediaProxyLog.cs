using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;

namespace Yanki.Media.Proxy;

/// <summary>
/// The signalling proxy's log lines (5400–5499). What an operator sees of a media connection: the node's configured
/// name, the route (one of four constants), the status, the outcome and the duration; never the address's query (the
/// token, <c>join_request</c>), a header value, a node name a client made up, or an exception's message (only its type
/// and, for a socket, its error code). The category is <c>Yanki.Media.Proxy.MediaSignalProxy</c>.
/// </summary>
internal static partial class MediaProxyLog
{
    /// <summary>5400: a request the proxy answered itself (Debug; counted by reason in any case).</summary>
    public const int RefusedId = YankiLogEventIds.MediaProxyFirst;

    /// <summary>5401: a proxied signalling WebSocket ended (Information).</summary>
    public const int ConnectionEndedId = YankiLogEventIds.MediaProxyFirst + 1;

    /// <summary>5402: a forwarded request whose media node failed (Warning, at most one line a minute per node).</summary>
    public const int UpstreamFailedId = YankiLogEventIds.MediaProxyFirst + 2;

    /// <summary>5403: the node's key cannot be had, requests answered 503 (Warning, at most one line a minute per node).</summary>
    public const int KeyUnavailableId = YankiLogEventIds.MediaProxyFirst + 3;

    /// <summary>5404: a validation request was forwarded (Debug).</summary>
    public const int ValidationForwardedId = YankiLogEventIds.MediaProxyFirst + 4;

    /// <summary>5405: the drain began and closes this node's proxied WebSockets (Information, once per stop).</summary>
    public const int DrainClosingId = YankiLogEventIds.MediaProxyFirst + 5;

    [LoggerMessage(EventId = RefusedId, Level = LogLevel.Debug,
        Message = "Media signalling request refused: node {Node}, route {Route}, reason {Reason}, answered {StatusCode}.")]
    public static partial void Refused(ILogger logger, string node, string route, string reason, int statusCode);

    [LoggerMessage(EventId = ConnectionEndedId, Level = LogLevel.Information,
        Message = "Media signalling connection ended: node {Node}, route {Route}, outcome {Outcome}, after {ElapsedMs} ms.")]
    public static partial void ConnectionEnded(ILogger logger, string node, string route, string outcome, long elapsedMs);

    [LoggerMessage(EventId = UpstreamFailedId, Level = LogLevel.Warning,
        Message = "Media node {Node} failed a signalling request: route {Route}, error {Error} ({ExceptionType}, socket error {SocketError}), answered {StatusCode} after {ElapsedMs} ms; {Suppressed} more failures of this node since the last line.")]
    public static partial void UpstreamFailed(
        ILogger logger, string node, string route, string error, string exceptionType, string socketError, int statusCode, long elapsedMs, long suppressed);

    [LoggerMessage(EventId = KeyUnavailableId, Level = LogLevel.Warning,
        Message = "Media node {Node}'s API key cannot be read on this node ({Reason}): its signalling requests are answered 503 and never forwarded. Set the key with the media key command; {Suppressed} more since the last line.")]
    public static partial void KeyUnavailable(ILogger logger, string node, string reason, long suppressed);

    [LoggerMessage(EventId = ValidationForwardedId, Level = LogLevel.Debug,
        Message = "Media signalling validation forwarded: node {Node}, route {Route}, status {StatusCode}, outcome {Outcome}, after {ElapsedMs} ms.")]
    public static partial void ValidationForwarded(ILogger logger, string node, string route, int statusCode, string outcome, long elapsedMs);

    [LoggerMessage(EventId = DrainClosingId, Level = LogLevel.Information,
        Message = "Draining: closing {Count} proxied media signalling connections; their clients resume through another node.")]
    public static partial void DrainClosing(ILogger logger, long count);
}
