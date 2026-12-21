using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;

namespace Yanki.Server.CallJobs;

/// <summary>
/// The call jobs' log lines (5100–5199, the lead's P6). Call ids, node names, job names, counts and closed-set reasons
/// only: never a user id, a token, a key or a room's TURN password.
/// </summary>
internal static partial class CallJobsLog
{
    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 0, Level = LogLevel.Warning,
        Message = "The call job pass '{Job}' failed; the chain goes on with the next pass.")]
    public static partial void PassFailed(ILogger logger, string job, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 1, Level = LogLevel.Warning,
        Message = "The call job pass '{Job}' ran past its budget of {BudgetMs} ms and was stopped; the chain goes on with the next pass.")]
    public static partial void PassOverran(ILogger logger, string job, long budgetMs);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 2, Level = LogLevel.Information,
        Message = "The call job chain '{Job}' had {Count} pass(es) whose node stopped answering; another node takes them over.")]
    public static partial void StaleReleased(ILogger logger, string job, int count);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 3, Level = LogLevel.Debug,
        Message = "Ring pass: {Expired} call(s) rung out at their deadline.")]
    public static partial void RingPass(ILogger logger, int expired);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 4, Level = LogLevel.Information,
        Message = "Media node '{Node}': {Count} room(s) that are no call of ours were left alone.")]
    public static partial void ForeignRooms(ILogger logger, string node, int count);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 5, Level = LogLevel.Information,
        Message = "Media node '{Node}' did not answer the reconciliation's listing ({Error}); its calls are left to the placement and the health probe.")]
    public static partial void ListingFailed(ILogger logger, string node, string error);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 6, Level = LogLevel.Information,
        Message = "Call {CallId}: its room was gone from media node '{Node}'; the room was made again ({Outcome}).")]
    public static partial void RoomRecreated(ILogger logger, Guid callId, string node, string outcome);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 7, Level = LogLevel.Information,
        Message = "Media node '{Node}': the room of call {CallId} was deleted ({Reason}).")]
    public static partial void RoomDeleted(ILogger logger, string node, Guid callId, string reason);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 8, Level = LogLevel.Warning,
        Message = "Call {CallId}: its card could not be written now ({Error}); the card's recovery tries again.")]
    public static partial void CardFailed(ILogger logger, Guid callId, string error);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 9, Level = LogLevel.Debug,
        Message = "Reconciliation pass: {Calls} live call(s), {Nodes} node(s) listed, {Differences} difference(s) reported, {Cards} card(s) recovered.")]
    public static partial void ReconcilePass(ILogger logger, int calls, int nodes, int differences, int cards);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 10, Level = LogLevel.Warning,
        Message = "Call {CallId}: a difference with media node '{Node}' could not be applied ({Error}); the next pass tries again.")]
    public static partial void DifferenceFailed(ILogger logger, Guid callId, string node, string error);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 11, Level = LogLevel.Warning,
        Message = "Call {CallId}: the ring pass could not handle it ({Error}); the other calls went on and the next pass tries again.")]
    public static partial void RingCallFailed(ILogger logger, Guid callId, string error);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 12, Level = LogLevel.Warning,
        Message = "Call {CallId}: the reconciliation could not end the seat of a session that ended ({Error}); the next pass tries again.")]
    public static partial void SessionEndedFailed(ILogger logger, Guid callId, string error);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 13, Level = LogLevel.Warning,
        Message = "Call {CallId}: a viewer's connection on media node '{Node}' could publish; publishing was switched off (an old publisher's token?).")]
    public static partial void ViewerCouldPublish(ILogger logger, Guid callId, string node);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 14, Level = LogLevel.Information,
        Message = "Call {CallId}: never placed and older than its placement can take; ended as failed (announced to nobody).")]
    public static partial void UnplacedEnded(ILogger logger, Guid callId);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 15, Level = LogLevel.Information,
        Message = "Call {CallId}: its room was gone from media node '{Node}' when a client asked where the call is; the room was made again on '{Placed}'.")]
    public static partial void LocateRoomRecreated(ILogger logger, Guid callId, string node, string placed);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 16, Level = LogLevel.Warning,
        Message = "Call {CallId}: the reconciliation could not end a call that was never placed ({Error}); the next pass tries again.")]
    public static partial void UnplacedEndFailed(ILogger logger, Guid callId, string error);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 17, Level = LogLevel.Information,
        Message = "The call jobs rest on this node: no media node is configured and no call is ringing or live; they look again every {CheckSeconds} s.")]
    public static partial void Resting(ILogger logger, int checkSeconds);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 18, Level = LogLevel.Information,
        Message = "The call jobs run on this node without a media node configured: a call is ringing or live and is brought to its end.")]
    public static partial void RunningForLiveCalls(ILogger logger);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 19, Level = LogLevel.Information,
        Message = "Call {CallId}: a seat whose media had been gone for {GraceSeconds} s or more was found left (P48).")]
    public static partial void MediaGoneEnded(ILogger logger, Guid callId, long graceSeconds);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 20, Level = LogLevel.Warning,
        Message = "Call {CallId}: the reconciliation could not end a seat whose media had stayed gone ({Error}); the next pass tries again.")]
    public static partial void MediaGoneFailed(ILogger logger, Guid callId, string error);

    [LoggerMessage(EventId = YankiLogEventIds.CallJobsFirst + 21, Level = LogLevel.Warning,
        Message = "The reconciliation stopped comparing media nodes after its share of {ShareMs} ms ({NodesLeft} node(s) not compared); the seats whose media stayed gone are judged anyway, the next pass compares again.")]
    public static partial void NodesShareUsed(ILogger logger, long shareMs, int nodesLeft);
}

/// <summary>
/// The call jobs' instruments (meter <see cref="MeterName"/>). Every tag comes from a closed set: <c>job</c>
/// (<c>ring</c>, <c>reconcile</c>, <c>announce</c>), <c>result</c> and <c>action</c> below. No call, node, room or person is ever a tag.
/// </summary>
public sealed class CallJobsMetrics : IDisposable
{
    /// <summary>The meter's name.</summary>
    public const string MeterName = Core.Diagnostics.YankiInstruments.Meters.CallJobs;

    /// <summary>
    /// Counter, <c>{pass}</c>: passes by <c>job</c> and <c>result</c> (<c>ok</c>, <c>failed</c>, <c>overrun</c>). The job
    /// <c>announce</c> is each api node's own ring announcer (P70; see <see cref="Actions"/>).
    /// </summary>
    public const string Passes = "yanki.calls.jobs.passes";

    /// <summary>
    /// Counter, <c>{action}</c>: what the passes did, by <c>action</c> (<c>ring_expired</c>, <c>reannounced</c>,
    /// <c>ring_stop_told</c>, <c>ring_failed</c>, <c>joined</c>, <c>absent</c>, <c>session_ended</c>, <c>room_recreated</c>,
    /// <c>room_deleted</c>, <c>foreign_room</c>, <c>viewer_publish_off</c>, <c>unplaced_ended</c>, <c>media_gone</c>).
    /// <c>reannounced</c> and <c>ring_stop_told</c> come from each api node's own ring announcer in <c>Yanki.Realtime</c>
    /// (P70; the same instrument, created there on this meter): per node, the person hints that node sent to its own
    /// connections, and the stops it told.
    /// </summary>
    public const string Actions = "yanki.calls.jobs.actions";

    /// <summary>Counter, <c>{card}</c>: call card writes by <c>result</c> (<c>written</c>, <c>repeated</c>, <c>none</c>, <c>failed</c>).</summary>
    public const string Cards = "yanki.calls.cards";

    private readonly Meter _meter;
    private readonly Counter<long> _passes;
    private readonly Counter<long> _actions;
    private readonly Counter<long> _cards;

    /// <summary>Creates the instruments.</summary>
    public CallJobsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(MeterName);
        _passes = _meter.CreateCounter<long>(Passes, "{pass}", "Call job passes, by job and result.");
        _actions = _meter.CreateCounter<long>(Actions, "{action}", "What the call job passes did, by action.");
        _cards = _meter.CreateCounter<long>(Cards, "{card}", "Call card writes, by result.");
    }

    /// <summary>One pass ended.</summary>
    public void Pass(string job, string result) =>
        _passes.Add(1, new KeyValuePair<string, object?>("job", job), new KeyValuePair<string, object?>("result", result));

    /// <summary>A pass did <paramref name="count"/> of <paramref name="action"/>.</summary>
    public void Action(string action, int count = 1)
    {
        if (count > 0)
        {
            _actions.Add(count, new KeyValuePair<string, object?>("action", action));
        }
    }

    /// <summary>One card write ended.</summary>
    public void Card(string result) => _cards.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();
}
