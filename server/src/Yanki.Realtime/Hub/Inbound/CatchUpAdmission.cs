using System.Diagnostics;
using Yanki.Realtime.Configuration;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>The kinds of catch-up read the node admits (the values of the <c>kind</c> tag of the admission's instruments).</summary>
public enum CatchUpKind
{
    /// <summary>A read of a resume (<c>Hello.since</c>/<c>sinceRev</c>): the plan read, a page read, or the over-budget answer.</summary>
    Resume,

    /// <summary><c>GET /api/v1/sync</c>.</summary>
    Sync,

    /// <summary><c>GET /api/v1/conversations/{id}/changes</c>.</summary>
    Changes,
}

/// <summary>
/// The node's one admission for the catch-up work of reconnecting clients (docs/realtime.md "Yakalama kabulü"): the
/// resume reads of a Hello and the two HTTP reads a reconnecting client makes, <c>/sync</c> and <c>/changes</c>. At
/// most <see cref="RealtimeOptions.CatchUpMaxConcurrentReads"/> of them run on the node at once; the rest wait in
/// arrival order. Nothing on the write path (send, edit, reaction, delete, read cursor, their acks) and no other read
/// passes here, so a reconnect wave can only make its own reads wait.
/// </summary>
/// <remarks>
/// <para>A waiter is a <see cref="TaskCompletionSource{TResult}"/> in a linked list: it holds no pooled connection (a
/// read opens its connection after it was admitted) and no thread. It leaves the list when it is admitted, when its
/// token is cancelled (its connection or request ended) or when the node stops; a slot is handed from the read that ends
/// straight to the oldest waiter, so a later arrival never overtakes an earlier one.</para>
/// <para>The HTTP reads find the queue full at <see cref="RealtimeOptions.CatchUpMaxQueuedReads"/> waiters and are
/// answered <c>429</c> (memory protection, not a rate). A resume read always queues: one connection waits with at most
/// one read, so the connections the node holds bound those waiters, and a resume that waits is only delayed (it is never
/// turned into <c>ResyncRequired</c>, which would add work to the wave).</para>
/// </remarks>
public sealed class CatchUpAdmission : IDisposable
{
    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _queue = new();
    private readonly int _maxConcurrent;
    private readonly int _maxQueued;
    private readonly InboundMetrics? _metrics;
    private int _inFlight;
    private int _queuedHttp;
    private bool _disposed;

    internal CatchUpAdmission(RealtimeOptions options, InboundMetrics? metrics)
    {
        ArgumentNullException.ThrowIfNull(options);
        _maxConcurrent = options.CatchUpMaxConcurrentReads;
        _maxQueued = options.CatchUpMaxQueuedReads;
        _metrics = metrics;
    }

    /// <summary>Catch-up reads running now (tests and diagnostics).</summary>
    public int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _inFlight;
            }
        }
    }

    /// <summary>Catch-up reads waiting now (tests and diagnostics).</summary>
    public int Queued
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    /// <summary>
    /// True once the node stopped the admission (<see cref="Dispose"/>). The <see cref="OperationCanceledException"/> a
    /// waiter gets then is not tied to its caller's token: callers check this to treat it as a stop, not as a failure.
    /// </summary>
    public bool IsStopping
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    /// <summary>
    /// Waits for a slot. Returns the slot (dispose it when the read ended, also when it failed), or null when
    /// <paramref name="kind"/> is an HTTP read and the queue is full. Throws <see cref="OperationCanceledException"/>
    /// when <paramref name="cancellationToken"/> ends the wait or the node stops (<see cref="IsStopping"/>); a cancelled
    /// waiter holds nothing.
    /// </summary>
    public ValueTask<IDisposable?> EnterAsync(CatchUpKind kind, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Waiter waiter;
        int queued;
        lock (_gate)
        {
            if (_disposed)
            {
                // The node is stopping: the read is not started (its connection or request is ending too).
                throw new OperationCanceledException("The node is stopping.");
            }

            if (_inFlight < _maxConcurrent && _queue.Count == 0)
            {
                _inFlight++;
                _metrics?.CatchUpAdmitted(kind, TimeSpan.Zero, _inFlight);
                return ValueTask.FromResult<IDisposable?>(new Slot(this));
            }

            if (kind != CatchUpKind.Resume && _queuedHttp >= _maxQueued)
            {
                _metrics?.CatchUpRejected(kind);
                return ValueTask.FromResult<IDisposable?>(null);
            }

            waiter = new Waiter(this, kind);
            waiter.Node = _queue.AddLast(waiter);
            queued = _queue.Count;
            if (kind != CatchUpKind.Resume)
            {
                _queuedHttp++;
            }
        }

        _metrics?.CatchUpQueued(queued);
        return WaitAsync(waiter, cancellationToken);
    }

    /// <summary>Stops the admission: every waiter ends with <see cref="OperationCanceledException"/>; slots held go back unused.</summary>
    public void Dispose()
    {
        List<Waiter> waiting;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            waiting = [.. _queue];
            _queue.Clear();
            _queuedHttp = 0;
            foreach (Waiter w in waiting)
            {
                w.Node = null;
            }
        }

        foreach (Waiter w in waiting)
        {
            w.Completion.TrySetCanceled();
        }
    }

    private async ValueTask<IDisposable?> WaitAsync(Waiter waiter, CancellationToken cancellationToken)
    {
        await using (cancellationToken.UnsafeRegister(
            static (state, token) =>
            {
                var w = (Waiter)state!;
                w.Owner.Cancel(w, token);
            },
            waiter))
        {
            await waiter.Completion.Task.ConfigureAwait(false);
        }

        // Admitted: the slot is ours even if the token was cancelled just after; the caller's read ends at once and returns it.
        _metrics?.CatchUpAdmitted(waiter.Kind, Stopwatch.GetElapsedTime(waiter.Started), waiter.InFlightAtAdmission);
        return new Slot(this);
    }

    private void Cancel(Waiter waiter, CancellationToken token)
    {
        lock (_gate)
        {
            if (waiter.Node is null)
            {
                // Already admitted (or the node stopped): nothing to undo here.
                return;
            }

            _queue.Remove(waiter.Node);
            waiter.Node = null;
            Dequeued(waiter);
        }

        waiter.Completion.TrySetCanceled(token);
    }

    private void Release()
    {
        Waiter? next = null;
        lock (_gate)
        {
            if (_disposed || _queue.First is null)
            {
                _inFlight--;
            }
            else
            {
                // The slot passes to the oldest waiter: _inFlight is unchanged.
                next = _queue.First.Value;
                _queue.RemoveFirst();
                next.Node = null;
                Dequeued(next);
                next.InFlightAtAdmission = _inFlight;
            }
        }

        next?.Completion.TrySetResult();
    }

    /// <summary>Under the lock: a waiter left the queue.</summary>
    private void Dequeued(Waiter waiter)
    {
        if (waiter.Kind != CatchUpKind.Resume)
        {
            _queuedHttp--;
        }
    }

    private sealed class Waiter(CatchUpAdmission owner, CatchUpKind kind)
    {
        public CatchUpAdmission Owner { get; } = owner;

        public CatchUpKind Kind { get; } = kind;

        public long Started { get; } = Stopwatch.GetTimestamp();

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The waiter's place in the queue while it waits; null once admitted, cancelled or stopped (under the lock).</summary>
        public LinkedListNode<Waiter>? Node { get; set; }

        public int InFlightAtAdmission { get; set; }
    }

    /// <summary>One admitted read; disposing it more than once returns the slot once.</summary>
    private sealed class Slot(CatchUpAdmission owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release();
            }
        }
    }
}
