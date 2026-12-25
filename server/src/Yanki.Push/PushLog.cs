using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;

namespace Yanki.Push;

/// <summary>
/// The log lines of push (5500–5599, docs/m5-plan.md P6). What an operator sees: counts, kinds, outcomes from closed sets,
/// status codes, the route and a job id. Never a subscription's address or keys, a header value, a payload, a key, or a
/// user, session or conversation id (who a push is for). Written with <see cref="LoggerMessage.Define{T1}(LogLevel, EventId, string)"/>
/// (the project carries no source generator).
/// </summary>
internal static class PushLog
{
    /// <summary>5500: this api node took over the push rule (Information).</summary>
    public const int RuleOwnedId = YankiLogEventIds.PushFirst;

    /// <summary>5501: this api node stopped running the push rule (Information).</summary>
    public const int RuleReleasedId = YankiLogEventIds.PushFirst + 1;

    /// <summary>5502: a pass of the rule failed; retried on the next tick (Warning).</summary>
    public const int RulePassFailedId = YankiLogEventIds.PushFirst + 2;

    /// <summary>5503: push is on but cannot work on this node (no key, no transport, unreadable key) (Warning, at most once a minute).</summary>
    public const int NotOperableId = YankiLogEventIds.PushFirst + 3;

    /// <summary>5504: a push service answered a refusal that is dropped, or the transport refused (Debug; always counted).</summary>
    public const int DroppedId = YankiLogEventIds.PushFirst + 4;

    /// <summary>5505: a subscription the push service called gone was removed (Debug; counted).</summary>
    public const int GoneId = YankiLogEventIds.PushFirst + 5;

    /// <summary>5506: the send queue or the delay queue was full; pushes were dropped (Warning, at most once a minute).</summary>
    public const int OverflowId = YankiLogEventIds.PushFirst + 6;

    // 5507 is retired (P25): a session's subscriptions are deleted in the revocation's own transaction, so no removal can
    // fail on its own. The id is not reused.

    /// <summary>5508: the web push key was replaced and every subscription removed (Warning; the verb).</summary>
    public const int KeyReplacedId = YankiLogEventIds.PushFirst + 8;

    /// <summary>5509: sending one push failed unexpectedly; it was dropped and the sender goes on (Warning, at most once a minute).</summary>
    public const int SendFailedId = YankiLogEventIds.PushFirst + 9;

    private static readonly Action<ILogger, string, Exception?> RuleOwnedLine = LoggerMessage.Define<string>(
        LogLevel.Information, new EventId(RuleOwnedId, "PushRuleOwned"),
        "This node runs the push rule now (route {Route}).");

    private static readonly Action<ILogger, Exception?> RuleReleasedLine = LoggerMessage.Define(
        LogLevel.Information, new EventId(RuleReleasedId, "PushRuleReleased"),
        "This node no longer runs the push rule; another api node takes it over.");

    private static readonly Action<ILogger, string, Exception?> RulePassFailedLine = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(RulePassFailedId, "PushRulePassFailed"),
        "A pass of the push rule failed ({ExceptionType}); retrying on the next tick.");

    private static readonly Action<ILogger, string, Exception?> NotOperableLine = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(NotOperableId, "PushNotOperable"),
        "Push is on but cannot send from this node: {Reason}. Run yanki doctor.");

    private static readonly Action<ILogger, string, string, int, Exception?> DroppedLine = LoggerMessage.Define<string, string, int>(
        LogLevel.Debug, new EventId(DroppedId, "PushDropped"),
        "A {Kind} push was dropped: {Outcome} (status {StatusCode}).");

    private static readonly Action<ILogger, Exception?> GoneLine = LoggerMessage.Define(
        LogLevel.Debug, new EventId(GoneId, "PushSubscriptionGone"),
        "The push service called a subscription gone; it was removed.");

    private static readonly Action<ILogger, string, long, Exception?> OverflowLine = LoggerMessage.Define<string, long>(
        LogLevel.Warning, new EventId(OverflowId, "PushOverflow"),
        "The push {Queue} queue is full: {Dropped} pushes dropped since the last line.");

    private static readonly Action<ILogger, int, Exception?> KeyReplacedLine = LoggerMessage.Define<int>(
        LogLevel.Warning, new EventId(KeyReplacedId, "PushKeyReplaced"),
        "The web push key was replaced; {Removed} subscriptions were removed and their browsers subscribe again.");

    private static readonly Action<ILogger, string, string, Exception?> SendFailedLine = LoggerMessage.Define<string, string>(
        LogLevel.Warning, new EventId(SendFailedId, "PushSendFailed"),
        "Sending a {Kind} push failed unexpectedly ({ExceptionType}); it was dropped and the sender goes on.");

    public static void RuleOwned(ILogger logger, string route) => RuleOwnedLine(logger, route, null);

    public static void RuleReleased(ILogger logger) => RuleReleasedLine(logger, null);

    public static void RulePassFailed(ILogger logger, Exception exception)
    {
        string type = exception.GetType().Name;
        RulePassFailedLine(logger, type, null);
    }

    public static void NotOperable(ILogger logger, string reason) => NotOperableLine(logger, reason, null);

    public static void Dropped(ILogger logger, string kind, string outcome, int statusCode) => DroppedLine(logger, kind, outcome, statusCode, null);

    public static void Gone(ILogger logger) => GoneLine(logger, null);

    public static void Overflow(ILogger logger, string queue, long dropped) => OverflowLine(logger, queue, dropped, null);

    public static void KeyReplaced(ILogger logger, int removed) => KeyReplacedLine(logger, removed, null);

    /// <summary>The exception's type only: its message could carry a push's address.</summary>
    public static void SendFailed(ILogger logger, string kind, Exception exception)
    {
        string type = exception.GetType().Name;
        SendFailedLine(logger, kind, type, null);
    }
}
