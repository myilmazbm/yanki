using Microsoft.Extensions.Logging;

namespace Yanki.Realtime.Diagnostics;

/// <summary>
/// Log messages of local delivery. None carries a message body, a token, or a user id together with a
/// conversation id; nothing is logged per message at Information or above (docs/m2-plan.md section 4).
/// </summary>
internal static partial class DeliveryLog
{
    [LoggerMessage(EventId = 1100, Level = LogLevel.Warning,
        Message = "Realtime connection {ConnectionId} outbound queue overflowed for one conversation; dropped {DroppedFrames} frames of it and requested a conversation resync.")]
    public static partial void ConversationOverflow(ILogger logger, Guid connectionId, int droppedFrames);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning,
        Message = "A sequencer gap fill from SQL failed; the conversation's local recipients were asked to resync.")]
    public static partial void GapFillFailed(ILogger logger, Exception? exception);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning,
        Message = "Loading a conversation's member list failed {Attempts} times; its pending events were answered with a resync.")]
    public static partial void MemberLoadFailed(ILogger logger, int attempts, Exception exception);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Information,
        Message = "Catch-up ({Trigger}) read {Messages} messages written since {FromUtc:O}.")]
    public static partial void CatchUpCompleted(ILogger logger, string trigger, long messages, DateTime fromUtc);

    [LoggerMessage(EventId = 1104, Level = LogLevel.Error,
        Message = "Catch-up ({Trigger}) gave up after {Attempts} failed reads; clients reconcile through /sync.")]
    public static partial void CatchUpFailed(ILogger logger, string trigger, int attempts, Exception exception);

    [LoggerMessage(EventId = 1105, Level = LogLevel.Error,
        Message = "Unhandled failure while delivering an event; the event was skipped.")]
    public static partial void DeliveryFailure(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1106, Level = LogLevel.Debug,
        Message = "A sequencer gap of {Missing} messages is beyond the fill limit; the conversation's local recipients were asked to resync.")]
    public static partial void GapTooLarge(ILogger logger, long missing);

    [LoggerMessage(EventId = 1107, Level = LogLevel.Error,
        Message = "Unhandled failure in the delivery sweep.")]
    public static partial void SweepFailure(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1108, Level = LogLevel.Warning,
        Message = "A conversation's member list took {DurationMs:F0} ms to load ({Trigger}, {Members} members); the conversation's later events waited behind it.")]
    public static partial void SlowMemberLoad(ILogger logger, double durationMs, string trigger, int members);
}
