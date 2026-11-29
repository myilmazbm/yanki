using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Cluster.V1;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// Local delivery, from commit to socket inside one node (docs/m2-plan.md m2-hub-delivery): the
/// <see cref="IChatEventSink"/> the business rules hand committed events to, the receiver of the mesh
/// (<see cref="IClusterReceiver"/>) and the face the inbound pipeline uses (<see cref="IHubDelivery"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>An event is encoded once (<see cref="EncodedFrame"/>) and the same bytes go to every local recipient
/// and to the mesh (plan T5, T9); a peer's frame is never re-encoded.</item>
/// <item>Every conversation-scoped event passes the conversation's <see cref="ConversationPipeline"/>: the
/// member cache is reloaded when the event's <c>members_rev</c> is newer and the event waits for it (T4);
/// <c>MessageAppended</c> goes through the sequencer (T2).</item>
/// <item><see cref="PublishAsync"/> only encodes, publishes to the bus and queues: it never awaits I/O.</item>
/// <item>Recipients are found from the member list: the members with a live target here, or the local users
/// that are members, whichever set is smaller.</item>
/// </list>
/// </remarks>
internal sealed class LocalDelivery : IHubDelivery, IChatEventSink, IClusterReceiver, IDisposable
{
    private static readonly TimeSpan[] MemberLoadBackoff = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500)];

    private readonly ConcurrentDictionary<Guid, ConversationPipeline> _pipelines = new();
    private readonly IClusterBus _bus;
    private readonly PresenceDirectory _presence;
    private readonly CancellationTokenSource _stopping = new();
    private CatchUpRunner? _catchUp;

    public LocalDelivery(
        IOptions<RealtimeOptions> options,
        IClusterBus bus,
        IConversationMembership membership,
        LocalTargets targets,
        PresenceDirectory presence,
        DeliveryReaders readers,
        DeliveryMetrics metrics,
        TimeProvider timeProvider,
        ILogger<LocalDelivery> logger)
    {
        Options = options.Value;
        _bus = bus;
        Membership = membership;
        Targets = targets;
        _presence = presence;
        Readers = readers;
        Metrics = metrics;
        TimeProvider = timeProvider;
        Logger = logger;
        EncodeMessage = EncodeFromSql;
    }

    internal RealtimeOptions Options { get; }

    internal IConversationMembership Membership { get; }

    internal LocalTargets Targets { get; }

    internal DeliveryReaders Readers { get; }

    internal DeliveryMetrics Metrics { get; }

    internal TimeProvider TimeProvider { get; }

    internal ILogger Logger { get; }

    internal CancellationToken Stopping => _stopping.Token;

    /// <summary>Encodes a row read from SQL as <c>MessageAppended</c> with its path (gap fill, catch-up).</summary>
    internal Func<ChatMessageRecord, DeliveryPath, EncodedFrame> EncodeMessage { get; }

    /// <summary>Pipelines alive (tests and diagnostics).</summary>
    internal int PipelineCount => _pipelines.Count;

    /// <summary>The catch-up runner link events go to (set once at registration).</summary>
    internal void AttachCatchUp(CatchUpRunner runner) => _catchUp = runner;

    // ----------------------------------------------------------------------------------------------
    // IChatEventSink
    // ----------------------------------------------------------------------------------------------

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The sink never throws for a delivery problem (IChatEventSink); recovery paths repair a lost live event.")]
    public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chatEvent);
        cancellationToken.ThrowIfCancellationRequested();
        long start = Stopwatch.GetTimestamp();
        try
        {
            Publish(chatEvent, start);
        }
        catch (Exception ex)
        {
            DeliveryLog.DeliveryFailure(Logger, ex);
        }

        return ValueTask.CompletedTask;
    }

    private void Publish(ChatEvent chatEvent, long start)
    {
        Guid conversationId = chatEvent.ConversationId;
        ServerFrame frame = ChatFrames.FromEvent(chatEvent);
        Guid eventId = UuidV7.Shared.Next();
        frame.Id = eventId.ToString("D");
        EncodedFrame encoded = EncodedFrame.Encode(frame);

        switch (chatEvent)
        {
            case MessageAppendedEvent appended:
                Metrics.Encoded(DeliveryMetrics.Values.MessageAppended);
                _bus.Publish(new ClusterEvent(EventKind.MessageAppended, eventId, conversationId, appended.Message.Seq, 0,
                    appended.MembersRev, [], null, encoded));
                PostIfAnyTarget(conversationId, new MessageWork(SequencedMessage.Live(appended.Message.Seq, appended.MembersRev,
                    encoded, ChatFrames.PathOf(appended.Origin), start)));
                break;

            case MessageChangedEvent changed:
                Metrics.Encoded(DeliveryMetrics.Values.MessageChanged);
                _bus.Publish(new ClusterEvent(EventKind.MessageChanged, eventId, conversationId, 0, changed.Message.Rev,
                    changed.MembersRev, [], null, encoded));
                PostIfAnyTarget(conversationId, new ChangedWork(encoded, changed.Message.Rev, changed.Message.Seq, changed.MembersRev, start));
                break;

            case MembershipChangedEvent membership:
                Metrics.Encoded(DeliveryMetrics.Values.MembershipChanged);
                _bus.Publish(new ClusterEvent(EventKind.MembershipChanged, eventId, conversationId, 0, 0,
                    membership.MembersRev, membership.RemovedUserIds, null, encoded));
                Membership.Invalidate(conversationId, membership.MembersRev);
                PostIfAnyTarget(conversationId, new MembershipWork(encoded, membership.MembersRev, membership.RemovedUserIds, null, start));
                break;

            case ConversationCreatedEvent created:
                Metrics.Encoded(DeliveryMetrics.Values.MembershipChanged);
                _bus.Publish(new ClusterEvent(EventKind.MembershipChanged, eventId, conversationId, 0, 0,
                    created.MembersRev, [], null, encoded));
                Membership.Invalidate(conversationId, created.MembersRev);
                PostIfAnyTarget(conversationId, new MembershipWork(encoded, created.MembersRev, [], created.MemberUserIds, start));
                break;

            case ReadAdvancedEvent read:
                Metrics.Encoded(DeliveryMetrics.Values.ReadUpdated);
                _bus.Publish(new ClusterEvent(EventKind.ReadUpdated, eventId, conversationId, 0, 0, 0, [read.UserId], null, encoded));
                Metrics.Delivered(DeliveryMetrics.Values.ReadUpdated, DeliveryMetrics.Values.Live, DeliverToUser(read.UserId, encoded, conversationId));
                break;

            default:
                throw new ArgumentException($"Unknown chat event type {chatEvent.GetType().Name}.", nameof(chatEvent));
        }
    }

    // ----------------------------------------------------------------------------------------------
    // IClusterReceiver
    // ----------------------------------------------------------------------------------------------

    /// <inheritdoc />
    /// <remarks>
    /// A peer's <c>MESSAGE_CHANGED</c> header carries no message seq (<see cref="ClusterEvent.Seq"/> is 0 for it),
    /// so the visibility frontier (K7) cannot be checked against the changed message: it goes only to members
    /// who see the whole history (<c>VisibleFromSeq</c> 1). Later-added members without history get the change
    /// through reconciliation (T3 iii). Reported to the lead as a contract gap.
    /// </remarks>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Called from the mesh's receive loop, which must never see an exception from the receiver.")]
    public void OnPeerEvent(string peerNodeId, ClusterEvent clusterEvent)
    {
        ArgumentNullException.ThrowIfNull(clusterEvent);
        long start = Stopwatch.GetTimestamp();
        try
        {
            Guid conversationId = clusterEvent.ConversationId;
            switch (clusterEvent.Kind)
            {
                case EventKind.MessageAppended:
                    PostIfAnyTarget(conversationId, new MessageWork(SequencedMessage.Live(clusterEvent.Seq, clusterEvent.MembersRev,
                        clusterEvent.Frame, DeliveryPath.Unspecified, start)));
                    break;

                case EventKind.MessageChanged:
                    PostIfAnyTarget(conversationId, new ChangedWork(clusterEvent.Frame, clusterEvent.Rev, visibleSeq: 1,
                        clusterEvent.MembersRev, start));
                    break;

                case EventKind.MembershipChanged:
                    Membership.Invalidate(conversationId, clusterEvent.MembersRev);
                    PostIfAnyTarget(conversationId, new MembershipWork(clusterEvent.Frame, clusterEvent.MembersRev, clusterEvent.UserIds, null, start));
                    break;

                case EventKind.ReadUpdated:
                    int delivered = 0;
                    foreach (Guid user in clusterEvent.UserIds)
                    {
                        delivered += DeliverToUser(user, clusterEvent.Frame, conversationId);
                    }

                    Metrics.Delivered(DeliveryMetrics.Values.ReadUpdated, DeliveryMetrics.Values.Live, delivered);
                    break;

                case EventKind.Typing when clusterEvent.SenderUserId is { } sender:
                    PostIfAnyTarget(conversationId, new TypingWork(clusterEvent.Frame, sender, fromPeer: true, start));
                    break;

                default:
                    break;
            }
        }
        catch (Exception ex)
        {
            DeliveryLog.DeliveryFailure(Logger, ex);
        }
    }

    /// <inheritdoc />
    public void OnPeerPresence(string peerIncarnation, bool snapshot, IReadOnlyCollection<Guid> onlineUserIds, IReadOnlyCollection<Guid> offlineUserIds) =>
        _presence.OnPeerPresence(peerIncarnation, snapshot, onlineUserIds, offlineUserIds);

    /// <inheritdoc />
    public void OnPeerGone(string peerIncarnation) => _presence.OnPeerGone(peerIncarnation);

    /// <inheritdoc />
    public void OnLinkEvent(ClusterLinkEvent linkEvent)
    {
        ArgumentNullException.ThrowIfNull(linkEvent);
        if (linkEvent.CatchUp is not null)
        {
            _catchUp?.Request(linkEvent);
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<Guid> GetLocalOnlineUsers() => _presence.GetLocalOnlineUsers();

    /// <summary>A message read by catch-up: through the conversation's sequencer, which drops what it delivered.</summary>
    internal void PostCatchUp(ChatMessageRecord message, long membersRev) =>
        PostIfAnyTarget(message.ConversationId, new MessageWork(SequencedMessage.FromSql(message, membersRev, DeliveryPath.CatchUp, Stopwatch.GetTimestamp())));

    // ----------------------------------------------------------------------------------------------
    // IHubDelivery
    // ----------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public void SetFocus(IRealtimeConnection connection, IReadOnlyCollection<Guid> conversationIds)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(conversationIds);
        if (Targets.TryGet(connection.ConnectionId, out DeliveryTarget? target))
        {
            Targets.SetFocus(target, [.. conversationIds.Distinct()]);
            target.FocusValidatedTicks = TimeProvider.GetUtcNow().UtcTicks;
        }
    }

    /// <inheritdoc />
    public bool IsFocused(IRealtimeConnection connection, Guid conversationId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Targets.TryGet(connection.ConnectionId, out DeliveryTarget? target) && Array.IndexOf(target.Focus, conversationId) >= 0;
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Typing is ephemeral; a failure is logged and the indicator dropped.")]
    public void PublishTyping(IRealtimeConnection connection, Guid conversationId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.UserId is not { } sender)
        {
            return;
        }

        try
        {
            long start = Stopwatch.GetTimestamp();
            Guid eventId = UuidV7.Shared.Next();
            var frame = new ServerFrame
            {
                Id = eventId.ToString("D"),
                TypingIndicator = new TypingIndicator { ConversationId = conversationId.ToString("D"), UserId = sender.ToString("D") },
            };
            EncodedFrame encoded = EncodedFrame.Encode(frame, ephemeral: true);
            Metrics.Encoded(DeliveryMetrics.Values.Typing);
            _bus.Publish(new ClusterEvent(EventKind.Typing, eventId, conversationId, 0, 0, 0, [], sender, encoded));
            PostIfAnyTarget(conversationId, new TypingWork(encoded, sender, fromPeer: false, start));
        }
        catch (Exception ex)
        {
            DeliveryLog.DeliveryFailure(Logger, ex);
        }
    }

    /// <inheritdoc />
    public IReplayGate? ActivateLive(IRealtimeConnection connection, IReadOnlyCollection<Guid> gatedConversationIds)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(gatedConversationIds);
        if (connection is not ClientConnection client)
        {
            throw new ArgumentException("Live delivery needs a realtime connection of this node.", nameof(connection));
        }

        Guid userId = client.UserId ?? throw new InvalidOperationException("ActivateLive needs an authenticated connection.");
        var target = new DeliveryTarget(client, userId) { FocusValidatedTicks = TimeProvider.GetUtcNow().UtcTicks };

        ReplayGate? gate = null;
        if (gatedConversationIds.Count > 0)
        {
            gate = new ReplayGate(client, gatedConversationIds, Options.ReplayLiveBufferCapacity, Options.ReplayQueueThreshold, Metrics,
                disposed =>
                {
                    if (ReferenceEquals(target.Gate, disposed))
                    {
                        target.Gate = null;
                    }

                    if (ReferenceEquals(client.ResyncObserver, disposed))
                    {
                        client.ResyncObserver = null;
                    }
                });
            target.Gate = gate;
            client.ResyncObserver = gate;
        }

        // Gate first, index second: no live event can reach the connection before its gate is closed.
        Targets.Add(target);
        _presence.LocalConnectionActivated(userId);
        return gate;
    }

    /// <summary>The connection's read loop ended: it stops being a target; presence and subscriptions follow.</summary>
    internal void OnConnectionClosed(ClientConnection connection)
    {
        if (!Targets.TryRemove(connection.ConnectionId, out DeliveryTarget? target, out _))
        {
            return;
        }

        target.Gate?.Dispose();
        _presence.LocalConnectionClosed(connection, target.UserId);
    }

    // ----------------------------------------------------------------------------------------------
    // Fan-out (called from the pipelines)
    // ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Queues a message event to every live target of every member that can see <paramref name="visibleSeq"/>
    /// (K7). Walks the member list or the local users, whichever is smaller. Returns the enqueues made.
    /// </summary>
    internal int FanOutMessage(ConversationMembership membership, EncodedFrame frame, Guid conversationId, GatedKind kind, long seq, long rev, long visibleSeq)
    {
        int delivered = 0;
        if (membership.Count <= Targets.UserCount)
        {
            IReadOnlyList<MemberRecord> members = membership.Members;
            for (int i = 0; i < members.Count; i++)
            {
                MemberRecord member = members[i];
                if (member.VisibleFromSeq > visibleSeq)
                {
                    continue;
                }

                foreach (DeliveryTarget target in Targets.OfUser(member.UserId))
                {
                    if (target.Deliver(frame, conversationId, kind, seq, rev))
                    {
                        delivered++;
                    }
                }
            }

            return delivered;
        }

        foreach (KeyValuePair<Guid, DeliveryTarget[]> local in Targets.ByUser)
        {
            if (!membership.TryGetMember(local.Key, out MemberRecord? member) || member.VisibleFromSeq > visibleSeq)
            {
                continue;
            }

            foreach (DeliveryTarget target in local.Value)
            {
                if (target.Deliver(frame, conversationId, kind, seq, rev))
                {
                    delivered++;
                }
            }
        }

        return delivered;
    }

    /// <summary>Queues a non-message frame (hint, read update) to every live target of <paramref name="userId"/>.</summary>
    internal int DeliverToUser(Guid userId, EncodedFrame frame, Guid conversationId)
    {
        int delivered = 0;
        foreach (DeliveryTarget target in Targets.OfUser(userId))
        {
            if (target.Deliver(frame, conversationId, GatedKind.None, 0, 0))
            {
                delivered++;
            }
        }

        return delivered;
    }

    /// <summary>Removes <paramref name="conversationId"/> from the focus of every local target whose user is no longer a member.</summary>
    internal void RevalidateFocus(Guid conversationId, ConversationMembership membership)
    {
        foreach (DeliveryTarget target in Targets.FocusedOn(conversationId))
        {
            if (!membership.IsMember(target.UserId))
            {
                Targets.RemoveFocus(target, conversationId);
            }
        }
    }

    /// <summary>
    /// The member list for delivering an event with <paramref name="minMembersRev"/> (T4), retried on transient
    /// failures. When it cannot be read, the members known from the last cached list are asked to resync the
    /// conversation and null is returned: the event is not delivered from a list that may be stale.
    /// </summary>
    internal async ValueTask<ConversationMembership?> LoadMembershipAsync(Guid conversationId, long minMembersRev)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await Membership.GetAtLeastAsync(conversationId, minMembersRev, Stopping);
            }
            catch (DataUnavailableException ex)
            {
                if (attempt < MemberLoadBackoff.Length)
                {
                    await Task.Delay(MemberLoadBackoff[attempt], TimeProvider, Stopping);
                    continue;
                }

                DeliveryLog.MemberLoadFailed(Logger, attempt + 1, ex);
                QueueConversationResync(conversationId, (Membership as MemberCache)?.Peek(conversationId), DeliveryMetrics.Values.GapFillFailed);
                return null;
            }
        }
    }

    /// <summary>
    /// <c>ResyncRequired{conversationIds:[C]}</c> to every live target of the conversation's members (the
    /// sequencer could not deliver in order, T2). Opens C's resume gate on each, like every conversation-scoped
    /// resync.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Best effort: when even the member list is unavailable the last cached one is used.")]
    internal async ValueTask SendConversationResyncAsync(Guid conversationId, string reason)
    {
        ConversationMembership? membership;
        try
        {
            membership = await Membership.GetAsync(conversationId, Stopping);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            membership = (Membership as MemberCache)?.Peek(conversationId);
        }

        QueueConversationResync(conversationId, membership, reason);
    }

    private void QueueConversationResync(Guid conversationId, ConversationMembership? membership, string reason)
    {
        if (membership is null)
        {
            return;
        }

        ServerFrame frame = ServerFrames.ResyncRequired(full: false, [conversationId.ToString("D")]);
        frame.Id = UuidV7.Shared.Next().ToString("D");
        EncodedFrame encoded = EncodedFrame.Encode(frame);
        int sent = 0;
        IReadOnlyList<MemberRecord> members = membership.Members;
        for (int i = 0; i < members.Count; i++)
        {
            foreach (DeliveryTarget target in Targets.OfUser(members[i].UserId))
            {
                // Not scoped to C: a later overflow of C must not drop the resync that covers it.
                if (target.Connection.EnqueueShared(encoded, Guid.Empty))
                {
                    sent++;
                }

                target.Gate?.OnConversationResync(conversationId);
            }
        }

        Metrics.Resync(reason, sent);
    }

    // ----------------------------------------------------------------------------------------------
    // Pipelines
    // ----------------------------------------------------------------------------------------------

    private void PostIfAnyTarget(Guid conversationId, PipelineWork work)
    {
        // A node without a live connection has nobody to deliver to. The conversation's sequencer is retired
        // too, so the first event after a reconnect wave starts a fresh one instead of gap-filling (or resyncing)
        // everything the reconnecting clients already replayed.
        if (Targets.UserCount == 0)
        {
            if (_pipelines.TryGetValue(conversationId, out ConversationPipeline? idle) && idle.TryRetire(long.MaxValue, dropPending: true))
            {
                _pipelines.TryRemove(new KeyValuePair<Guid, ConversationPipeline>(conversationId, idle));
            }

            return;
        }

        Post(conversationId, work);
    }

    internal void Post(Guid conversationId, PipelineWork work)
    {
        while (true)
        {
            ConversationPipeline pipeline = _pipelines.GetOrAdd(conversationId, static (id, owner) => new ConversationPipeline(owner, id), this);
            if (pipeline.TryPost(work))
            {
                return;
            }

            _pipelines.TryRemove(new KeyValuePair<Guid, ConversationPipeline>(conversationId, pipeline));
        }
    }

    /// <summary>The pipeline of a conversation, when one is alive (tests).</summary>
    internal ConversationPipeline? PipelineOf(Guid conversationId) => _pipelines.GetValueOrDefault(conversationId);

    /// <summary>Retires pipelines idle for <c>SequencerIdleTimeoutMs</c>.</summary>
    internal void SweepPipelines()
    {
        long idleBefore = TimeProvider.GetUtcNow().UtcTicks - TimeSpan.FromMilliseconds(Options.SequencerIdleTimeoutMs).Ticks;
        foreach (KeyValuePair<Guid, ConversationPipeline> pair in _pipelines)
        {
            if (pair.Value.TryRetire(idleBefore))
            {
                _pipelines.TryRemove(pair);
            }
        }
    }

    /// <summary>Re-checks the focus sets not validated for <c>FocusRevalidateIntervalMs</c> against membership (T5).</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A conversation whose member list cannot be read now is checked on the next sweep.")]
    internal async Task RevalidateFocusAsync(CancellationToken cancellationToken)
    {
        long now = TimeProvider.GetUtcNow().UtcTicks;
        long dueBefore = now - TimeSpan.FromMilliseconds(Options.FocusRevalidateIntervalMs).Ticks;
        foreach (DeliveryTarget target in Targets.All)
        {
            if (target.Focus.Length == 0 || target.FocusValidatedTicks > dueBefore)
            {
                continue;
            }

            foreach (Guid conversationId in target.Focus)
            {
                try
                {
                    ConversationMembership? membership = await Membership.GetAsync(conversationId, cancellationToken);
                    if (membership is null || !membership.IsMember(target.UserId))
                    {
                        Targets.RemoveFocus(target, conversationId);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Kept until the next sweep.
                }
            }

            target.FocusValidatedTicks = now;
        }
    }

    private EncodedFrame EncodeFromSql(ChatMessageRecord record, DeliveryPath path)
    {
        ServerFrame frame = ChatFrames.MessageAppended(record, path);
        frame.Id = UuidV7.Shared.Next().ToString("D");
        Metrics.Encoded(DeliveryMetrics.Values.MessageAppended);
        return EncodedFrame.Encode(frame);
    }

    /// <summary>Stops the pipelines (host shutdown). The token source is only cancelled, never disposed: a pipeline may still read its token.</summary>
    public void Dispose() => _stopping.Cancel();
}
