using Microsoft.Extensions.Logging;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Sessions;

/// <summary>
/// Realtime side of session revocation and expiry: the one place that turns "this session ended"
/// into the wire sequence <c>docs/protocol.md</c> defines, <c>Error{UNAUTHENTICATED}</c> without a
/// <c>rid</c> followed by close 1008.
/// </summary>
/// <remarks>
/// One pass over the node's connections per call, with a set lookup per connection and no
/// allocation. Revocations are rare and the caller batches one poll's worth of sessions into one
/// call, so this stays off every hot path. If a per-session index is ever added to the registry,
/// only the lookup here changes; the frame and the close code do not.
/// </remarks>
internal sealed partial class RealtimeSessionConnectionCloser(
    ConnectionRegistry registry,
    RealtimeMetrics metrics,
    ILogger<RealtimeSessionConnectionCloser> logger) : ISessionConnectionCloser
{
    /// <summary>Diagnostic message for <see cref="SessionEndReason.Revoked"/>.</summary>
    internal const string RevokedMessage = "The session has been revoked.";

    /// <summary>Diagnostic message for <see cref="SessionEndReason.Expired"/>.</summary>
    internal const string ExpiredMessage = "The session has expired.";

    /// <inheritdoc />
    public int CloseSessions(IReadOnlySet<Guid> sessionIds, SessionEndReason reason)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        if (sessionIds.Count == 0)
        {
            return 0;
        }

        string message = reason == SessionEndReason.Expired ? ExpiredMessage : RevokedMessage;
        int closed = 0;

        foreach (ClientConnection connection in registry.EnumerateConnections())
        {
            if (connection.Principal is not { } principal ||
                connection.IsClosing ||
                !sessionIds.Contains(principal.SessionId))
            {
                continue;
            }

            metrics.ErrorRaised(ErrorCode.Unauthenticated);
            connection.SendThenClose(
                ServerFrames.Error(ErrorCode.Unauthenticated, message),
                RealtimeCloseCodes.PolicyViolation,
                nameof(ErrorCode.Unauthenticated));
            closed++;
        }

        LogSessionsClosed(logger, sessionIds.Count, closed, reason);
        return closed;
    }

    [LoggerMessage(EventId = 1101, Level = LogLevel.Information,
        Message = "Session end ({Reason}) for {SessionCount} session(s) closed {ConnectionCount} connection(s) on this node.")]
    private static partial void LogSessionsClosed(ILogger logger, int sessionCount, int connectionCount, SessionEndReason reason);
}
