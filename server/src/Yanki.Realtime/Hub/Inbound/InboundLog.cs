using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// Log lines of the inbound pipeline. Never a message body, a token or a (user, conversation) pair;
/// nothing per message at Information or above (docs/m2-plan.md section 4, common rules).
/// </summary>
internal static partial class InboundLog
{
    [LoggerMessage(EventId = YankiLogEventIds.HubFirst + 1, Level = LogLevel.Error,
        Message = "Connection {ConnectionId}: the {RequestType} request failed unexpectedly; answered INTERNAL.")]
    public static partial void RequestFailed(ILogger logger, Guid connectionId, string requestType, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.HubFirst + 2, Level = LogLevel.Warning,
        Message = "Connection {ConnectionId}: the resume replay read failed; the client was told to resync.")]
    public static partial void ReplayReadFailed(ILogger logger, Guid connectionId, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.HubFirst + 3, Level = LogLevel.Error,
        Message = "Connection {ConnectionId}: the resume replay failed unexpectedly.")]
    public static partial void ReplayFailed(ILogger logger, Guid connectionId, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.HubFirst + 4, Level = LogLevel.Warning,
        Message = "No live delivery (IHubDelivery) is registered: connections get Welcome but no live events and no resume replay.")]
    public static partial void NoLiveDelivery(ILogger logger);

    [LoggerMessage(EventId = YankiLogEventIds.HubFirst + 5, Level = LogLevel.Warning,
        Message = "Yanki:Realtime:ReplayMaxConcurrentReads is set but no longer read; the catch-up bound is Yanki:Realtime:CatchUpMaxConcurrentReads (now {Bound}), which also covers /sync and /changes.")]
    public static partial void RemovedReplayReadBound(ILogger logger, int bound);
}
