using Microsoft.Extensions.Logging;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>
/// Log messages of the sessions area (event ids 2100–2199). Only ids, counts and reasons: never a
/// token, its hash, a cookie, a client address or a user name.
/// </summary>
internal static partial class SessionsLog
{
    [LoggerMessage(EventId = 2100, Level = LogLevel.Information,
        Message = "Session {SessionId} issued for user {UserId} ({AuthMethod}).")]
    public static partial void SessionIssued(ILogger logger, Guid sessionId, Guid userId, SessionAuthMethod authMethod);

    [LoggerMessage(EventId = 2101, Level = LogLevel.Information,
        Message = "Session {SessionId} revoked ({Reason}).")]
    public static partial void SessionRevoked(ILogger logger, Guid sessionId, SessionRevocationReason reason);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Information,
        Message = "{Count} session(s) of user {UserId} revoked ({Reason}).")]
    public static partial void UserSessionsRevoked(ILogger logger, int count, Guid userId, SessionRevocationReason reason);

    [LoggerMessage(EventId = 2103, Level = LogLevel.Warning,
        Message = "The session end poll failed; cached sessions are not used until it succeeds again.")]
    public static partial void EndPollFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2104, Level = LogLevel.Information,
        Message = "The session end poll succeeded again after {FailureCount} failure(s).")]
    public static partial void EndPollRecovered(ILogger logger, int failureCount);

    [LoggerMessage(EventId = 2105, Level = LogLevel.Debug,
        Message = "Session end poll: {RevokedCount} revoked, {ExpiredCount} expired.")]
    public static partial void EndPollReported(ILogger logger, int revokedCount, int expiredCount);

    [LoggerMessage(EventId = 2106, Level = LogLevel.Warning,
        Message = "Writing session activity failed; the sessions are written again on their next use.")]
    public static partial void ActivityWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2107, Level = LogLevel.Information,
        Message = "Session sweep deleted {Count} ended session(s).")]
    public static partial void SweepCompleted(ILogger logger, int count);

    [LoggerMessage(EventId = 2108, Level = LogLevel.Warning,
        Message = "The session sweep failed; it runs again at the next interval.")]
    public static partial void SweepFailed(ILogger logger, Exception exception);

    /// <summary>
    /// Warning for an exception the lookup expects from SQL (<see cref="DependencyFailures.IsExpectedFromSql"/>), Error for
    /// any other (m4-closing-debts, D1); one event id, its level given per call.
    /// </summary>
    [LoggerMessage(EventId = 2109,
        Message = "Session lookup is temporarily unavailable; the request is answered 503.")]
    public static partial void LookupUnavailable(ILogger logger, LogLevel level, Exception exception);

    /// <summary>
    /// <see cref="LookupUnavailable(ILogger, LogLevel, Exception)"/> at the level the exception calls for.
    /// </summary>
    public static void LookupUnavailable(ILogger logger, Exception exception)
    {
        LogLevel level = DependencyFailures.LevelOf(DependencyFailures.IsExpectedFromSql(exception));
        LookupUnavailable(logger, level, exception);
    }

    [LoggerMessage(EventId = 2110, Level = LogLevel.Debug,
        Message = "Session cookie ignored on {Method}: the request's Origin is not allowed.")]
    public static partial void CookieOriginRefused(ILogger logger, string method);
}
