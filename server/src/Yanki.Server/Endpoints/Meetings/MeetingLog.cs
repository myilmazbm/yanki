namespace Yanki.Server.Endpoints.Meetings;

/// <summary>
/// Log lines of the meeting routes and of the membership step (P19), event ids 5200–5299 (docs/m5-plan.md P6). Call ids,
/// conversation ids, counts and exception type names only: never a link secret, a title, a token, or a person together
/// with a call or a conversation.
/// </summary>
internal static partial class MeetingLog
{
    [LoggerMessage(EventId = 5200, Level = LogLevel.Warning,
        Message = "Call {CallId}: a host's mute did not reach the media node ({Error}); answered 503 media_unavailable.")]
    public static partial void MuteFailed(ILogger logger, Guid callId, string error);

    [LoggerMessage(EventId = 5201, Level = LogLevel.Warning,
        Message = "Conversation {ConversationId}: the membership step's queue is full; {Count} people who left are not taken out of its live call by this node.")]
    public static partial void LeaveQueueFull(ILogger logger, Guid conversationId, int count);

    [LoggerMessage(EventId = 5202, Level = LogLevel.Information,
        Message = "Call {CallId}: {Count} people who stopped being members of its conversation were taken out of the call.")]
    public static partial void LeaversRemoved(ILogger logger, Guid callId, int count);

    [LoggerMessage(EventId = 5203, Level = LogLevel.Warning,
        Message = "Conversation {ConversationId}: taking people who left out of its live call failed ({Error}) after {Attempts} attempts.")]
    public static partial void LeaversFailed(ILogger logger, Guid conversationId, string error, int attempts);

    [LoggerMessage(EventId = 5204, Level = LogLevel.Information,
        Message = "The reconciliation took {Count} of {Found} people who are no longer members of their call's conversation out of the call (P19's backstop).")]
    public static partial void BackstopTookOut(ILogger logger, int count, int found);

    [LoggerMessage(EventId = 5205, Level = LogLevel.Warning,
        Message = "Call {CallId}: the reconciliation could not take a former member out ({Error}); the next pass tries again.")]
    public static partial void BackstopFailed(ILogger logger, Guid callId, string error);

    [LoggerMessage(EventId = 5206, Level = LogLevel.Warning,
        Message = "The reconciliation could not read the former members still in calls ({Error}); the pass goes on and the next one reads again.")]
    public static partial void BackstopReadFailed(ILogger logger, string error);
}
