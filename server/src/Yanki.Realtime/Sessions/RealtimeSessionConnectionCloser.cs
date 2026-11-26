using System.Collections.Concurrent;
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
/// <para>One pass over the node's connections per call, with a set lookup per connection and no
/// allocation. Revocations are rare and the caller batches one poll's worth of sessions into one
/// call, so this stays off every hot path. A per-session index in the registry (m1-sessions) would
/// only change the lookup here; the frame and the close code do not change.</para>
/// <para>Handshake race: a connection whose authenticator call is still running has no principal
/// yet, so the scan cannot see it, and the poll that reported the session will not report it again.
/// Every ended session is therefore also recorded for <see cref="EndedSessionRetention"/>, and the
/// handshake checks <see cref="HasEnded"/> right after attaching the principal. This method records
/// before it scans and the handshake attaches before it checks, each with a full fence in between,
/// so for any interleaving either the scan sees the principal or the handshake sees the record.</para>
/// </remarks>
internal sealed partial class RealtimeSessionConnectionCloser(
    ConnectionRegistry registry,
    RealtimeMetrics metrics,
    TimeProvider timeProvider,
    ILogger<RealtimeSessionConnectionCloser> logger) : ISessionConnectionCloser
{
    /// <summary>Diagnostic message for <see cref="SessionEndReason.Revoked"/>.</summary>
    internal const string RevokedMessage = "The session has been revoked.";

    /// <summary>Diagnostic message for <see cref="SessionEndReason.Expired"/>.</summary>
    internal const string ExpiredMessage = "The session has expired.";

    /// <summary>
    /// How long an ended session is remembered for in-flight handshakes. Far longer than any bounded
    /// authenticator call; a handshake that outlives it was cancelled long ago.
    /// </summary>
    internal static readonly TimeSpan EndedSessionRetention = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, long> _ended = new();

    /// <inheritdoc />
    public int CloseSessions(IReadOnlySet<Guid> sessionIds, SessionEndReason reason)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        if (sessionIds.Count == 0)
        {
            return 0;
        }

        long now = timeProvider.GetUtcNow().UtcTicks;
        PruneEnded(now);
        foreach (Guid sessionId in sessionIds)
        {
            _ended[sessionId] = now;
        }

        // Pairs with the fence in the handshake (see remarks).
        Interlocked.MemoryBarrier();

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

    /// <summary>Whether <paramref name="sessionId"/> ended within <see cref="EndedSessionRetention"/>. Lock-free; cheap when nothing ended.</summary>
    internal bool HasEnded(Guid sessionId)
    {
        if (_ended.IsEmpty || !_ended.TryGetValue(sessionId, out long endedAt))
        {
            return false;
        }

        return timeProvider.GetUtcNow().UtcTicks - endedAt < EndedSessionRetention.Ticks;
    }

    private void PruneEnded(long now)
    {
        foreach (KeyValuePair<Guid, long> entry in _ended)
        {
            if (now - entry.Value >= EndedSessionRetention.Ticks)
            {
                _ended.TryRemove(entry);
            }
        }
    }

    [LoggerMessage(EventId = 1101, Level = LogLevel.Information,
        Message = "Session end ({Reason}) for {SessionCount} session(s) closed {ConnectionCount} connection(s) on this node.")]
    private static partial void LogSessionsClosed(ILogger logger, int sessionCount, int connectionCount, SessionEndReason reason);
}
