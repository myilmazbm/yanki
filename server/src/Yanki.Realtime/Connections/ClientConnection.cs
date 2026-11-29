using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Yanki.Core.Ids;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Connections;

/// <summary>
/// Told when the outbound queue's overflow policy queued a <c>ResyncRequired</c> (the replay gate opens the
/// conversation, docs/protocol.md "Kapi ve tampon" (resume gate)). Called outside the queue's lock, from any producer
/// thread; implementations lock themselves.
/// </summary>
internal interface IOutboundResyncObserver
{
    /// <summary><c>ResyncRequired{conversationIds:[C]}</c> was queued (or one was already pending).</summary>
    void OnConversationResync(Guid conversationId);

    /// <summary><c>ResyncRequired{full:true}</c> replaced the queue.</summary>
    void OnFullResync();
}

/// <summary>
/// One accepted realtime WebSocket connection: identity, a bounded outbound queue and the single
/// writer loop that drains it. Producers never block and never throw. When a durable frame does not fit, the
/// queued frames of its conversation are replaced by one <c>ResyncRequired{conversationIds:[C]}</c>; when the
/// frame has no conversation, or the queue holds none of it, the queue is discarded and a single
/// <c>ResyncRequired{full:true}</c> takes its place (docs/protocol.md "Sinirlar ve hiz" (limits)).
/// </summary>
/// <remarks>
/// Reading from the socket is driven by <see cref="RealtimeConnectionHandler"/> on the request
/// thread; a WebSocket supports one concurrent send and one concurrent receive, so the writer loop
/// and the reader loop can run in parallel safely. Shared event frames (<see cref="EncodedFrame"/>) are
/// written as they are; per-connection frames are encoded by the writer.
/// </remarks>
public sealed class ClientConnection : IRealtimeConnection
{
    private const string OverflowTypeTag = "overflow";

    private static readonly Func<Guid, ServerFrame> ConversationResyncFrame = static conversationId =>
        WithSharedId(ServerFrames.ResyncRequired(full: false, [conversationId.ToString("D")]));

    private static readonly Func<ServerFrame> FullResyncFrame = static () => WithSharedId(ServerFrames.ResyncRequired(full: true));

    private readonly WebSocket _socket;
    private readonly OutboundQueue _outbound;
    private readonly RealtimeMetrics _metrics;
    private readonly DeliveryMetrics? _deliveryMetrics;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;

    private int _closeSignalled;
    private int _aborted;
    private int _helloReceived;
    private volatile SessionPrincipal? _principal;
    private volatile IOutboundResyncObserver? _resyncObserver;
    private long _closeRequestedTicks;
    private WebSocketCloseStatus _closeStatus = RealtimeCloseCodes.Normal;
    private string _closeDescription = string.Empty;

    internal ClientConnection(
        Guid connectionId,
        WebSocket socket,
        RealtimeOptions options,
        RealtimeMetrics metrics,
        TimeProvider timeProvider,
        ILogger logger,
        string? remoteAddress,
        DeliveryMetrics? deliveryMetrics = null)
    {
        ConnectionId = connectionId;
        _socket = socket;
        _metrics = metrics;
        _deliveryMetrics = deliveryMetrics;
        _timeProvider = timeProvider;
        _logger = logger;
        RemoteAddress = remoteAddress;
        ConnectedAt = timeProvider.GetUtcNow();
        _outbound = new OutboundQueue(options.OutboundQueueCapacity, options.EphemeralDropThreshold);
    }

    /// <summary>Stable UUIDv7 identifying this connection; also the <c>Welcome.sessionId</c>.</summary>
    public Guid ConnectionId { get; }

    /// <summary>Remote address as reported by the transport, for logging only.</summary>
    public string? RemoteAddress { get; }

    /// <summary>When the WebSocket handshake completed.</summary>
    public DateTimeOffset ConnectedAt { get; }

    /// <summary>The authenticated principal, or <see langword="null"/> before <c>Hello</c> succeeds.</summary>
    public SessionPrincipal? Principal => _principal;

    /// <summary>Authenticated user, or <see langword="null"/> before the handshake completes.</summary>
    public Guid? UserId => _principal?.UserId;

    /// <summary>True once <c>Welcome</c> has been queued.</summary>
    public bool IsAuthenticated => _principal is not null;

    /// <summary>
    /// True once a <c>Hello</c> frame has been received, even while authentication is still
    /// running. The Hello timeout covers receiving the frame only.
    /// </summary>
    public bool HelloReceived => Volatile.Read(ref _helloReceived) != 0;

    /// <summary>Per-install device id supplied in <c>Hello</c>; empty when the client sent none.</summary>
    public string DeviceId { get; private set; } = string.Empty;

    /// <summary>Client platform reported in <c>Hello.client.platform</c>; empty when unknown.</summary>
    public string Platform { get; private set; } = string.Empty;

    /// <summary>True once a close has been requested; further frames are rejected.</summary>
    public bool IsClosing => Volatile.Read(ref _closeSignalled) != 0;

    /// <summary>Number of frames currently waiting in the outbound queue.</summary>
    public int QueuedFrames => _outbound.Count;

    /// <summary>When the close was requested, or <see langword="null"/> while the connection is live.</summary>
    public DateTimeOffset? CloseRequestedAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _closeRequestedTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>The replay gate (or anything else) told about overflow resyncs; set by delivery.</summary>
    internal IOutboundResyncObserver? ResyncObserver
    {
        get => _resyncObserver;
        set => _resyncObserver = value;
    }

    /// <summary>
    /// Queues a frame for delivery. Never blocks and never throws.
    /// </summary>
    /// <param name="frame">Frame to send.</param>
    /// <param name="ephemeral">
    /// True for frames that lose all value when late (typing indicators, presence). Ephemeral
    /// frames are dropped once the queue is at least 75 % full, so durable frames keep their room.
    /// </param>
    /// <returns><see langword="true"/> when the frame was queued.</returns>
    public bool Enqueue(ServerFrame frame, bool ephemeral = false)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Enqueue(frame, ConversationOf(frame), ephemeral);
    }

    /// <summary>Queues a per-connection frame whose overflow scope is <paramref name="conversationId"/> (empty: none).</summary>
    internal bool Enqueue(ServerFrame frame, Guid conversationId, bool ephemeral)
    {
        if (IsClosing)
        {
            return false;
        }

        return Add(OutboundItem.ForFrame(frame, conversationId, ephemeral), ServerFrames.TypeTag(frame));
    }

    /// <summary>
    /// Queues a shared, already encoded frame (written to the socket unchanged). <paramref name="conversationId"/>
    /// scopes the overflow policy (empty: none). Never blocks, never throws.
    /// </summary>
    internal bool EnqueueShared(EncodedFrame frame, Guid conversationId)
    {
        if (IsClosing)
        {
            return false;
        }

        return Add(OutboundItem.ForShared(frame, conversationId), frame.TypeTag);
    }

    /// <summary>Waits until fewer than <paramref name="threshold"/> frames are queued; false once the connection is closing.</summary>
    internal ValueTask<bool> WaitForQueueBelowAsync(int threshold, CancellationToken cancellationToken) =>
        IsClosing ? ValueTask.FromResult(false) : _outbound.WaitForRoomAsync(threshold, cancellationToken);

    /// <summary>
    /// Requests a graceful close. Idempotent: the first call wins and later calls are ignored, so
    /// racing producers (drain, budget eviction, protocol error) cannot corrupt the close reason.
    /// Queued frames are still flushed before the close frame is sent.
    /// </summary>
    public void RequestClose(WebSocketCloseStatus status, string description)
    {
        if (Interlocked.Exchange(ref _closeSignalled, 1) != 0)
        {
            return;
        }

        _closeStatus = status;
        _closeDescription = description ?? string.Empty;
        Interlocked.Exchange(ref _closeRequestedTicks, _timeProvider.GetUtcNow().UtcTicks);
        _outbound.Complete();
    }

    /// <summary>
    /// Queues <paramref name="frame"/> and then requests a close, in that order, so the client
    /// always receives the reason before the close frame.
    /// </summary>
    public void SendThenClose(ServerFrame frame, WebSocketCloseStatus status, string description)
    {
        Enqueue(frame);
        RequestClose(status, description);
    }

    /// <summary>
    /// Aborts the transport without a close handshake. Used by the sweep as a last resort for a
    /// peer that stopped answering. Idempotent: the sweep may see the same connection repeatedly.
    /// </summary>
    public void Abort()
    {
        RequestClose(RealtimeCloseCodes.GoingAway, "aborted");

        if (Interlocked.Exchange(ref _aborted, 1) == 0)
        {
            AbortCore();
        }
    }

    internal void MarkHelloReceived() => Volatile.Write(ref _helloReceived, 1);

    internal void AttachPrincipal(SessionPrincipal principal, string deviceId, string platform)
    {
        DeviceId = deviceId;
        Platform = platform;
        _principal = principal;
    }

    /// <summary>
    /// The single writer loop. Drains the outbound queue onto the socket and, once the queue is
    /// completed, sends the close frame. Exits on transport failure or cancellation; any other
    /// failure is logged and aborts the socket so the reader unblocks.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A faulted writer must not leave a registered connection with a dead writer; the failure is logged and the socket aborted.")]
    internal async Task RunOutboundAsync(CancellationToken cancellationToken)
    {
        // One registration for the connection's lifetime; the waits themselves allocate nothing.
        using CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(
            static state => ((OutboundQueue)state!).CancelWaits(), _outbound);
        try
        {
            while (await _outbound.WaitToReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (_outbound.TryDequeue(out OutboundItem item))
                {
                    await SendAsync(item, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // Request aborted or host shutting down: stop writing, skip the close handshake.
            return;
        }
        catch (WebSocketException ex)
        {
            RealtimeLog.TransportFailure(_logger, ConnectionId, ex);
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (Exception ex)
        {
            RealtimeLog.UnhandledConnectionFailure(_logger, ConnectionId, ex);
            Abort();
            return;
        }

        await SendCloseFrameAsync();
    }

    /// <summary>The conversation a per-connection frame belongs to, for the overflow scope; empty when none.</summary>
    internal static Guid ConversationOf(ServerFrame frame)
    {
        string? id = frame.BodyCase switch
        {
            ServerFrame.BodyOneofCase.MessageAppended => frame.MessageAppended.Message?.ConversationId,
            ServerFrame.BodyOneofCase.MessageChanged => frame.MessageChanged.Message?.ConversationId,
            ServerFrame.BodyOneofCase.MembershipChanged => frame.MembershipChanged.ConversationId,
            ServerFrame.BodyOneofCase.ReadUpdated => frame.ReadUpdated.ConversationId,
            ServerFrame.BodyOneofCase.TypingIndicator => frame.TypingIndicator.ConversationId,
            _ => null,
        };

        return id is not null && Guid.TryParse(id, out Guid conversationId) ? conversationId : Guid.Empty;
    }

    private bool Add(in OutboundItem item, string typeTag)
    {
        EnqueueResult result = _outbound.TryEnqueue(item, ConversationResyncFrame, FullResyncFrame, out OverflowOutcome outcome, out int dropped);
        switch (result)
        {
            case EnqueueResult.Queued:
                return true;

            case EnqueueResult.EphemeralDropped:
                _metrics.FramesDropped(typeTag);
                return false;

            case EnqueueResult.Overflowed:
                OnOverflow(item.ConversationId, outcome, dropped);
                return false;

            default:
                _metrics.FramesDropped(OverflowTypeTag);
                return false;
        }
    }

    private void OnOverflow(Guid conversationId, OverflowOutcome outcome, int dropped)
    {
        // +1 for the frame that triggered the overflow and was itself dropped.
        _metrics.FramesDropped(OverflowTypeTag, dropped + 1);
        IOutboundResyncObserver? observer = _resyncObserver;
        if (outcome == OverflowOutcome.Conversation)
        {
            _deliveryMetrics?.QueueOverflow(DeliveryMetrics.Values.ScopeConversation);
            if (dropped > 0)
            {
                _deliveryMetrics?.Resync(DeliveryMetrics.Values.QueueOverflow);
                DeliveryLog.ConversationOverflow(_logger, ConnectionId, dropped + 1);
            }

            observer?.OnConversationResync(conversationId);
        }
        else
        {
            _deliveryMetrics?.QueueOverflow(DeliveryMetrics.Values.ScopeFull);
            _deliveryMetrics?.Resync(DeliveryMetrics.Values.QueueOverflow);
            RealtimeLog.OutboundOverflow(_logger, ConnectionId, dropped + 1);
            observer?.OnFullResync();
        }
    }

    private async ValueTask SendAsync(OutboundItem item, CancellationToken cancellationToken)
    {
        if (item.Shared is { } shared)
        {
            await _socket.SendAsync(shared.Utf8, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            _metrics.FrameSent(shared.TypeTag);
            return;
        }

        ServerFrame frame = item.Frame!;
        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(frame);
        await _socket.SendAsync(payload.Memory, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

        _metrics.FrameSent(ServerFrames.TypeTag(frame));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The close handshake is best effort: a dead transport must never surface as an unhandled exception on the request thread.")]
    private async Task SendCloseFrameAsync()
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await _socket.CloseOutputAsync(_closeStatus, _closeDescription, CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            RealtimeLog.TransportFailure(_logger, ConnectionId, ex);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Abort must succeed regardless of the transport state.")]
    private void AbortCore()
    {
        try
        {
            _socket.Abort();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or WebSocketException)
        {
            RealtimeLog.TransportFailure(_logger, ConnectionId, ex);
        }
    }

    internal WebSocketCloseStatus CloseStatus => _closeStatus;

    internal string CloseDescription => _closeDescription;

    /// <summary>Gives an overflow resync its id from the process's single UUIDv7 source.</summary>
    private static ServerFrame WithSharedId(ServerFrame frame)
    {
        frame.Id = UuidV7.Shared.Next().ToString("D");
        return frame;
    }
}
