using System.Threading.Channels;
using Yanki.Core.Calls;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Data.Calls;

namespace Yanki.Server.Endpoints.Meetings;

/// <summary>
/// P19 (m5-meetings): who stops being a member of a conversation leaves its live call. Every committed membership change
/// reaches <see cref="IChatEventSink"/> after its transaction (group leave and removal, a channel's and a team's member
/// changes, moderation); <see cref="CallMembershipSink"/> hands the ones that removed somebody to this queue and nothing
/// else, and <see cref="CallMembershipService"/> works it off outside the request: one seek for the conversation's live
/// call (nothing more when there is none), then the state machine's <see cref="CallMembershipEndedEvent"/> for every
/// person of the change whose row in it rings or is seated and who is still not a member.
/// </summary>
/// <remarks>
/// The node that committed the change acts (the sink sees only local commits; the mesh's copies go to delivery). A change
/// lost with its node (a crash between the commit and the step) leaves the person in the call until they leave it; their
/// requests are already refused (404: not a member), and a seat they hold is still the reconciliation's like any other.
/// </remarks>
internal sealed class CallMembershipWatch
{
    /// <summary>How many membership changes may wait; a burst beyond it is logged and dropped.</summary>
    internal const int Capacity = 4096;

    private readonly Channel<(Guid Conversation, IReadOnlyList<Guid> Users)> _queue =
        Channel.CreateBounded<(Guid, IReadOnlyList<Guid>)>(new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly ILogger _logger;

    public CallMembershipWatch(ILogger<CallMembershipWatch> logger) => _logger = logger;

    internal ChannelReader<(Guid Conversation, IReadOnlyList<Guid> Users)> Reader => _queue.Reader;

    /// <summary>Queues a change that removed <paramref name="users"/> from <paramref name="conversationId"/>. Never blocks, never throws.</summary>
    public void Offer(Guid conversationId, IReadOnlyList<Guid> users)
    {
        if (!_queue.Writer.TryWrite((conversationId, users)))
        {
            MeetingLog.LeaveQueueFull(_logger, conversationId, users.Count);
        }
    }
}

/// <summary>
/// P19: the <see cref="IChatEventSink"/> the business rules publish to, around the node's own: every event goes on
/// unchanged; a <see cref="MembershipChangedEvent"/> that removed somebody is also queued for
/// <see cref="CallMembershipService"/>. One type test per event and nothing else on the send path.
/// </summary>
internal sealed class CallMembershipSink(IChatEventSink inner, CallMembershipWatch watch) : IChatEventSink
{
    /// <inheritdoc />
    public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken)
    {
        ValueTask published = inner.PublishAsync(chatEvent, cancellationToken);
        if (chatEvent is MembershipChangedEvent { RemovedUserIds.Count: > 0 } changed)
        {
            watch.Offer(changed.ConversationId, changed.RemovedUserIds);
        }

        return published;
    }
}

/// <summary>P19: works off <see cref="CallMembershipWatch"/> on <c>api</c> nodes.</summary>
internal sealed class CallMembershipService(
    CallMembershipWatch watch,
    SqlMeetingStore meetings,
    CallTransitions transitions,
    TimeProvider time,
    ILogger<CallMembershipService> logger) : BackgroundService
{
    /// <summary>Tries of one change against a transient database failure.</summary>
    internal const int Attempts = 3;

    /// <summary>Takes the people of one change out of the conversation's live call (when it has one and they are in it).</summary>
    internal async Task ApplyAsync(Guid conversationId, IReadOnlyList<Guid> users, CancellationToken cancellationToken)
    {
        CallLeavers? leavers = await meetings.ReadLeaversAsync(conversationId, users, cancellationToken);
        if (leavers is null)
        {
            return;
        }

        int removed = 0;
        foreach (Guid user in leavers.UserIds)
        {
            CallTransitionResult result = await transitions.RunAsync(leavers.CallId, _ => new CallMembershipEndedEvent(user), cancellationToken);
            if (result.Applied)
            {
                removed++;
            }
        }

        if (removed > 0)
        {
            MeetingLog.LeaversRemoved(logger, leavers.CallId, removed);
        }
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One change's failure is logged; the loop goes on with the next.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach ((Guid conversation, IReadOnlyList<Guid> users) in watch.Reader.ReadAllAsync(stoppingToken))
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await ApplyAsync(conversation, users, stoppingToken);
                    break;
                }
                catch (DataUnavailableException) when (attempt < Attempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt), time, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    MeetingLog.LeaversFailed(logger, conversation, ex.GetType().Name, attempt);
                    break;
                }
            }
        }
    }
}
