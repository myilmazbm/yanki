using Microsoft.Extensions.Logging;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// Log lines of the inbound pipeline. Never a message body, a token or a (user, conversation) pair;
/// nothing per message at Information or above (docs/m2-plan.md section 4, common rules).
/// </summary>
internal static partial class InboundLog
{
    [LoggerMessage(EventId = 2101, Level = LogLevel.Error,
        Message = "Connection {ConnectionId}: the {RequestType} request failed unexpectedly; answered INTERNAL.")]
    public static partial void RequestFailed(ILogger logger, Guid connectionId, string requestType, Exception exception);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Debug,
        Message = "Connection {ConnectionId}: the {RequestType} request hit a transient backend failure; answered UNAVAILABLE.")]
    public static partial void RequestUnavailable(ILogger logger, Guid connectionId, string requestType, Exception exception);

    [LoggerMessage(EventId = 2103, Level = LogLevel.Warning,
        Message = "Connection {ConnectionId}: the resume replay read failed; the client was told to resync.")]
    public static partial void ReplayReadFailed(ILogger logger, Guid connectionId, Exception exception);

    [LoggerMessage(EventId = 2104, Level = LogLevel.Error,
        Message = "Connection {ConnectionId}: the resume replay failed unexpectedly.")]
    public static partial void ReplayFailed(ILogger logger, Guid connectionId, Exception exception);

    [LoggerMessage(EventId = 2105, Level = LogLevel.Warning,
        Message = "No live delivery (IHubDelivery) is registered: connections get Welcome but no live events and no resume replay.")]
    public static partial void NoLiveDelivery(ILogger logger);
}
