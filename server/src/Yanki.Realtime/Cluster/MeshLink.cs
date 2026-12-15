using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Yanki.Cluster.V1;
using Yanki.Core.Ids;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Cluster;

/// <summary>Why a link ended (closed set; logged).</summary>
internal enum MeshLinkEndReason
{
    /// <summary>The peer ended its side of the stream.</summary>
    PeerEnded = 0,

    /// <summary>The transport failed (reset, I/O error, peer process gone).</summary>
    Transport = 1,

    /// <summary>Nothing arrived for <c>LinkTimeoutMs</c> (half-open link, host loss).</summary>
    Timeout = 2,

    /// <summary>A durable frame did not fit the peer queue (slow peer).</summary>
    Overflow = 3,

    /// <summary>A new stream of the same peer replaced this one (half-open link, new incarnation).</summary>
    Replaced = 4,

    /// <summary>A numbered frame arrived out of sequence.</summary>
    Gap = 5,

    /// <summary>The peer broke the mesh contract (a second NodeHello, an unreadable frame).</summary>
    Protocol = 6,

    /// <summary>This node leaves the cluster (NodeBye sent).</summary>
    Leave = 7,

    /// <summary>This node's process dies (tests only).</summary>
    Kill = 8,
}

/// <summary>
/// One bidirectional mesh stream with a peer incarnation, after both <c>NodeHello</c>s (docs/cluster.md "Bağlantı").
/// The send side is a bounded, ordered queue drained by one writer: numbered frames, ephemeral frames, heartbeats and
/// their answers all take this one path, so a heartbeat never overtakes a publish. The receive side checks
/// <c>link_seq</c>, keeps the catch-up watermark and hands events to the node's receiver.
/// </summary>
internal sealed class MeshLink
{
    /// <summary>No in-order Publish or Heartbeat yet.</summary>
    private const long NoWatermark = long.MinValue;

    /// <summary>
    /// How long the reader has to end the link after a failed write (<see cref="AwaitReadEndAfterWriteFailureAsync"/>).
    /// A write fails only once the call is over or the transport is gone; by then whatever the peer sent before is in
    /// this process's buffers, so the reader waits on no network, only on draining them. One second covers a stalled
    /// thread pool; it is half the default heartbeat interval and a sixth of the default link timeout (the time a
    /// silent peer takes to be detected).
    /// </summary>
    internal const int WriteFailureReadBoundMs = 1_000;

    private static readonly WriteOptions BufferHint = new(WriteFlags.BufferHint);

    private readonly MeshNode _node;
    private readonly IAsyncStreamReader<MeshFrame> _reader;
    private readonly IAsyncStreamWriter<MeshFrame> _writer;
    private readonly Func<Task>? _completeWrites;
    private readonly Action _abortTransport;
    private readonly Channel<MeshFrame> _queue = Channel.CreateUnbounded<MeshFrame>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });

    private readonly CancellationTokenSource _cts;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _writeTask = Task.CompletedTask;
    private int _queued;
    private int _ended;
    private int _closing;
    private int _refused;
    private ulong _expected;
    private long _watermarkMs = NoWatermark;
    private long _lastReceiveMs;
    private long _lastHeartbeatSentMs;
    private volatile bool _peerSaidBye;
    private int _deferredState;
    private ClusterLinkEventKind _deferredKind;
    private long _deferredBoundMs;

    public MeshLink(
        MeshNode node,
        MeshPeer peer,
        string peerIncarnation,
        bool dialer,
        ulong peerLastLinkSeq,
        IAsyncStreamReader<MeshFrame> reader,
        IAsyncStreamWriter<MeshFrame> writer,
        Func<Task>? completeWrites,
        Action abortTransport,
        long nowMs,
        CancellationToken callToken)
    {
        _node = node;
        Peer = peer;
        PeerIncarnation = peerIncarnation;
        Dialer = dialer;
        _reader = reader;
        _writer = writer;
        _completeWrites = completeWrites;
        _abortTransport = abortTransport;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(callToken);

        // The peer numbers from its last link_seq + 1 on this link (it numbers nothing while no link is up).
        _expected = peerLastLinkSeq + 1;
        EstablishedAtMs = nowMs;
        _lastReceiveMs = nowMs;
        _lastHeartbeatSentMs = nowMs;
    }

    public MeshPeer Peer { get; }

    /// <summary>Presence deltas queued on this link (written under <see cref="MeshPeer.Gate"/>), for the snapshot rule.</summary>
    public long PresenceDeltas;

    /// <summary>
    /// When this link's presence snapshot is read again (under <see cref="MeshPeer.Gate"/>): set when no read of the list
    /// stayed clear of a delta (<c>MeshNode.QueuePresenceSnapshot</c>), cleared by the snapshot that did.
    /// </summary>
    public long? SnapshotRetryAtMs;

    public string PeerIncarnation { get; }

    public bool Dialer { get; }

    /// <summary>This node's time when the link came up.</summary>
    public long EstablishedAtMs { get; }

    /// <summary>Completes when the link has ended and its event was raised.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Completes when the writer stopped (after <c>NodeBye</c>, or when the link ended).</summary>
    public Task WriteCompletion => _writeTask;

    public int Queued => Volatile.Read(ref _queued);

    public bool IsEnded => Volatile.Read(ref _ended) != 0;

    public long LastReceiveMs => Volatile.Read(ref _lastReceiveMs);

    public long LastHeartbeatSentMs => Volatile.Read(ref _lastHeartbeatSentMs);

    /// <summary>Starts the writer and the reader.</summary>
    public void Start()
    {
        _writeTask = Task.Run(WriteLoopAsync);
        _ = Task.Run(ReadLoopAsync);
    }

    /// <summary>
    /// Queues a numbered frame (durable publish, presence). Called under <see cref="MeshPeer.Gate"/>, which makes
    /// numbering and queue order one. Nothing is numbered when the frame does not go into the queue.
    /// </summary>
    public EnqueueResult TryEnqueueNumbered(MeshFrame frame, ref ulong lastLinkSeq, int capacity)
    {
        if (IsEnded || Volatile.Read(ref _closing) != 0 || Volatile.Read(ref _refused) != 0)
        {
            return EnqueueResult.Closed;
        }

        if (Volatile.Read(ref _queued) >= capacity)
        {
            return EnqueueResult.Full;
        }

        frame.LinkSeq = ++lastLinkSeq;
        Interlocked.Increment(ref _queued);
        if (!_queue.Writer.TryWrite(frame))
        {
            Interlocked.Decrement(ref _queued);
            return EnqueueResult.Closed;
        }

        return EnqueueResult.Queued;
    }

    /// <summary>Queues an unnumbered frame (ephemeral publish, heartbeat, answer) when fewer than <paramref name="limit"/> wait.</summary>
    public bool TryEnqueue(MeshFrame frame, int limit)
    {
        if (IsEnded || Volatile.Read(ref _closing) != 0 || Volatile.Read(ref _refused) != 0)
        {
            return false;
        }

        if (Interlocked.Increment(ref _queued) > limit || !_queue.Writer.TryWrite(frame))
        {
            Interlocked.Decrement(ref _queued);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Queues a <c>Heartbeat</c> carrying this node's time at enqueue (the watermark of the peer's catch-up bound) and
    /// the last <c>link_seq</c> assigned on this link (the peer's gap check). Called under <see cref="MeshPeer.Gate"/>,
    /// so no number is assigned between reading <paramref name="lastLinkSeq"/> and queueing the frame.
    /// </summary>
    public void SendHeartbeat(long nowMs, ulong lastLinkSeq, int limit)
    {
        Volatile.Write(ref _lastHeartbeatSentMs, nowMs);
        TryEnqueue(new MeshFrame { Heartbeat = new Heartbeat { Ts = nowMs, LastLinkSeq = lastLinkSeq } }, limit);
    }

    /// <summary>
    /// Holds this link's <c>Established</c> or <c>Restored</c> event until the first frame the peer sends after its
    /// <c>NodeHello</c> (accepting side only, decision S8): the dialling peer attaches its own link only after it read
    /// this node's <c>NodeHello</c>, and everything it published before that was committed before the frame it sends
    /// first on the link, so a catch-up raised on that frame reads it; what it publishes after is on the link. Raised
    /// at the latest when the link ends, before the end's own event.
    /// </summary>
    public void DeferLinkEvent(ClusterLinkEventKind kind, long boundMs)
    {
        _deferredKind = kind;
        _deferredBoundMs = boundMs;
        Volatile.Write(ref _deferredState, 1);
    }

    /// <summary>Takes the deferred link event once (null when none is pending).</summary>
    public (ClusterLinkEventKind Kind, long BoundMs)? TakeDeferredLinkEvent() =>
        Interlocked.CompareExchange(ref _deferredState, 2, 1) == 1 ? (_deferredKind, _deferredBoundMs) : null;

    /// <summary>
    /// Queues <c>NodeBye</c> (behind everything already queued). The link keeps carrying frames after it, numbered as
    /// before, until <see cref="CloseWrites"/>: the peer treats the end as controlled only when the stream then ends
    /// cleanly, so nothing published between the two is lost unnoticed.
    /// </summary>
    public void QueueBye(string nodeId) =>
        TryEnqueue(new MeshFrame { Bye = new NodeBye { NodeId = nodeId } }, int.MaxValue);

    /// <summary>
    /// Takes no more frames; the writer drains the queue and ends this node's side of the stream. Called under
    /// <see cref="MeshPeer.Gate"/>, so no frame is numbered after it.
    /// </summary>
    public void CloseWrites()
    {
        if (Interlocked.Exchange(ref _closing, 1) == 0)
        {
            _queue.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Takes no more frames because the link is about to end (overflow), without ending the stream cleanly as
    /// <see cref="CloseWrites"/> would. Called under <see cref="MeshPeer.Gate"/>. True for the first caller only.
    /// </summary>
    public bool Refuse() => Interlocked.Exchange(ref _refused, 1) == 0;

    /// <summary>
    /// The catch-up lower bound of a link trigger (docs/protocol.md "Mesh (M2)"): the watermark minus the margin, or,
    /// with nothing in order on this link, the time of establishment minus (the margin in effect plus the allowed
    /// skew).
    /// </summary>
    public long ComputeBoundMs(int marginMs, long effectiveMarginMs, int maxSkewMs)
    {
        long watermark = Volatile.Read(ref _watermarkMs);
        return watermark != NoWatermark
            ? watermark - marginMs
            : EstablishedAtMs - (effectiveMarginMs + maxSkewMs);
    }

    /// <summary>Ends the link once; raises its link event through the node.</summary>
    public void Terminate(MeshLinkEndReason reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        _node.RaiseDeferredLinkEvent(this);

        // Controlled: the peer said NodeBye and then ended the stream cleanly, so every frame it sent arrived (ordered
        // stream). A reset after NodeBye may have lost frames sent after it, so it counts as uncontrolled.
        bool controlled = _peerSaidBye && reason == MeshLinkEndReason.PeerEnded;
        // A leave whose NodeBye went out ends this side cleanly; every other end resets the stream, which also unblocks
        // a writer that waits on a peer that stopped reading.
        bool flushedLeave = reason == MeshLinkEndReason.Leave && _writeTask.IsCompletedSuccessfully;
        if (!controlled && !flushedLeave)
        {
            try
            {
                _abortTransport();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // The transport is already gone.
            }
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed with the call.
        }

        _node.OnLinkEnded(this, reason, controlled);
        _completion.TrySetResult();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure of the transport ends the link, which raises its link event and catch-up; nothing else may escape a link loop.")]
    private async Task WriteLoopAsync()
    {
        ChannelReader<MeshFrame> reader = _queue.Reader;
        CancellationToken ct = _cts.Token;
        try
        {
            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out MeshFrame? frame))
                {
                    Interlocked.Decrement(ref _queued);
                    if (_node.Faults?.DropOutgoing?.Invoke(Peer.NodeId, frame) == true)
                    {
                        continue;
                    }

                    // Flush only when the queue is empty: a burst goes out in few writes, the last one flushes.
                    _writer.WriteOptions = Volatile.Read(ref _queued) > 0 ? BufferHint : null;
                    // No token: the server writer does not take one. Terminate aborts the transport, which ends a
                    // write that waits on a peer that stopped reading.
                    await _writer.WriteAsync(frame);
                    _node.Metrics.FrameSent(MeshMetrics.KindTag(frame));
                }
            }

            // The queue was closed for a leave and is drained: end this side of the stream cleanly.
            if (Volatile.Read(ref _closing) != 0 && !IsEnded && _completeWrites is not null)
            {
                await _completeWrites();
            }
        }
        catch (Exception) when (IsEnded || ct.IsCancellationRequested)
        {
            // The link ended elsewhere.
        }
        catch (Exception ex)
        {
            _node.LinkFailed(this, "write", ex);
            _node.Faults?.AfterWriteFailed?.Invoke(Peer.NodeId);
            await AwaitReadEndAfterWriteFailureAsync();
        }
    }

    /// <summary>
    /// After a failed write the read side decides how the link ended. A write fails once the call is over, and a peer
    /// that leaves ends the call itself right after its <c>NodeBye</c> and the clean end of its side: a write in flight
    /// at that moment fails before this node's reader got to the end of the stream, which it would have judged a
    /// controlled end (no catch-up). So the link takes no more frames and the reader gets
    /// <see cref="WriteFailureReadBoundMs"/> to end it (clean end after <c>NodeBye</c>: controlled; reset or error:
    /// <c>Transport</c> from the reader). If it has not ended the link by then, the link ends as <c>Transport</c>,
    /// as it did at once before. A node that leaves or dies raises nothing for its own links, so it does not wait.
    /// </summary>
    private async Task AwaitReadEndAfterWriteFailureAsync()
    {
        Volatile.Write(ref _refused, 1);
        if (_node.IsStopping || _node.IsKilled)
        {
            Terminate(MeshLinkEndReason.Transport);
            return;
        }

        try
        {
            await _completion.Task.WaitAsync(TimeSpan.FromMilliseconds(WriteFailureReadBoundMs), _node.Time);
        }
        catch (TimeoutException)
        {
            Terminate(MeshLinkEndReason.Transport);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure of the transport ends the link, which raises its link event and catch-up; nothing else may escape a link loop.")]
    private async Task ReadLoopAsync()
    {
        CancellationToken ct = _cts.Token;
        try
        {
            while (true)
            {
                if (_node.Faults?.BeforeReceive is { } gate)
                {
                    await gate(Peer.NodeId, ct);
                }

                if (!await _reader.MoveNext(ct))
                {
                    break;
                }

                if (IsEnded)
                {
                    return;
                }

                Handle(_reader.Current);
                if (IsEnded)
                {
                    return;
                }
            }

            Terminate(MeshLinkEndReason.PeerEnded);
        }
        catch (Exception) when (IsEnded)
        {
            // The link ended elsewhere.
        }
        catch (Exception ex)
        {
            _node.LinkFailed(this, "read", ex);
            Terminate(MeshLinkEndReason.Transport);
        }
    }

    private void Handle(MeshFrame frame)
    {
        long nowMs = _node.NowMs();
        Volatile.Write(ref _lastReceiveMs, nowMs);
        _node.Metrics.FrameReceived(MeshMetrics.KindTag(frame));
        if (Volatile.Read(ref _deferredState) == 1)
        {
            _node.RaiseDeferredLinkEvent(this);
        }

        switch (frame.BodyCase)
        {
            case MeshFrame.BodyOneofCase.Publish:
                if (InSequence(frame.LinkSeq))
                {
                    HandlePublish(frame.Publish);
                }

                break;

            case MeshFrame.BodyOneofCase.Presence:
                if (InSequence(frame.LinkSeq))
                {
                    _node.DeliverPresence(this, frame.Presence);
                }

                break;

            case MeshFrame.BodyOneofCase.Heartbeat:
                // The sender had numbered more than arrived: a numbered frame was lost even if nothing follows it.
                if (frame.Heartbeat.LastLinkSeq >= _expected)
                {
                    Terminate(MeshLinkEndReason.Gap);
                    break;
                }

                // In order by construction: a gap ends the link before anything after it is read.
                AdvanceWatermark(frame.Heartbeat.Ts);
                TryEnqueue(
                    new MeshFrame { HeartbeatAck = new HeartbeatAck { Ts = frame.Heartbeat.Ts, PeerTs = nowMs } },
                    _node.ControlLimit);
                break;

            case MeshFrame.BodyOneofCase.HeartbeatAck:
                _node.OnHeartbeatAck(this, frame.HeartbeatAck, nowMs);
                break;

            case MeshFrame.BodyOneofCase.Bye:
                _peerSaidBye = true;
                break;

            default:
                // A second NodeHello or an empty frame.
                Terminate(MeshLinkEndReason.Protocol);
                break;
        }
    }

    private void HandlePublish(Publish publish)
    {
        if (!TryConvert(publish, out ClusterEvent? clusterEvent))
        {
            Terminate(MeshLinkEndReason.Protocol);
            return;
        }

        // Deliver first, then move the watermark: a bound read concurrently never covers an undelivered event.
        _node.DeliverEvent(this, clusterEvent);
        if (!publish.Ephemeral)
        {
            AdvanceWatermark(UuidV7.TimeOf(clusterEvent.EventId).ToUnixTimeMilliseconds());
        }
    }

    /// <summary>
    /// The <c>link_seq</c> rule: unnumbered frames pass; a numbered frame must be the next one. A gap ends the link
    /// (catch-up from the watermark before this frame, then a new <c>NodeHello</c> exchange brings a fresh presence
    /// snapshot); the frame that revealed it is not delivered, the catch-up covers it.
    /// </summary>
    private bool InSequence(ulong linkSeq)
    {
        if (linkSeq == 0)
        {
            return true;
        }

        if (linkSeq == _expected)
        {
            _expected++;
            return true;
        }

        Terminate(MeshLinkEndReason.Gap);
        return false;
    }

    private void AdvanceWatermark(long ms)
    {
        if (ms > Volatile.Read(ref _watermarkMs))
        {
            Volatile.Write(ref _watermarkMs, ms);
        }
    }

    private static bool TryConvert(Publish publish, [NotNullWhen(true)] out ClusterEvent? clusterEvent)
    {
        clusterEvent = null;
        if (!Guid.TryParse(publish.EventId, out Guid eventId) ||
            !TryParseOptional(publish.ConversationId, out Guid conversationId) ||
            !TryParseOptional(publish.SenderUserId, out Guid senderUserId))
        {
            return false;
        }

        Guid[] userIds = publish.UserIds.Count == 0 ? [] : new Guid[publish.UserIds.Count];
        for (int i = 0; i < userIds.Length; i++)
        {
            if (!Guid.TryParse(publish.UserIds[i], out userIds[i]))
            {
                return false;
            }
        }

        EncodedFrame frame = EncodedFrame.FromUtf8(publish.Payload.Memory, TypeTag(publish), publish.Ephemeral);
        clusterEvent = new ClusterEvent(
            publish.Kind,
            eventId,
            conversationId,
            publish.Seq,
            publish.Rev,
            publish.MembersRev,
            userIds,
            senderUserId == Guid.Empty ? null : senderUserId,
            frame);
        return true;
    }

    private static bool TryParseOptional(string value, out Guid id)
    {
        if (value.Length == 0)
        {
            id = Guid.Empty;
            return true;
        }

        return Guid.TryParse(value, out id);
    }

    /// <summary>
    /// The <c>ServerFrames.TypeTag</c> of the frame a publish carries (the receiver never decodes it). One M3 hint kind
    /// carries several frame types, so for those the tag is read from the payload's first bytes
    /// (<see cref="ChatFrames.HintTypeTag"/>); a kind this build does not know is <c>none</c>.
    /// </summary>
    private static string TypeTag(Publish publish) => publish.Kind switch
    {
        EventKind.MessageAppended => "messageAppended",
        EventKind.MessageChanged => "messageChanged",
        EventKind.MembershipChanged => "membershipChanged",
        EventKind.ReadUpdated => "readUpdated",
        EventKind.Typing => "typingIndicator",
        EventKind.UserHint or EventKind.ConversationHint => ChatFrames.HintTypeTag(publish.Payload.Span),
        _ => "none",
    };

    /// <summary>Outcome of <see cref="TryEnqueueNumbered"/>.</summary>
    internal enum EnqueueResult
    {
        Queued = 0,
        Full = 1,
        Closed = 2,
    }
}

/// <summary>Helpers shared by the mesh types.</summary>
internal static class MeshBytes
{
    /// <summary>Wraps the immutable encoded frame without copying (it is owned by the event and never changes).</summary>
    public static ByteString Wrap(EncodedFrame frame) => UnsafeByteOperations.UnsafeWrap(frame.Utf8);
}
