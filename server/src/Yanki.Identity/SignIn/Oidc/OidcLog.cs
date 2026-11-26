using Microsoft.Extensions.Logging;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// Log messages of the OIDC sign-in. Only ids, reasons and exception type names: never a token, an
/// authorization or hand-over code, a state or nonce value, a claim value or a personal name.
/// </summary>
internal static partial class OidcLog
{
    [LoggerMessage(EventId = 2301, Level = LogLevel.Information, Message = "OIDC sign-in is available on this node.")]
    public static partial void Available(ILogger logger);

    [LoggerMessage(EventId = 2302, Level = LogLevel.Warning, Message = "{Problem}")]
    public static partial void Disabled(ILogger logger, string problem);

    [LoggerMessage(EventId = 2311, Level = LogLevel.Debug, Message = "OIDC request answered with 503: {Problem}")]
    public static partial void RefusedWhileDisabled(ILogger logger, string problem);

    [LoggerMessage(EventId = 2303, Level = LogLevel.Information,
        Message = "OIDC sign-in started for source {SourceId} (native client: {Native}).")]
    public static partial void Started(ILogger logger, Guid sourceId, bool native);

    [LoggerMessage(EventId = 2304, Level = LogLevel.Information,
        Message = "OIDC sign-in succeeded for user {UserId} through source {SourceId} (native client: {Native}).")]
    public static partial void Succeeded(ILogger logger, Guid userId, Guid sourceId, bool native);

    [LoggerMessage(EventId = 2305, Level = LogLevel.Warning,
        Message = "OIDC sign-in refused for source {SourceId}: {Failure} {Detail}")]
    public static partial void Refused(ILogger logger, Guid? sourceId, OidcFailure failure, string? detail);

    [LoggerMessage(EventId = 2306, Level = LogLevel.Information, Message = "OIDC hand-over redeemed for user {UserId}.")]
    public static partial void Redeemed(ILogger logger, Guid userId);

    [LoggerMessage(EventId = 2307, Level = LogLevel.Warning, Message = "OIDC hand-over redemption refused: {Reason}.")]
    public static partial void RedeemRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 2308, Level = LogLevel.Error,
        Message = "OIDC browser sign-in for user {UserId}: the sign-in completer did not set the session cookie; the sign-in was not completed.")]
    public static partial void CookieNotSet(ILogger logger, Guid userId);

    [LoggerMessage(EventId = 2312, Level = LogLevel.Error,
        Message = "OIDC sign-in for source {SourceId} failed: {ExceptionType}.")]
    public static partial void Failed(ILogger logger, Guid sourceId, string exceptionType);

    [LoggerMessage(EventId = 2313, Level = LogLevel.Warning,
        Message = "Writing the OIDC audit entry {Action} failed: {ExceptionType}.")]
    public static partial void AuditFailed(ILogger logger, string action, string exceptionType);

    [LoggerMessage(EventId = 2309, Level = LogLevel.Debug, Message = "Deleted {Count} expired sign-in hand-over code(s).")]
    public static partial void Purged(ILogger logger, int count);

    [LoggerMessage(EventId = 2310, Level = LogLevel.Warning,
        Message = "Deleting expired sign-in hand-over codes failed: {ExceptionType}; retrying at the next interval.")]
    public static partial void PurgeFailed(ILogger logger, string exceptionType);
}
