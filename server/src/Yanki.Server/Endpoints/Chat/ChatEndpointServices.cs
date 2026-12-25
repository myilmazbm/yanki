using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Operations;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// Everything the chat handler bodies depend on, injected as one parameter so that adding a dependency
/// never changes a frozen handler signature. m2-chat owns this file: it adds constructor parameters
/// (data interfaces, <c>IAuthz</c>, <c>IChatEventSink</c>, options, <c>TimeProvider</c>, buckets) as the
/// bodies need them. Singleton, registered by <see cref="ChatEndpointsRegistration.AddYankiChatEndpoints"/>.
/// </summary>
/// <remarks>
/// The reads go to <see cref="IConversationReader"/> directly: membership and the visibility frontier are
/// applied by the same statement that reads (plan T4), so a cached authorization check in front of them would
/// only add a way to answer wrongly. The writes go through the business rules (<see cref="ConversationCommands"/>).
/// </remarks>
public sealed class ChatEndpointServices(
    IConversationReader reader,
    ConversationCommands commands,
    IOptions<ChatOptions> options,
    TimeProvider time,
    ILogger<ChatEndpointServices> logger,
    ILossAuditRecorder lossAudit,
    ChatBudgets budgets,
    CatchUpAdmission? catchUp = null,
    IHistoryLineage? lineage = null)
{
    /// <summary>
    /// M3 (m3-wave): the node's catch-up admission, shared with the resume reads (docs/realtime.md "Yakalama kabulü");
    /// null on a host without the realtime module, where <c>/sync</c> and <c>/changes</c> are not admitted.
    /// </summary>
    public CatchUpAdmission? CatchUp { get; } = catchUp;

    /// <summary>
    /// Waits for a catch-up slot for <c>/sync</c> or <c>/changes</c> of <paramref name="userId"/>. <c>Refused</c> set: answer
    /// it as is (<c>429</c> when the admission's HTTP queue is full or the user already has
    /// <see cref="CatchUpAdmission.MaxHttpReadsPerUser"/> catch-up reads waiting or running on this node, <c>503</c> when
    /// the node stopped the admission while the request waited); otherwise
    /// dispose <c>Slot</c> (null without an admission) as soon as the SQL read ended, before the response is written.
    /// Waiting holds no connection and no thread; the request's token ends it.
    /// </summary>
    internal async ValueTask<(ProblemHttpResult? Refused, IDisposable? Slot)> AdmitCatchUpAsync(HttpContext context, CatchUpKind kind, Guid userId, CancellationToken cancellationToken)
    {
        if (CatchUp is null)
        {
            return (null, null);
        }

        IDisposable? slot;
        try
        {
            slot = await CatchUp.EnterHttpAsync(kind, userId, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && CatchUp.IsStopping)
        {
            // The node stops: a transient answer the client retries (elsewhere), not an unhandled exception.
            return (ChatProblems.Unavailable(), null);
        }

        return slot is null
            ? (ChatProblems.RateLimited(context, RealtimeOptions.CatchUpQueueFullRetryAfter), null)
            : (null, slot);
    }

    /// <summary>The <c>lineage</c> of <c>/sync</c>; null on a host without the data layer (the answer then carries none).</summary>
    public IHistoryLineage? Lineage { get; } = lineage;

    /// <summary>M3: the per-user HTTP buckets of the chat routes (reaction detail, loss audit).</summary>
    public ChatBudgets Budgets { get; } = budgets ?? throw new ArgumentNullException(nameof(budgets));

    /// <summary>M3 (P17 c): the loss audit's recorder; <see cref="ILossAuditRecorder.Enabled"/> is false unless the pilot turned it on.</summary>
    public ILossAuditRecorder LossAudit { get; } = lossAudit ?? throw new ArgumentNullException(nameof(lossAudit));

    /// <summary>
    /// Records a successful <c>/sync</c> after the response was sent (<see cref="HttpResponse.OnCompleted(Func{Task})"/>),
    /// off the reply path. The recorder only enqueues.
    /// </summary>
    internal static void RecordSyncAfterResponse(HttpContext context, ILossAuditRecorder recorder, LossAuditSighting sighting) =>
        context.Response.OnCompleted(
            static state =>
            {
                (ILossAuditRecorder target, LossAuditSighting seen) = ((ILossAuditRecorder, LossAuditSighting))state;
                target.Synced(seen);
                return Task.CompletedTask;
            },
            (recorder, sighting));

    /// <summary>The member-scoped reads.</summary>
    public IConversationReader Reader { get; } = reader ?? throw new ArgumentNullException(nameof(reader));

    /// <summary>The conversation use cases.</summary>
    public ConversationCommands Commands { get; } = commands ?? throw new ArgumentNullException(nameof(commands));

    /// <summary>The chat limits.</summary>
    public ChatOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>The server clock (<c>serverTime</c> of <c>/sync</c>).</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the chat endpoints (the reason of a 503).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>One line per second for the 503s of all chat endpoints together (<see cref="DataFailureLog"/>).</summary>
    public LogRateGate UnavailableGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>
    /// Answers a transient backend failure: logs why (rate-limited; no token, connection string or personal data)
    /// and returns <c>503 unavailable</c>.
    /// </summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return ChatProblems.Unavailable();
    }
}
