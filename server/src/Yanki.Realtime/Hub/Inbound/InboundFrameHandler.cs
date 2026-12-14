using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The inbound pipeline (plan T7, T8; docs/protocol.md "Sınırlar ve hız", "Resume (M2)"). The read loop
/// never waits for SQL here: requests that expect a reply go to the connection's bounded, strictly ordered
/// queue and a single worker per connection answers them; a full queue answers the request
/// (<c>RATE_LIMITED</c>), never the connection. <c>Typing</c> is handled inline. The replay of a Hello runs
/// detached, after <c>Welcome</c> and the start of live delivery.
/// </summary>
internal sealed class InboundFrameHandler : IInboundFrameHandler, IDisposable
{
    /// <summary><c>retryAfterMs</c> of a request refused because the connection's queue is full.</summary>
    internal static readonly TimeSpan QueueFullRetryAfter = TimeSpan.FromMilliseconds(100);

    /// <summary>The M4 values a host without <see cref="IWelcomeFileLimits"/> announces: the contract's defaults.</summary>
    private static readonly WelcomeFileLimits DefaultFileLimits = new(FileContract.DefaultMaxFileBytes, UnscannedDownloadAllowed: false);

    private readonly RealtimeOptions _options;
    private readonly ChatOptions _chat;
    private readonly INodeInfo _nodeInfo;
    private readonly TimeProvider _time;
    private readonly InboundServices _services;
    private readonly InboundMetrics _metrics;
    private readonly RealtimeMetrics _realtimeMetrics;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _hellos;
    private readonly UserBudgetRegistry _budgets;
    private readonly InboundRequestProcessor _processor;
    private readonly ResumeReplayer _replayer;
    private readonly Lazy<CatchUpAdmission> _admission;
    private readonly CallAnnouncement _calls;
    private CatchUpAdmission? _ownAdmission;
    private readonly ConcurrentDictionary<Guid, InboundConnection> _connections = new();
    private readonly long _typingInterval;
    private int _noDeliveryLogged;

    public InboundFrameHandler(
        IOptions<RealtimeOptions> options,
        IOptions<ChatOptions> chatOptions,
        INodeInfo nodeInfo,
        TimeProvider timeProvider,
        IServiceProvider services,
        InboundMetrics metrics,
        RealtimeMetrics realtimeMetrics,
        ILogger<InboundFrameHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(chatOptions);
        _options = options.Value;
        _chat = chatOptions.Value;
        _nodeInfo = nodeInfo;
        _time = timeProvider;
        _services = new InboundServices(services);
        _metrics = metrics;
        _realtimeMetrics = realtimeMetrics;
        _logger = logger;
        _hellos = new SemaphoreSlim(_options.HelloMaxConcurrent, _options.HelloMaxConcurrent);
        _budgets = new UserBudgetRegistry(_options, timeProvider);
        _processor = new InboundRequestProcessor(_options, _chat, _services, timeProvider, metrics, realtimeMetrics, logger);
        // The node's catch-up admission is a singleton shared with /sync and /changes (InboundRegistration); a host that
        // registered none (the unit harness) gets one of the handler's own.
        _admission = new Lazy<CatchUpAdmission>(() => _services.CatchUpAdmission ?? (_ownAdmission = new CatchUpAdmission(_options, metrics)));
        _replayer = new ResumeReplayer(_options, () => _services.Reader, () => _services.Authz, () => _services.Memberships, () => _services.DeliveryMetrics, () => _admission.Value, metrics, timeProvider, logger);
        _typingInterval = (long)(_options.TypingMinIntervalMs * (double)timeProvider.TimestampFrequency / 1000);
        _calls = new CallAnnouncement(services, timeProvider, logger);
    }

    /// <summary>Authenticated connections this handler holds state for (tests and diagnostics).</summary>
    internal int ConnectionCount => _connections.Count;

    internal UserBudgetRegistry Budgets => _budgets;

    /// <summary>The catch-up admission the replays pass (tests).</summary>
    internal CatchUpAdmission CatchUpAdmission => _admission.Value;

    public async ValueTask<IDisposable> EnterHandshakeAsync(CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        await _hellos.WaitAsync(cancellationToken);
        _metrics.ConcurrencyWaited(Stopwatch.GetElapsedTime(started));
        return new HandshakeSlot(_hellos);
    }

    public ValueTask OnAuthenticatedAsync(IRealtimeConnection connection, Hello hello, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(hello);
        SessionPrincipal principal = connection.Principal
            ?? throw new InvalidOperationException("OnAuthenticatedAsync needs an authenticated connection.");

        // M4: a node announcing level 4 announces its file policy, read from a cache. Only the first connection of the
        // process (before any value was read) waits for it; everything below still runs before anything else is awaited.
        WelcomeFileLimits? fileLimits = null;
        ValueTask<WelcomeFileLimits>? pendingFiles = null;
        if (_services.FeatureLevel.AnnouncesM4)
        {
            if (_services.FileLimits is not { } source)
            {
                fileLimits = DefaultFileLimits;
            }
            else
            {
                ValueTask<WelcomeFileLimits> read = source.GetAsync(cancellationToken);
                if (read.IsCompletedSuccessfully)
                {
                    fileLimits = read.Result;
                }
                else
                {
                    pendingFiles = read;
                }
            }
        }

        // M5 (m5-calls): a node announcing level 5 announces the call settings and, while push is on, its key; from a
        // cache, so only the first connection of the process may wait for the key's read.
        CallWelcome? calls = null;
        ValueTask<CallWelcome>? pendingCalls = null;
        if (_services.FeatureLevel.AnnouncesM5)
        {
            ValueTask<CallWelcome> read = _calls.GetAsync(cancellationToken);
            if (read.IsCompletedSuccessfully)
            {
                calls = read.Result;
            }
            else
            {
                pendingCalls = read;
            }
        }

        if (pendingFiles is not null || pendingCalls is not null)
        {
            return AuthenticateAfterAsync(connection, hello, principal, fileLimits, pendingFiles, calls, pendingCalls);
        }

        Authenticate(connection, hello, principal, fileLimits, calls);
        return ValueTask.CompletedTask;
    }

    private async ValueTask AuthenticateAfterAsync(
        IRealtimeConnection connection,
        Hello hello,
        SessionPrincipal principal,
        WelcomeFileLimits? fileLimits,
        ValueTask<WelcomeFileLimits>? pendingFiles,
        CallWelcome? calls,
        ValueTask<CallWelcome>? pendingCalls)
    {
        if (pendingFiles is { } files)
        {
            fileLimits = await files;
        }

        if (pendingCalls is { } call)
        {
            calls = await call;
        }

        Authenticate(connection, hello, principal, fileLimits, calls);
    }

    private void Authenticate(IRealtimeConnection connection, Hello hello, SessionPrincipal principal, WelcomeFileLimits? fileLimits, CallWelcome? calls)
    {
        var state = new InboundConnection(connection, principal, _budgets.Attach(principal.UserId), _options.RequestQueueCapacity);
        if (!_connections.TryAdd(connection.ConnectionId, state))
        {
            _budgets.Detach(state.Budgets);
            state.Dispose();
            throw new InvalidOperationException("OnAuthenticatedAsync was called twice for one connection.");
        }

        // (1) Welcome first, (2) live delivery with the gate closed, both before anything is awaited.
        connection.Enqueue(Welcome(connection, principal, fileLimits, calls));

        IHubDelivery? delivery = _services.Delivery;
        ResumeRequest request = ResumeRequest.From(hello);
        if (delivery is null)
        {
            // Transitional: nothing delivers, so nothing can be replayed honestly.
            if (Interlocked.Exchange(ref _noDeliveryLogged, 1) == 0)
            {
                InboundLog.NoLiveDelivery(_logger);
            }

            if (request.NamesAnything)
            {
                connection.Enqueue(ServerFrames.ResyncRequired(full: true));
                _services.DeliveryMetrics?.Resync(DeliveryMetrics.Values.Inbound);
                connection.Enqueue(ServerFrames.ReplayComplete([]));
            }

            return;
        }

        if (!request.NamesAnything)
        {
            delivery.ActivateLive(connection, []);
            return;
        }

        if (request.UnionCount > _options.MaxResumeConversations)
        {
            delivery.ActivateLive(connection, []);
            connection.Enqueue(ServerFrames.ResyncRequired(full: true));
            _services.DeliveryMetrics?.Resync(DeliveryMetrics.Values.ReplayPlan);
            connection.Enqueue(ServerFrames.ReplayComplete([]));
            return;
        }

        if (request.Keys.Count == 0)
        {
            // Only keys that are not ids: all silently skipped.
            delivery.ActivateLive(connection, []);
            connection.Enqueue(ServerFrames.ReplayComplete([]));
            return;
        }

        if (!state.Budgets.TryTake(UserBudget.ReplayHello, _time, out _))
        {
            _metrics.RateLimited("replay_hello");
            delivery.ActivateLive(connection, []);
            state.Replay = Task.Run(() => _replayer.RunOverBudgetAsync(connection, principal, request, state.Closed), CancellationToken.None);
            return;
        }

        IReplayGate gate = delivery.ActivateLive(connection, request.Keys)
            ?? throw new InvalidOperationException("IHubDelivery.ActivateLive returned no gate for a non-empty set.");
        IReplayPause? pause = _services.PausePoints?.OnReplayStarting(connection);
        state.Replay = Task.Run(() => _replayer.RunAsync(connection, principal.UserId, request, gate, pause, state.Closed), CancellationToken.None);
        return;
    }

    public ValueTask<bool> HandleAsync(IRealtimeConnection connection, ClientFrame frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(frame);
        if (!_connections.TryGetValue(connection.ConnectionId, out InboundConnection? state))
        {
            return ValueTask.FromResult(false);
        }

        switch (frame.BodyCase)
        {
            case ClientFrame.BodyOneofCase.Typing:
                OnTyping(state, frame.Typing);
                return ValueTask.FromResult(true);

            case ClientFrame.BodyOneofCase.SendMessage:
            case ClientFrame.BodyOneofCase.DeleteMessage:
            case ClientFrame.BodyOneofCase.MarkRead:
            case ClientFrame.BodyOneofCase.Focus:
            case ClientFrame.BodyOneofCase.PresenceSubscribe:
            case ClientFrame.BodyOneofCase.EditMessage:
            case ClientFrame.BodyOneofCase.AddReaction:
            case ClientFrame.BodyOneofCase.RemoveReaction:
                Enqueue(state, frame);
                return ValueTask.FromResult(true);

            default:
                return ValueTask.FromResult(false);
        }
    }

    public void OnClosed(IRealtimeConnection connection)
    {
        if (connection is null || !_connections.TryRemove(connection.ConnectionId, out InboundConnection? state))
        {
            return;
        }

        if (state.TryRelease())
        {
            _budgets.Detach(state.Budgets);
            state.DisposeWhenIdle();
        }
    }

    public void Dispose()
    {
        _hellos.Dispose();
        _ownAdmission?.Dispose();
        foreach (InboundConnection state in _connections.Values)
        {
            state.TryRelease();
        }
    }

    /// <summary>
    /// <c>Welcome</c> with <c>limits</c> and, from M3, <c>featureLevel</c>. A node whose level is at least 3 fills every
    /// M3 limit (docs/protocol.md "Sınırlar ve hız (M3)") and announces whether it runs the loss audit ("Kayıp denetimi
    /// özeti (T12)"); the reaction rate is announced rounded up (P15 c). The level
    /// gates this announcement only (P19 b): every request is processed whatever it says.
    /// </summary>
    private ServerFrame Welcome(IRealtimeConnection connection, SessionPrincipal principal, WelcomeFileLimits? fileLimits, CallWelcome? calls)
    {
        NodeFeatureLevel level = _services.FeatureLevel;
        var limits = new ServerLimits
        {
            MaxBodyLength = (uint)_chat.MaxBodyLength,
            MaxMetadataBytes = (uint)_chat.MaxMetadataBytes,
            MaxFocus = (uint)_options.MaxFocus,
            MaxPresenceSubscriptions = (uint)_options.MaxPresenceSubscriptions,
            MaxResumeConversations = (uint)_options.MaxResumeConversations,
        };

        if (level.AnnouncesM3)
        {
            limits.MaxMentionsPerMessage = (uint)_chat.MaxMentionsPerMessage;
            limits.MaxReactionsPerMessage = (uint)_chat.MaxReactionsPerMessage;
            limits.EditWindowSeconds = (uint)Math.Max(0, _chat.EditWindowSeconds);
            limits.EveryoneMaxMembers = (uint)_chat.EveryoneMaxMembers;
            limits.ReactionsPerSecond = RateAnnouncement.ToWelcome(_options.UserReactionPerSecond);
            limits.ReactionBurst = (uint)_options.UserReactionBurst;

            // T12: not a limit; false (the default) is absent on the wire, so a node with the audit off sends the
            // bytes it sent before the field existed.
            limits.LossAuditEnabled = _services.LossAuditEnabled;
        }

        // M4 (docs/protocol.md "Düzey 4 (T14)"): only on a node announcing level 4, so a level-3 Welcome keeps its bytes.
        // The flag is not a limit: false (the default) is absent on the wire.
        if (level.AnnouncesM4 && fileLimits is not null)
        {
            limits.MaxFileBytes = (uint)Math.Clamp(fileLimits.MaxFileBytes, 1, FileContract.MaxFileBytesCeiling);
            limits.UnscannedDownloadAllowed = fileLimits.UnscannedDownloadAllowed;
        }

        // M5 (docs/protocol.md "Düzey 5 (T16)"): only on a node announcing level 5, so a level-4 Welcome keeps its bytes.
        if (level.AnnouncesM5 && calls is not null)
        {
            CallAnnouncement.Fill(limits, calls);
        }

        ServerFrame welcome = ServerFrames.Welcome(
            sessionId: connection.ConnectionId,
            userId: principal.UserId,
            nodeId: _nodeInfo.NodeId,
            serverTime: _time.GetUtcNow(),
            heartbeatIntervalMs: _options.HeartbeatIntervalMs,
            serverVersion: _nodeInfo.Version,
            limits: limits);
        welcome.Welcome.FeatureLevel = (uint)Math.Max(0, level.Level);
        return welcome;
    }

    /// <summary>Queues a request for the worker, or answers it from the read loop (no rid, full queue).</summary>
    private void Enqueue(InboundConnection state, ClientFrame frame)
    {
        long received = Stopwatch.GetTimestamp();
        string type = ServerFrames.TypeTag(frame);
        if (frame.Rid.Length == 0)
        {
            _realtimeMetrics.ErrorRaised(ErrorCode.InvalidFrame);
            state.Connection.Enqueue(ServerFrames.Error(ErrorCode.InvalidFrame, "The request has no rid."));
            _metrics.RequestAnswered(type, ErrorCode.InvalidFrame, received);
            return;
        }

        if (!state.Requests.Writer.TryWrite(new InboundRequest(frame, received)))
        {
            _metrics.RateLimited("request_queue");
            _realtimeMetrics.ErrorRaised(ErrorCode.RateLimited);
            state.Connection.Enqueue(ServerFrames.Error(
                ErrorCode.RateLimited,
                "Too many requests in flight on this connection; retry later.",
                frame.Rid,
                RequestRules.RetryAfterMs(QueueFullRetryAfter)));
            _metrics.RequestAnswered(type, ErrorCode.RateLimited, received);
            return;
        }

        // Calls for one connection never overlap, so the first request starts the worker exactly once.
        state.Worker ??= Task.Run(() => _processor.RunAsync(state), CancellationToken.None);
    }

    /// <summary>
    /// <c>Typing</c>: accepted only for a conversation in the connection's authorised focus set and at most
    /// once per <c>TypingMinIntervalMs</c>; everything else is dropped silently (docs/protocol.md "Odak ve typing").
    /// </summary>
    private void OnTyping(InboundConnection state, Typing typing)
    {
        IHubDelivery? delivery = _services.Delivery;
        if (delivery is null
            || !RequestRules.TryParseId(typing.ConversationId, out Guid conversationId)
            || !delivery.IsFocused(state.Connection, conversationId))
        {
            return;
        }

        long now = _time.GetTimestamp();
        if (state.LastTypingTimestamp != long.MinValue && now - state.LastTypingTimestamp < _typingInterval)
        {
            return;
        }

        state.LastTypingTimestamp = now;
        delivery.PublishTyping(state.Connection, conversationId);
    }

    private sealed class HandshakeSlot(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
