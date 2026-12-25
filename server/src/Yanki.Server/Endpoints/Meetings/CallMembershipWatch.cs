using System.Threading.Channels;
using Yanki.Core.Calls;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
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
/// The node that committed the change acts (the sink sees only local commits; the mesh's copies go to delivery). This
/// queue is the fast path and it is not durable: a change is lost when its node stops between the commit and the step,
/// when the queue is full (warning 5201), or when it commits on a node without the call module. The backstop is the call
/// jobs' reconciliation (<c>CallJobs.CallMembershipBackstop</c>): every pass finds, from SQL alone, each ringing or
/// seated row of a live conversation call whose person is not a member and gives it the same event, so such a person
/// is out within one reconciliation interval (30 s) whatever happened to the queue.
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

    /// <summary>True once a <see cref="CallMembershipSink"/> feeds this queue (the node's event sink is the wrapper).</summary>
    internal bool Wired { get; private set; }

    /// <summary>Called by the sink that feeds this queue.</summary>
    internal void MarkWired() => Wired = true;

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
internal sealed class CallMembershipSink : IChatEventSink
{
    private readonly IChatEventSink _inner;
    private readonly CallMembershipWatch _watch;

    public CallMembershipSink(IChatEventSink inner, CallMembershipWatch watch)
    {
        _inner = inner;
        _watch = watch;
        watch.MarkWired();
    }

    /// <inheritdoc />
    public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken)
    {
        ValueTask published = _inner.PublishAsync(chatEvent, cancellationToken);
        if (chatEvent is MembershipChangedEvent { RemovedUserIds.Count: > 0 } changed)
        {
            _watch.Offer(changed.ConversationId, changed.RemovedUserIds);
        }

        return published;
    }
}

/// <summary>
/// P19: works off <see cref="CallMembershipWatch"/> on <c>api</c> nodes. Refuses to start when the node's
/// <see cref="IChatEventSink"/> (resolved here, so built before the check) does not feed the queue: a sink registered after
/// the call module replaced the wrapper, and P19 would not run.
/// </summary>
internal sealed class CallMembershipService(
    IChatEventSink sink,
    CallMembershipWatch watch,
    ICallStore store,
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
            if (await CallMembershipEnd.TakeOutAsync(store, meetings, transitions, leavers.CallId, user, cancellationToken))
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
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (sink is not CallMembershipSink && !watch.Wired)
        {
            throw new InvalidOperationException(
                "The node's IChatEventSink does not feed P19's membership step: a sink was registered after AddYankiCalls.");
        }

        return base.StartAsync(cancellationToken);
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
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    MeetingLog.LeaversFailed(logger, conversation, ex.GetType().Name, attempt);
                    break;
                }
            }
        }
    }
}

/// <summary>
/// P19: takes one former member out of one live call, for the membership step's queue and for the reconciliation's
/// backstop alike. Both find the person by a read of the membership; the event itself is applied to whatever the row is
/// at the write. So the membership is read again after the call is read, and the write is held to that very version of
/// the call (the veto): a person added back and seated between the first read and the write is found a member and left
/// in the call, and a join committed after the second read makes the write lose and the step start over.
/// </summary>
internal static class CallMembershipEnd
{
    /// <summary>Times the step starts over when the call changed under it; then the next reconciliation pass finds the row.</summary>
    internal const int Rounds = 4;

    /// <summary>True when the person was taken out now.</summary>
    public static async Task<bool> TakeOutAsync(
        ICallStore store, SqlMeetingStore meetings, CallTransitions transitions, Guid callId, Guid userId, CancellationToken cancellationToken)
    {
        for (int round = 0; round < Rounds; round++)
        {
            if (await store.ReadAsync(callId, cancellationToken) is not { IsLive: true, ConversationId: { } conversation } call ||
                call.SeatOf(userId) is not { State: CallParticipantState.Ringing or CallParticipantState.Joined } ||
                await meetings.IsMemberAsync(conversation, userId, cancellationToken))
            {
                return false;
            }

            long version = call.Version;
            CallTransitionResult result = await transitions.RunAsync(
                call, _ => new CallMembershipEndedEvent(userId), actor: null, veto: (now, _) => now.Version == version, cancellationToken);
            if (!result.Vetoed)
            {
                return result.Applied;
            }
        }

        return false;
    }
}
