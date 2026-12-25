using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Ids;
using Yanki.Core.Sessions;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Hub.Delivery;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>
/// The delivery tests run one at a time: each kit's instrument dump listens to every meter named
/// <c>Yanki.Realtime</c> in the process, so counts must not mix between tests.
/// </summary>
[CollectionDefinition(Collection)]
public sealed class DeliveryInstruments
{
    public const string Collection = "delivery-instruments";
}

/// <summary>
/// Local delivery wired with in-memory fakes of the data readers and the bus, and real connections whose
/// sockets record what the writer loop sends.
/// </summary>
internal sealed class DeliveryTestKit : IAsyncDisposable
{
    private readonly TestMeterFactory _meterFactory = new();
    private readonly ServiceProvider _services;
    // Connections may be made from many threads at once (PresenceSessionTests' wave).
    private readonly System.Collections.Concurrent.ConcurrentQueue<(ClientConnection Connection, Task Writer)> _connections = new();

    public DeliveryTestKit(Action<RealtimeOptions>? configure = null, TimeProvider? timeProvider = null)
    {
        Options = new RealtimeOptions();
        configure?.Invoke(Options);
        TimeProvider = timeProvider ?? TimeProvider.System;

        Dump = new YankiInstrumentDump();
        RealtimeMetrics = new RealtimeMetrics(_meterFactory);
        Metrics = new DeliveryMetrics(_meterFactory);

        _services = new ServiceCollection()
            .AddSingleton<IConversationReader>(Conversations)
            .AddSingleton<IDeliveryReader>(Reader)
            .BuildServiceProvider();
        var readers = new DeliveryReaders(_services);
        IOptions<RealtimeOptions> options = Microsoft.Extensions.Options.Options.Create(Options);
        Cache = new MemberCache(readers, Metrics, TimeProvider, options);
        Targets = new LocalTargets();
        Presence = new PresenceDirectory(Bus, Metrics, options);
        Delivery = new LocalDelivery(options, Bus, Cache, Targets, Presence, readers, Metrics, TimeProvider, NullLogger<LocalDelivery>.Instance);
        CatchUp = new CatchUpRunner(Delivery, readers, Metrics, TimeProvider, NullLogger<CatchUpRunner>.Instance);
    }

    public RealtimeOptions Options { get; }

    public TimeProvider TimeProvider { get; }

    public YankiInstrumentDump Dump { get; }

    public RealtimeMetrics RealtimeMetrics { get; }

    public DeliveryMetrics Metrics { get; }

    public FakeConversationReader Conversations { get; } = new();

    public FakeDeliveryReader Reader { get; } = new();

    public RecordingBus Bus { get; } = new();

    public MemberCache Cache { get; }

    public LocalTargets Targets { get; }

    public PresenceDirectory Presence { get; }

    public LocalDelivery Delivery { get; }

    public CatchUpRunner CatchUp { get; }

    /// <summary>An authenticated connection of <paramref name="userId"/> with its writer loop running.</summary>
    public ClientConnection Connect(Guid userId, WebSocket? socket = null, bool startWriter = true, Guid? sessionId = null)
    {
        var connection = new ClientConnection(
            UuidV7.Shared.Next(), socket ?? new RecordingSocket(), Options, RealtimeMetrics, TimeProvider, NullLogger.Instance, null, Metrics);
        connection.AttachPrincipal(new SessionPrincipal(sessionId ?? UuidV7.Shared.Next(), userId, "corp.example", null, "user", false), "", "test");
        Task writer = startWriter ? connection.RunOutboundAsync(CancellationToken.None) : Task.CompletedTask;
        _connections.Enqueue((connection, writer));
        return connection;
    }

    /// <summary>A connection that is a live target.</summary>
    public ClientConnection ConnectLive(Guid userId, WebSocket? socket = null, Guid? sessionId = null)
    {
        ClientConnection connection = Connect(userId, socket, sessionId: sessionId);
        Delivery.ActivateLive(connection, []);
        return connection;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}.");
            }

            await Task.Delay(5);
        }
    }

    public static ChatMessageRecord Message(Guid conversationId, long seq, Guid? sender = null) =>
        new(UuidV7.Shared.Next(), conversationId, seq, 0, sender ?? Guid.Empty, UuidV7.Shared.Next(), $"body {seq}", null,
            DateTime.UtcNow, null);

    public static ConversationMembersSnapshot Members(Guid conversationId, long membersRev, params Guid[] userIds) =>
        new(conversationId, ConversationType.Group, membersRev,
            [.. userIds.Select(id => new MemberRecord(id, ConversationRole.Member, 1, DateTime.UtcNow))]);

    public async ValueTask DisposeAsync()
    {
        foreach ((ClientConnection connection, Task writer) in _connections)
        {
            connection.RequestClose(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done");
            await writer.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Delivery.Dispose();
        Dump.Dispose();
        Metrics.Dispose();
        RealtimeMetrics.Dispose();
        _meterFactory.Dispose();
        await _services.DisposeAsync();
    }
}

/// <summary>Records every text frame the writer loop sends.</summary>
internal sealed class RecordingSocket : WebSocket
{
    private readonly ConcurrentQueue<string> _sent = new();
    private WebSocketState _state = WebSocketState.Open;

    public IReadOnlyCollection<string> Sent => _sent;

    /// <summary>Sent frames whose JSON contains <paramref name="fragment"/>.</summary>
    public int Count(string fragment) => _sent.Count(s => s.Contains(fragment, StringComparison.Ordinal));

    public override WebSocketCloseStatus? CloseStatus => null;

    public override string? CloseStatusDescription => null;

    public override WebSocketState State => _state;

    public override string? SubProtocol => null;

    public override void Abort() => _state = WebSocketState.Aborted;

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

    public override void Dispose() => _state = WebSocketState.Closed;

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
        Task.FromCanceled<WebSocketReceiveResult>(new CancellationToken(canceled: true));

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        _sent.Enqueue(Encoding.UTF8.GetString(buffer.AsSpan()));
        return Task.CompletedTask;
    }

    public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        _sent.Enqueue(Encoding.UTF8.GetString(buffer.Span));
        return ValueTask.CompletedTask;
    }
}

/// <summary>A bus that records what is published and delivers nothing.</summary>
internal sealed class RecordingBus : IClusterBus
{
    public ConcurrentQueue<ClusterEvent> Published { get; } = new();

    public ConcurrentQueue<(Guid[] Online, Guid[] Offline)> Presence { get; } = new();

    /// <summary>Every delta as published, sessions included (M5, P22).</summary>
    public ConcurrentQueue<ClusterPresence> Deltas { get; } = new();

    public IDisposable Subscribe(IClusterReceiver handler) => new NoSubscription();

    public void Publish(ClusterEvent clusterEvent) => Published.Enqueue(clusterEvent);

    public void CatchUpRunStarted(ClusterLinkEvent linkEvent, DateTime startedUtc)
    {
    }

    public void PublishPresence(ClusterPresence presence)
    {
        Deltas.Enqueue(presence);
        if (presence.OnlineUserIds.Count > 0 || presence.OfflineUserIds.Count > 0)
        {
            Presence.Enqueue(([.. presence.OnlineUserIds], [.. presence.OfflineUserIds]));
        }
    }

    private sealed class NoSubscription : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>Member lists by conversation; counts loads.</summary>
internal sealed class FakeConversationReader : IConversationReader
{
    private readonly ConcurrentDictionary<Guid, ConversationMembersSnapshot> _members = new();
    private int _loads;

    public int Loads => Volatile.Read(ref _loads);

    /// <summary>When set, a load waits for it (an event must wait for the reload).</summary>
    public TaskCompletionSource? LoadGate { get; set; }

    /// <summary>When set, a load fails as SQL being unreachable does.</summary>
    public bool Fail { get; set; }

    public void Set(ConversationMembersSnapshot snapshot) => _members[snapshot.ConversationId] = snapshot;

    public async Task<ConversationMembersSnapshot?> ReadMembersAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _loads);
        if (LoadGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (Fail)
        {
            throw new DataUnavailableException();
        }

        return _members.GetValueOrDefault(conversationId);
    }

    public Task<IReadOnlyList<SyncConversationRecord>> ReadSyncAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<HistoryPage?> ReadHistoryAsync(Guid conversationId, Guid userId, HistoryQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ChangesPage?> ReadChangesAsync(Guid conversationId, Guid userId, long sinceRev, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>Stored messages for gap fills; queued pages for catch-up; a switch to make reads fail.</summary>
internal sealed class FakeDeliveryReader : IDeliveryReader
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<long, ChatMessageRecord>> _messages = new();
    private readonly ConcurrentQueue<RecentPage> _recent = new();
    private int _forwardReads;
    private int _recentReads;

    public int ForwardReads => Volatile.Read(ref _forwardReads);

    public int RecentReads => Volatile.Read(ref _recentReads);

    /// <summary>Each fails one catch-up read, in order.</summary>
    public ConcurrentQueue<Exception> RecentFailures { get; } = new();

    public bool Fail { get; set; }

    public long MembersRev { get; set; } = 1;

    public void Store(ChatMessageRecord message) =>
        _messages.GetOrAdd(message.ConversationId, static _ => new())[message.Seq] = message;

    public void QueueRecent(RecentPage page) => _recent.Enqueue(page);

    public Task<ForwardPage?> ReadForwardAsync(Guid conversationId, long afterSeq, long? throughSeq, int limit, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _forwardReads);
        if (Fail)
        {
            throw new DataUnavailableException();
        }

        if (!_messages.TryGetValue(conversationId, out ConcurrentDictionary<long, ChatMessageRecord>? stored))
        {
            return Task.FromResult<ForwardPage?>(null);
        }

        List<ChatMessageRecord> rows = [.. stored.Values
            .Where(m => m.Seq > afterSeq && (throughSeq is null || m.Seq <= throughSeq))
            .OrderBy(m => m.Seq)
            .Take(limit)];
        long lastSeq = stored.Keys.DefaultIfEmpty(0).Max();
        return Task.FromResult<ForwardPage?>(new ForwardPage(conversationId, rows, lastSeq, MembersRev));
    }

    public Task<RecentPage> ReadRecentAsync(DateTime fromUtc, Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _recentReads);
        return RecentFailures.TryDequeue(out Exception? failure)
            ? Task.FromException<RecentPage>(failure)
            : Task.FromResult(_recent.TryDequeue(out RecentPage? page) ? page : new RecentPage([], null));
    }

    public Task<IReadOnlyList<ReplayReadResult>> ReadReplayAsync(Guid userId, IReadOnlyList<ReplayRead> reads, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
