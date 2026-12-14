using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Identity;
using Yanki.Core.Operations;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Realtime.Protocol;

namespace Yanki.UnitTests.Realtime.Inbound;

/// <summary>The handler under test with fake command, delivery, data and presence layers.</summary>
internal sealed class InboundHarness : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly TestMeterFactory _meters = new();

    public InboundHarness(
        Action<RealtimeOptions>? configure = null,
        Action<ChatOptions>? configureChat = null,
        int featureLevel = NodeFeatureLevel.Current,
        bool lossAudit = false)
    {
        configure?.Invoke(Options);
        configureChat?.Invoke(Chat);
        DeliveryMetrics = new DeliveryMetrics(_meters);
        _services = new ServiceCollection()
            .AddSingleton(new NodeFeatureLevel(featureLevel))
            .AddSingleton<ILossAuditRecorder>(lossAudit ? new EnabledLossAuditRecorder() : new DisabledLossAuditRecorder())
            .AddSingleton(DeliveryMetrics)
            .AddSingleton<IHubDelivery>(Delivery)
            .AddSingleton<IChatCommands>(Commands)
            .AddSingleton<IDeliveryReader>(Reader)
            .AddSingleton<IAuthz>(Authz)
            .AddSingleton<IPresenceDirectory>(Presence)
            .AddSingleton<IReplayPausePoints>(new PausePoints(this))
            .BuildServiceProvider();
        Handler = new InboundFrameHandler(
            Microsoft.Extensions.Options.Options.Create(Options),
            Microsoft.Extensions.Options.Options.Create(Chat),
            new FakeNode(),
            Time,
            _services,
            new InboundMetrics(_meters),
            new RealtimeMetrics(_meters),
            NullLogger<InboundFrameHandler>.Instance);
    }

    public RealtimeOptions Options { get; } = new();

    public ChatOptions Chat { get; } = new();

    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    public FakeDelivery Delivery { get; } = new();

    public FakeCommands Commands { get; } = new();

    public FakeReader Reader { get; } = new();

    public FakeAuthz Authz { get; } = new();

    public FakePresence Presence { get; } = new();

    public InboundFrameHandler Handler { get; }

    /// <summary>Where the inbound paths count their <c>ResyncRequired</c> frames.</summary>
    public DeliveryMetrics DeliveryMetrics { get; }

    /// <summary>Runs where a replay can be held (<see cref="IReplayPause.BeforeFirstReadAsync"/>); null runs straight through.</summary>
    public Func<IRealtimeConnection, Func<ValueTask>?>? BeforeFirstReplayRead { get; set; }

    /// <summary>Connects, answers the Hello and returns the connection (Welcome is its first frame).</summary>
    public async Task<FakeConnection> ConnectAsync(Guid userId, Hello? hello = null)
    {
        var connection = new FakeConnection(userId, Options.OutboundQueueCapacity);
        using (await Handler.EnterHandshakeAsync(CancellationToken.None))
        {
            await Handler.OnAuthenticatedAsync(connection, hello ?? new Hello { ProtoVersion = 1 }, CancellationToken.None);
        }

        return connection;
    }

    public ValueTask<bool> SendAsync(FakeConnection connection, ClientFrame frame) =>
        Handler.HandleAsync(connection, frame, CancellationToken.None);

    public void Dispose()
    {
        Handler.Dispose();
        _services.Dispose();
        DeliveryMetrics.Dispose();
        _meters.Dispose();
    }

    private sealed class PausePoints(InboundHarness harness) : IReplayPausePoints
    {
        public IReplayPause? OnReplayStarting(IRealtimeConnection connection) =>
            harness.BeforeFirstReplayRead?.Invoke(connection) is { } before ? new Pause(before) : null;

        private sealed class Pause(Func<ValueTask> before) : IReplayPause
        {
            public ValueTask BeforeFirstReadAsync(CancellationToken cancellationToken) => before();

            public ValueTask AfterFirstBoundsAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeNode : INodeInfo
    {
        public string NodeId => "node-test";

        public NodeRole Roles => NodeRole.Api;

        public string Version => "0.0.0-test";

        public string HostName => "test";

        public DateTimeOffset StartedAt => DateTimeOffset.UnixEpoch;
    }
}

/// <summary>
/// A connection that records every frame. <see cref="QueuedFrames"/> counts frames the "client" has not read
/// yet; <see cref="AutoDrain"/> false lets a test hold them to exercise flow control.
/// </summary>
internal sealed class FakeConnection(Guid userId, int capacity) : IRealtimeConnection, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<ServerFrame> _frames = [];
    private readonly SemaphoreSlim _arrived = new(0);
    private int _queued;
    private int _read;

    public Guid ConnectionId { get; } = Guid.CreateVersion7();

    public SessionPrincipal? Principal { get; } = new(Guid.CreateVersion7(), userId, "corp.example", null, "user", false);

    public Guid? UserId => userId;

    public string DeviceId => string.Empty;

    public string Platform => string.Empty;

    public string? RemoteAddress => null;

    public DateTimeOffset ConnectedAt => DateTimeOffset.UtcNow;

    public bool IsClosing { get; set; }

    public bool AutoDrain { get; set; } = true;

    public int QueuedFrames => Volatile.Read(ref _queued);

    /// <summary>The highest <see cref="QueuedFrames"/> ever seen.</summary>
    public int PeakQueued { get; private set; }

    public int Overflows { get; private set; }

    public IReadOnlyList<ServerFrame> Frames
    {
        get
        {
            lock (_gate)
            {
                return [.. _frames];
            }
        }
    }

    public bool Enqueue(ServerFrame frame, bool ephemeral = false)
    {
        if (IsClosing)
        {
            return false;
        }

        lock (_gate)
        {
            if (!AutoDrain && _queued >= capacity)
            {
                Overflows++;
                return false;
            }

            _frames.Add(frame);
            if (!AutoDrain)
            {
                _queued++;
                PeakQueued = Math.Max(PeakQueued, _queued);
            }
        }

        _arrived.Release();
        return true;
    }

    public void Dispose() => _arrived.Dispose();

    /// <summary>The client reads up to <paramref name="count"/> frames.</summary>
    public void Drain(int count = int.MaxValue)
    {
        lock (_gate)
        {
            _queued -= Math.Min(count, _queued);
        }
    }

    /// <summary>The next frame not yet returned by this method.</summary>
    public async Task<ServerFrame> NextAsync(TimeSpan? timeout = null)
    {
        if (!await _arrived.WaitAsync(timeout ?? TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException($"No frame after {_read} frames.");
        }

        lock (_gate)
        {
            return _frames[_read++];
        }
    }

    /// <summary>Frames until (and including) the first one matching <paramref name="last"/>.</summary>
    public async Task<List<ServerFrame>> UntilAsync(Func<ServerFrame, bool> last)
    {
        var frames = new List<ServerFrame>();
        while (true)
        {
            ServerFrame frame = await NextAsync();
            frames.Add(frame);
            if (last(frame))
            {
                return frames;
            }
        }
    }
}

/// <summary>
/// Local delivery as the contract describes it (IHubDelivery, IReplayGate): a shared buffer for the gated
/// conversations, release above the bounds on Complete, ResyncRequired and open gate on overflow or Abandon.
/// </summary>
internal sealed class FakeDelivery : IHubDelivery
{
    private readonly ConcurrentDictionary<Guid, FakeGate> _gates = new();
    private readonly ConcurrentDictionary<Guid, IReadOnlyCollection<Guid>> _focus = new();
    private readonly ConcurrentDictionary<Guid, bool> _activated = new();

    public int BufferCapacity { get; set; } = 256;

    public int ActivateCalls { get; private set; }

    public IReadOnlyCollection<Guid>? LastGated { get; private set; }

    public List<(Guid Connection, Guid Conversation)> Typings { get; } = [];

    public IReplayGate? ActivateLive(IRealtimeConnection connection, IReadOnlyCollection<Guid> gatedConversationIds)
    {
        ActivateCalls++;
        LastGated = [.. gatedConversationIds];
        FakeGate? gate = null;
        if (gatedConversationIds.Count > 0)
        {
            // The gate is in place before the connection becomes a target: activation is atomic with it.
            gate = new FakeGate((FakeConnection)connection, gatedConversationIds, BufferCapacity);
            _gates[connection.ConnectionId] = gate;
        }

        _activated[connection.ConnectionId] = true;
        return gate;
    }

    /// <summary>A live message event for one connection, through its gate when it has one; nothing before activation.</summary>
    public void Deliver(FakeConnection connection, ServerFrame frame)
    {
        if (!_activated.ContainsKey(connection.ConnectionId))
        {
            return;
        }

        if (_gates.TryGetValue(connection.ConnectionId, out FakeGate? gate))
        {
            gate.Live(frame);
        }
        else
        {
            connection.Enqueue(frame);
        }
    }

    public FakeGate? GateOf(IRealtimeConnection connection) => _gates.GetValueOrDefault(connection.ConnectionId);

    public void SetFocus(IRealtimeConnection connection, IReadOnlyCollection<Guid> conversationIds) =>
        _focus[connection.ConnectionId] = [.. conversationIds];

    public bool IsFocused(IRealtimeConnection connection, Guid conversationId) =>
        _focus.TryGetValue(connection.ConnectionId, out IReadOnlyCollection<Guid>? set) && set.Contains(conversationId);

    public void PublishTyping(IRealtimeConnection connection, Guid conversationId)
    {
        lock (Typings)
        {
            Typings.Add((connection.ConnectionId, conversationId));
        }
    }
}

internal sealed class FakeGate(FakeConnection connection, IReadOnlyCollection<Guid> gated, int capacity) : IReplayGate
{
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _held = [.. gated];
    private readonly List<ServerFrame> _buffer = [];

    public List<(Guid Conversation, long? ThroughSeq, long? ThroughRev)> Completed { get; } = [];

    public List<Guid> Abandoned { get; } = [];

    public bool Disposed { get; private set; }

    public void Live(ServerFrame frame)
    {
        Guid c = Conversation(frame);
        lock (_gate)
        {
            if (!_held.Contains(c))
            {
                connection.Enqueue(frame);
                return;
            }

            if (_buffer.Count >= capacity)
            {
                _buffer.RemoveAll(f => Conversation(f) == c);
                _held.Remove(c);
                connection.Enqueue(Resync(c));
                return;
            }

            _buffer.Add(frame);
        }
    }

    public async ValueTask<bool> WaitForRoomAsync(CancellationToken cancellationToken)
    {
        while (connection.QueuedFrames >= 128)
        {
            if (connection.IsClosing)
            {
                return false;
            }

            await Task.Delay(1, cancellationToken);
        }

        return !connection.IsClosing;
    }

    public bool TryEnqueueReplay(Guid conversationId, ServerFrame frame)
    {
        lock (_gate)
        {
            return _held.Contains(conversationId) && connection.Enqueue(frame);
        }
    }

    public bool Complete(Guid conversationId, long? throughSeq, long? throughRev)
    {
        lock (_gate)
        {
            if (!_held.Remove(conversationId))
            {
                return false;
            }

            Completed.Add((conversationId, throughSeq, throughRev));
            foreach (ServerFrame frame in _buffer.Where(f => Conversation(f) == conversationId).ToList())
            {
                _buffer.Remove(frame);
                bool newer = frame.BodyCase == ServerFrame.BodyOneofCase.MessageAppended
                    ? throughSeq is null || frame.MessageAppended.Message.Seq > throughSeq
                    : throughRev is null || frame.MessageChanged.Message.Rev > throughRev;
                if (newer)
                {
                    connection.Enqueue(frame);
                }
            }

            return true;
        }
    }

    public void Abandon(Guid conversationId)
    {
        lock (_gate)
        {
            if (!_held.Remove(conversationId))
            {
                return;
            }

            Abandoned.Add(conversationId);
            _buffer.RemoveAll(f => Conversation(f) == conversationId);
            connection.Enqueue(Resync(conversationId));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Disposed = true;
            foreach (Guid c in _held.ToList())
            {
                Abandon(c);
            }
        }
    }

    private static ServerFrame Resync(Guid c) => ServerFrames.ResyncRequired(false, [c.ToString("D")]);

    private static Guid Conversation(ServerFrame frame) => Guid.Parse(frame.BodyCase == ServerFrame.BodyOneofCase.MessageAppended
        ? frame.MessageAppended.Message.ConversationId
        : frame.MessageChanged.Message.ConversationId);
}

/// <summary>Commands that answer from a script; a send can be held open with <see cref="HoldSends"/>.</summary>
internal sealed class FakeCommands : IChatCommands
{
    private long _seq;

    public ConcurrentQueue<object> Calls { get; } = new();

    public TaskCompletionSource? HoldSends { get; set; }

    public Func<SendCommand, SendOutcome>? OnSend { get; set; }

    public Func<DeleteCommand, DeleteOutcome>? OnDelete { get; set; }

    public async ValueTask<SendOutcome> SendAsync(SendCommand command, CancellationToken cancellationToken)
    {
        Calls.Enqueue(command);
        if (HoldSends is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        return OnSend?.Invoke(command)
            ?? new SendOutcome(ChatCommandStatus.Ok, Guid.CreateVersion7(), Interlocked.Increment(ref _seq), DateTime.UtcNow);
    }

    public ValueTask<DeleteOutcome> DeleteAsync(DeleteCommand command, CancellationToken cancellationToken)
    {
        Calls.Enqueue(command);
        return ValueTask.FromResult(OnDelete?.Invoke(command) ?? new DeleteOutcome(ChatCommandStatus.Ok, command.MessageId, 1));
    }

    public ValueTask<MarkReadOutcome> MarkReadAsync(MarkReadCommand command, CancellationToken cancellationToken)
    {
        Calls.Enqueue(command);
        return ValueTask.FromResult(new MarkReadOutcome(ChatCommandStatus.Ok, command.Seq, Advanced: true));
    }

    public Func<EditCommand, EditOutcome>? OnEdit { get; set; }

    public Func<ReactionCommand, ReactionOutcome>? OnReact { get; set; }

    public ValueTask<EditOutcome> EditAsync(EditCommand command, CancellationToken cancellationToken)
    {
        Calls.Enqueue(command);
        return ValueTask.FromResult(OnEdit?.Invoke(command) ?? new EditOutcome(ChatCommandStatus.Ok, command.MessageId, 7));
    }

    public ValueTask<ReactionOutcome> ReactAsync(ReactionCommand command, CancellationToken cancellationToken)
    {
        Calls.Enqueue(command);
        return ValueTask.FromResult(OnReact?.Invoke(command) ?? new ReactionOutcome(ChatCommandStatus.Ok, command.MessageId, 8));
    }
}

internal sealed class FakeAuthz : IAuthz
{
    public HashSet<Guid> Readable { get; } = [];

    public ValueTask<bool> IsAllowedAsync(SessionPrincipal principal, AuthzAction action, CancellationToken cancellationToken) =>
        ValueTask.FromResult(false);

    public ValueTask<bool> IsAllowedAsync(SessionPrincipal principal, ConversationAction action, Guid conversationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Readable.Contains(conversationId));
}

internal sealed class FakePresence : IPresenceDirectory
{
    public PresenceSubscribeResult ReplaceSubscriptions(IRealtimeConnection connection, IReadOnlyList<Guid> userIds, Action<IReadOnlyList<PresenceEntry>> writeReply)
    {
        writeReply([.. userIds.Select(u => new PresenceEntry { UserId = u.ToString("D"), Status = PresenceStatus.Offline })]);
        return PresenceSubscribeResult.Accepted;
    }

    public PresenceStatus GetStatus(Guid userId) => PresenceStatus.Offline;

    public bool IsSessionConnected(Guid sessionId) => false;
}

/// <summary>
/// An in-memory conversation store behind <see cref="IDeliveryReader.ReadReplayAsync"/> with the
/// contract's semantics (membership and visibility in the read, bounds from the same snapshot).
/// </summary>
internal sealed class FakeReader : IDeliveryReader
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Conv> _conversations = [];
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Called before each read; a test can block or fail it.</summary>
    public Func<IReadOnlyList<ReplayRead>, Task>? BeforeRead { get; set; }

    public Guid AddConversation(IEnumerable<Guid> members, int messages = 0, long visibleFromSeq = 1)
    {
        var conv = new Conv(Guid.CreateVersion7());
        foreach (Guid m in members)
        {
            conv.Members[m] = visibleFromSeq;
        }

        lock (_gate)
        {
            _conversations[conv.Id] = conv;
        }

        for (int i = 0; i < messages; i++)
        {
            Append(conv.Id, members.First());
        }

        return conv.Id;
    }

    /// <summary>Commits a message; <paramref name="publish"/> runs before any later read sees the store (commit, then publish).</summary>
    public ChatMessageRecord Append(Guid conversationId, Guid sender, Action<ChatMessageRecord>? publish = null)
    {
        lock (_gate)
        {
            Conv conv = _conversations[conversationId];
            var record = new ChatMessageRecord(Guid.CreateVersion7(), conversationId, conv.Messages.Count + 1, 0, sender, Guid.CreateVersion7(), "x", null, DateTime.UtcNow, null);
            conv.Messages.Add(record);
            publish?.Invoke(record);
            return record;
        }
    }

    public ChatMessageRecord Delete(Guid conversationId, long seq)
    {
        lock (_gate)
        {
            Conv conv = _conversations[conversationId];
            conv.LastRev++;
            ChatMessageRecord record = conv.Messages[(int)seq - 1] with { Rev = conv.LastRev, Body = null, DeletedAt = DateTime.UtcNow };
            conv.Messages[(int)seq - 1] = record;
            return record;
        }
    }

    public void RemoveMember(Guid conversationId, Guid userId)
    {
        lock (_gate)
        {
            _conversations[conversationId].Members.Remove(userId);
        }
    }

    public async Task<IReadOnlyList<ReplayReadResult>> ReadReplayAsync(Guid userId, IReadOnlyList<ReplayRead> reads, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        if (BeforeRead is { } before)
        {
            await before(reads);
        }

        var results = new List<ReplayReadResult>();
        lock (_gate)
        {
            foreach (ReplayRead read in reads)
            {
                if (!_conversations.TryGetValue(read.ConversationId, out Conv? conv) || !conv.Members.TryGetValue(userId, out long v))
                {
                    continue;
                }

                long lastSeq = conv.Messages.Count;
                long throughSeq = read.ThroughSeq ?? lastSeq;
                long throughRev = read.ThroughRev ?? conv.LastRev;
                List<ChatMessageRecord> appended = [];
                List<ChatMessageRecord> changed = [];
                bool appendedComplete = true;
                bool changedComplete = true;
                if (read.AfterSeq is { } afterSeq && read.Limit > 0)
                {
                    long from = Math.Max(afterSeq, v - 1);
                    List<ChatMessageRecord> all = [.. conv.Messages.Where(m => m.Seq > from && m.Seq <= throughSeq)];
                    appended = [.. all.Take(read.Limit)];
                    appendedComplete = all.Count <= read.Limit;
                }

                if (read.AfterRev is { } afterRev && read.Limit > 0)
                {
                    List<ChatMessageRecord> all = [.. conv.Messages.Where(m => m.Seq >= v && m.Rev > afterRev && m.Rev <= throughRev).OrderBy(m => m.Rev)];
                    changed = [.. all.Take(read.Limit)];
                    changedComplete = all.Count <= read.Limit;
                }

                results.Add(new ReplayReadResult(conv.Id, throughSeq, throughRev, lastSeq, conv.LastRev, v, 1, appended, changed, appendedComplete, changedComplete));
            }
        }

        return results;
    }

    public Task<ForwardPage?> ReadForwardAsync(Guid conversationId, long afterSeq, long? throughSeq, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<RecentPage> ReadRecentAsync(DateTime fromUtc, Guid? afterId, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    private sealed class Conv(Guid id)
    {
        public Guid Id { get; } = id;

        public Dictionary<Guid, long> Members { get; } = [];

        public List<ChatMessageRecord> Messages { get; } = [];

        public long LastRev { get; set; }
    }
}

/// <summary>The recorder of a node with <c>Yanki:Operations:LossAuditEnabled</c> on; records nothing here.</summary>
internal sealed class EnabledLossAuditRecorder : ILossAuditRecorder
{
    public bool Enabled => true;

    public void Synced(LossAuditSighting sighting)
    {
    }

    public void DigestRequested(LossAuditSighting sighting)
    {
    }

    public void Completed(LossAuditCompletion completion)
    {
    }
}
