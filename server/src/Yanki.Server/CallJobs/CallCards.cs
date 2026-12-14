using Yanki.Core.Calls;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Data.Calls;
using Yanki.Data.Chat;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (T10, P12, P13, P15, P20): the one message a conversation keeps of a call that is over. Written right after the
/// commit that ends the call (<see cref="ICallEndedObserver"/>, which <see cref="CallTransitions"/> calls after that commit,
/// on the node that ended it), then announced like every new message (<see cref="IChatEventSink"/>: the live frame; history,
/// sync, unread counts and the search feed read the row itself). The reconciliation's pass finds every ended call of a
/// conversation whose card is still not recorded (<see cref="ICallStore.ReadUncardedAsync"/>) and writes it then: a node
/// that died between the end and the card leaves the gap open for at most one reconciliation interval plus its grace.
/// </summary>
/// <remarks>
/// <para><b>Which calls get a card.</b> A call of a conversation that ended, once (the writer records the card's id on the
/// call row in the card's own transaction). A link meeting has no conversation and no card. A call whose room was never
/// placed (<see cref="CallSnapshot.MediaNode"/> still null when it ended: its start failed before anyone was told, P20)
/// gets none: the call row records the all-zero id in place of a card (<see cref="NoCard"/>), so the recovery does not
/// read it again.</para>
/// <para><b>The card.</b> <see cref="CallCardRecord"/>: the call's id, kind and outcome, when it started, and how long it
/// was active (from <see cref="CallSnapshot.AnsweredAt"/> to <see cref="CallSnapshot.EndedAt"/>, whole seconds; 0 when it
/// never was). Nothing about who took part.</para>
/// </remarks>
public sealed class CallCards(
    ICallStore store,
    SqlCallCardWriter writer,
    IServiceProvider services,
    CallJobsMetrics metrics,
    ILogger<CallCards> logger) : ICallEndedObserver
{
    /// <summary>What <c>calls.card_message_id</c> holds for a call that leaves no card (P20): no message has this id.</summary>
    public static readonly Guid NoCard = Guid.Empty;

    private readonly Lazy<IChatEventSink?> _events = new(() => services.GetService<IChatEventSink>());

    /// <inheritdoc />
    public async ValueTask CallEndedAsync(CallSnapshot snapshot, CancellationToken cancellationToken) =>
        await WriteAsync(snapshot, cancellationToken);

    /// <summary>The card of the ended call <paramref name="call"/>, written now if it is due. Throws for a SQL failure.</summary>
    /// <returns>What was done: <c>written</c>, <c>repeated</c> (recorded before), or <c>none</c> (no card is due).</returns>
    public async Task<string> WriteAsync(CallSnapshot call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.ConversationId is not { } conversation || call.State != CallState.Ended || call.Outcome == CallOutcome.None)
        {
            return "none";
        }

        if (call.CardMessageId is not null)
        {
            return "repeated";
        }

        if (call.MediaNode is null)
        {
            // P20: never placed, never announced: no card. The mark keeps the recovery from reading it again.
            await store.SetCardMessageAsync(call.CallId, NoCard, cancellationToken);
            metrics.Card("none");
            return "none";
        }

        var card = new CallCardRecord(call.CallId, call.Kind, call.Outcome, call.StartedAt, DurationSeconds(call));
        CallCardWriteResult result = await writer.WriteAsync(conversation, call.StartedBy, call.CallId, card, cancellationToken);
        switch (result.Status)
        {
            case CallCardWriteStatus.Written when result.Message is { } message:
                metrics.Card("written");
                if (_events.Value is { } events)
                {
                    // After the commit, like a send: a request cancelled now still announces what it wrote.
                    await events.PublishAsync(new MessageAppendedEvent(message, result.MembersRev, ChatEventOrigin.Live), CancellationToken.None);
                }

                return "written";

            case CallCardWriteStatus.NoConversation:
                // The conversation is gone: no card can ever be written; mark it so the recovery stops.
                await store.SetCardMessageAsync(call.CallId, NoCard, cancellationToken);
                metrics.Card("none");
                return "none";

            case CallCardWriteStatus.NotEligible:
                metrics.Card("none");
                return "none";

            default:
                metrics.Card("repeated");
                return "repeated";
        }
    }

    /// <summary>
    /// The recovery (the reconciliation's pass): the cards of the calls that ended more than <paramref name="grace"/> ago
    /// and have none recorded. Each failure is logged and left to the next pass.
    /// </summary>
    /// <returns>The cards written.</returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call's card failing must not stop the others; the next pass finds it again.")]
    public async Task<int> RecoverAsync(DateTime now, TimeSpan grace, int max, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> uncarded = await store.ReadUncardedAsync(now - grace, max, cancellationToken);
        int written = 0;
        foreach (Guid callId in uncarded)
        {
            try
            {
                if (await store.ReadAsync(callId, cancellationToken) is { } call && await WriteAsync(call, cancellationToken) == "written")
                {
                    written++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                metrics.Card("failed");
                string error = ex.GetType().Name;
                CallJobsLog.CardFailed(logger, callId, error);
            }
        }

        return written;
    }

    /// <summary>Whole seconds the call was active; 0 when it never was.</summary>
    public static int DurationSeconds(CallSnapshot call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.AnsweredAt is not { } answered || call.EndedAt is not { } ended || ended <= answered)
        {
            return 0;
        }

        double seconds = Math.Floor((ended - answered).TotalSeconds);
        return seconds >= int.MaxValue ? int.MaxValue : (int)seconds;
    }
}
