using System.Threading.Tasks.Sources;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Connections;

/// <summary>
/// One entry of a connection's outbound queue: a frame for this connection only (encoded by the writer) or a
/// shared, already encoded event frame (written unchanged, plan T5).
/// </summary>
internal readonly struct OutboundItem
{
    private OutboundItem(ServerFrame? frame, EncodedFrame? shared, Guid conversationId, bool ephemeral, Guid resyncFor)
    {
        Frame = frame;
        Shared = shared;
        ConversationId = conversationId;
        Ephemeral = ephemeral;
        ResyncFor = resyncFor;
    }

    /// <summary>A per-connection frame; null for a shared one.</summary>
    public ServerFrame? Frame { get; }

    /// <summary>A shared encoded frame; null for a per-connection one.</summary>
    public EncodedFrame? Shared { get; }

    /// <summary>The conversation the frame belongs to (overflow scope); <see cref="Guid.Empty"/> when none.</summary>
    public Guid ConversationId { get; }

    /// <summary>Dropped first under load.</summary>
    public bool Ephemeral { get; }

    /// <summary>For a <c>ResyncRequired{[C]}</c> put in by the overflow policy: C; else empty.</summary>
    public Guid ResyncFor { get; }

    public static OutboundItem ForFrame(ServerFrame frame, Guid conversationId, bool ephemeral) =>
        new(frame, null, conversationId, ephemeral, Guid.Empty);

    public static OutboundItem ForShared(EncodedFrame frame, Guid conversationId) =>
        new(null, frame, conversationId, frame.Ephemeral, Guid.Empty);

    public static OutboundItem ForOverflowResync(ServerFrame frame, Guid conversationId) =>
        new(frame, null, Guid.Empty, ephemeral: false, conversationId);
}

/// <summary>What the overflow policy did to the queue.</summary>
internal enum OverflowOutcome
{
    /// <summary>Nothing (the item was queued, or dropped as ephemeral, or the queue is closing).</summary>
    None = 0,

    /// <summary>The conversation's queued frames were replaced by <c>ResyncRequired{[C]}</c> (or one was already queued).</summary>
    Conversation = 1,

    /// <summary>The whole queue was replaced by <c>ResyncRequired{full}</c>.</summary>
    Full = 2,
}

/// <summary>
/// The bounded outbound queue of one connection: many producers, one writer loop. Producers never block. A
/// durable frame that does not fit triggers the overflow policy of docs/protocol.md "Sinirlar ve hiz" (limits): when the
/// frame has a conversation C and the queue holds frames of C (or a pending overflow resync of C), those frames
/// are dropped and replaced by one <c>ResyncRequired{conversationIds:[C]}</c> at the position of the first dropped
/// frame; otherwise the queue is emptied and replaced by one <c>ResyncRequired{full:true}</c>.
/// </summary>
/// <remarks>
/// One short lock per operation. The writer waits on a reusable value-task source, so a steady stream of
/// frames allocates nothing per wake-up.
/// </remarks>
internal sealed class OutboundQueue
{
    private readonly Lock _gate = new();
    private readonly int _capacity;
    private readonly int _ephemeralDropThreshold;
    private Queue<OutboundItem> _items;
    private readonly HashSet<Guid> _pendingResync = [];
    private readonly List<(int Threshold, TaskCompletionSource<bool> Waiter)> _roomWaiters = [];
    private readonly WriterSignal _signal = new();
    private bool _writerWaiting;
    private bool _cancelled;
    private bool _completed;

    public OutboundQueue(int capacity, int ephemeralDropThreshold)
    {
        _capacity = capacity;
        _ephemeralDropThreshold = ephemeralDropThreshold;
        _items = new Queue<OutboundItem>(Math.Min(capacity + 1, 1_024));
    }

    /// <summary>Items waiting (the one being written is not counted).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>
    /// Adds <paramref name="item"/>. Returns <see cref="EnqueueResult.Queued"/> or the reason it was not queued;
    /// on overflow the policy has already been applied and <paramref name="dropped"/> says how many queued
    /// frames it removed (the item itself not counted) and <paramref name="resyncPlaced"/> whether this overflow put
    /// a <c>ResyncRequired</c> into the queue (false when the conversation's resync was already waiting there).
    /// </summary>
    public EnqueueResult TryEnqueue(in OutboundItem item, Func<Guid, ServerFrame> conversationResync, Func<ServerFrame> fullResync, out OverflowOutcome outcome, out int dropped, out bool resyncPlaced)
    {
        outcome = OverflowOutcome.None;
        dropped = 0;
        resyncPlaced = false;
        bool wake;
        lock (_gate)
        {
            if (_completed)
            {
                return EnqueueResult.Closing;
            }

            if (item.Ephemeral && _items.Count >= _ephemeralDropThreshold)
            {
                return EnqueueResult.EphemeralDropped;
            }

            if (_items.Count < _capacity)
            {
                _items.Enqueue(item);
            }
            else
            {
                if (item.Ephemeral)
                {
                    return EnqueueResult.EphemeralDropped;
                }

                outcome = Overflow(item.ConversationId, conversationResync, fullResync, out dropped, out resyncPlaced);
                if (outcome == OverflowOutcome.None)
                {
                    return EnqueueResult.Closing;
                }
            }

            wake = TakeWriterWake();
        }

        if (wake)
        {
            _signal.SetResult(true);
        }

        return outcome == OverflowOutcome.None ? EnqueueResult.Queued : EnqueueResult.Overflowed;
    }

    /// <summary>Takes the next item for the writer; false when the queue is empty.</summary>
    public bool TryDequeue(out OutboundItem item)
    {
        List<TaskCompletionSource<bool>>? released = null;
        lock (_gate)
        {
            if (!_items.TryDequeue(out item))
            {
                return false;
            }

            if (item.ResyncFor != Guid.Empty)
            {
                _pendingResync.Remove(item.ResyncFor);
            }

            if (_roomWaiters.Count > 0)
            {
                released = TakeRoomWaiters(_items.Count);
            }
        }

        Release(released, true);
        return true;
    }

    /// <summary>
    /// Waits until an item is available (true), or until the queue completed and is empty or
    /// <see cref="CancelWaits"/> was called (false). One waiter only: the writer loop. Allocation free: the
    /// returned task is backed by this queue's reusable source.
    /// </summary>
    public ValueTask<bool> WaitToReadAsync()
    {
        lock (_gate)
        {
            if (_cancelled)
            {
                return ValueTask.FromResult(false);
            }

            if (_items.Count > 0)
            {
                return ValueTask.FromResult(true);
            }

            if (_completed)
            {
                return ValueTask.FromResult(false);
            }

            _signal.Reset();
            _writerWaiting = true;
            return new ValueTask<bool>(_signal, _signal.Version);
        }
    }

    /// <summary>The writer's token ended: the current and every later wait returns false.</summary>
    public void CancelWaits()
    {
        bool wake;
        lock (_gate)
        {
            _cancelled = true;
            wake = TakeWriterWake();
        }

        if (wake)
        {
            _signal.SetResult(false);
        }
    }

    /// <summary>Stops accepting items; queued items are still drained by the writer.</summary>
    public void Complete()
    {
        bool wake;
        List<TaskCompletionSource<bool>>? released;
        lock (_gate)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            wake = TakeWriterWake();
            released = [.. _roomWaiters.Select(static w => w.Waiter)];
            _roomWaiters.Clear();
        }

        if (wake)
        {
            _signal.SetResult(true);
        }

        Release(released, false);
    }

    /// <summary>Waits until fewer than <paramref name="threshold"/> items wait; false once the queue completed.</summary>
    public async ValueTask<bool> WaitForRoomAsync(int threshold, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> waiter;
        lock (_gate)
        {
            if (_completed)
            {
                return false;
            }

            if (_items.Count < threshold)
            {
                return true;
            }

            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _roomWaiters.Add((threshold, waiter));
        }

        try
        {
            return await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                _roomWaiters.RemoveAll(w => ReferenceEquals(w.Waiter, waiter));
            }

            throw;
        }
    }

    private bool TakeWriterWake()
    {
        if (!_writerWaiting)
        {
            return false;
        }

        _writerWaiting = false;
        return true;
    }

    private OverflowOutcome Overflow(Guid conversationId, Func<Guid, ServerFrame> conversationResync, Func<ServerFrame> fullResync, out int dropped, out bool resyncPlaced)
    {
        dropped = 0;
        resyncPlaced = false;
        if (conversationId != Guid.Empty)
        {
            bool resyncPending = _pendingResync.Contains(conversationId);
            int ofConversation = 0;
            foreach (OutboundItem queued in _items)
            {
                if (queued.ConversationId == conversationId)
                {
                    ofConversation++;
                }
            }

            if (ofConversation > 0)
            {
                // The resync takes the place of the first dropped frame (finding HI-1): it precedes every frame queued
                // after that one, ReplayComplete included, so a client never applies a replay cursor of C that the
                // dropped frames would have backed. A pending resync of C already stands before every C frame queued
                // after it.
                var kept = new Queue<OutboundItem>(_items.Count);
                bool placed = resyncPending;
                foreach (OutboundItem queued in _items)
                {
                    if (queued.ConversationId != conversationId)
                    {
                        kept.Enqueue(queued);
                    }
                    else if (!placed)
                    {
                        kept.Enqueue(OutboundItem.ForOverflowResync(conversationResync(conversationId), conversationId));
                        _pendingResync.Add(conversationId);
                        placed = true;
                    }
                }

                _items = kept;
                dropped = ofConversation;
                resyncPlaced = !resyncPending;
                return OverflowOutcome.Conversation;
            }

            if (resyncPending)
            {
                // The queued ResyncRequired{[C]} already covers the frame.
                return OverflowOutcome.Conversation;
            }
        }

        dropped = _items.Count;
        _items.Clear();
        _pendingResync.Clear();
        _items.Enqueue(OutboundItem.ForFrame(fullResync(), Guid.Empty, ephemeral: false));
        resyncPlaced = true;
        return OverflowOutcome.Full;
    }

    private List<TaskCompletionSource<bool>>? TakeRoomWaiters(int count)
    {
        List<TaskCompletionSource<bool>>? released = null;
        for (int i = _roomWaiters.Count - 1; i >= 0; i--)
        {
            if (count < _roomWaiters[i].Threshold)
            {
                (released ??= []).Add(_roomWaiters[i].Waiter);
                _roomWaiters.RemoveAt(i);
            }
        }

        return released;
    }

    private static void Release(List<TaskCompletionSource<bool>>? waiters, bool result)
    {
        if (waiters is null)
        {
            return;
        }

        foreach (TaskCompletionSource<bool> waiter in waiters)
        {
            waiter.TrySetResult(result);
        }
    }
}

/// <summary>
/// The writer loop's wake-up: a reusable value-task source that is also its own thread-pool work item, so a
/// wake-up allocates nothing (one writer per connection is woken per event in a fan-out). The continuation
/// always runs on the thread pool, never on the producer's thread; execution context is not flowed (the
/// writer loop needs none). One waiter at a time; <see cref="Reset"/> is called under the queue's lock before
/// each wait, <see cref="SetResult"/> at most once per wait.
/// </summary>
internal sealed class WriterSignal : IValueTaskSource<bool>, IThreadPoolWorkItem
{
    private static readonly Action<object?> Completed = static _ => { };

    private Action<object?>? _continuation;
    private Action<object?>? _toRun;
    private object? _state;
    private volatile bool _done;
    private bool _result;
    private short _version;

    public short Version => _version;

    public void Reset()
    {
        _version++;
        _done = false;
        _continuation = null;
        _toRun = null;
        _state = null;
    }

    public void SetResult(bool result)
    {
        _result = result;
        _done = true;
        Action<object?>? waiting = Interlocked.CompareExchange(ref _continuation, Completed, null);
        if (waiting is not null)
        {
            _toRun = waiting;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    public bool GetResult(short token)
    {
        if (token != _version || !_done)
        {
            throw new InvalidOperationException("The writer wait was consumed out of order.");
        }

        return _result;
    }

    public ValueTaskSourceStatus GetStatus(short token) =>
        token == _version && _done ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        _state = state;
        Action<object?>? previous = Interlocked.CompareExchange(ref _continuation, continuation, null);
        if (ReferenceEquals(previous, Completed))
        {
            // Completed between the status check and this call: still run on the pool, never inline.
            _toRun = continuation;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    void IThreadPoolWorkItem.Execute() => _toRun!(_state);
}

/// <summary>Result of <see cref="OutboundQueue.TryEnqueue"/>.</summary>
internal enum EnqueueResult
{
    Queued = 0,
    EphemeralDropped = 1,
    Overflowed = 2,
    Closing = 3,
}
