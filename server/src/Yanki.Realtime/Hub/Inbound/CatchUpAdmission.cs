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
/// most <see cref="RealtimeOptions.CatchUpMaxConcurrentReads"/> of them run on the node at once; the rest wait. Nothing
/// on the write path (send, edit, reaction, delete, read cursor, their acks) and no other read passes here, so a
/// reconnect wave can only make its own reads wait.
/// </summary>
/// <remarks>
/// <para>A waiter is a <see cref="TaskCompletionSource"/> in one of two linked lists: it holds no pooled connection (a
/// read opens its connection after it was admitted) and no thread. It leaves its list when it is admitted, when its
/// token is cancelled (its connection or request ended) or when the node stops. A slot is handed from the read that ends
/// straight to the next waiter, so the number of reads running never exceeds the bound and a slot is never free while
/// anyone waits.</para>
/// <para>Two groups (m3-catchup, plan P20 (gt) 2): the later reads of a replay that already started (its page read, its
/// continuation reads, the member-list loads of the over-budget path after the first) are admitted before everything that
/// waits for a first read (the first read of another replay, <c>/sync</c>, <c>/changes</c>). The replay's gates are
/// closed and its live events pile up in a bounded buffer; making it wait behind the wave again turns that buffer's
/// overflow into <c>ResyncRequired</c>, which is more catch-up work for the same wave. Within each group the order is
/// arrival order. The later reads cannot hold the first reads back for ever: a replay joins the later group only when its
/// first read is admitted, and that admission is itself the first group moving forward (the head of the first list leaves
/// it); every replay has finitely many reads (one page read, continuation reads bounded by
/// <c>ReplayMaxFramesPerConversation</c> per conversation, one member-list load per requested conversation on the
/// over-budget path). So between two steps of the first group only finitely many later reads can be admitted, and each
/// waiter of a first read is reached after a bounded number of them.</para>
/// <para>The HTTP reads are answered <c>429</c> (memory protection and fairness, not a rate) when
/// <see cref="RealtimeOptions.CatchUpMaxQueuedReads"/> HTTP reads already wait, or when the same user already has
/// <see cref="MaxHttpReadsPerUser"/> HTTP reads waiting or running on this node. A resume read always queues: one
/// connection waits with at most one read, so the connections the node holds bound those waiters (and the per-user replay
/// budget bounds the Hellos), and a resume that waits is only delayed (it is never turned into <c>ResyncRequired</c>,
/// which would add work to the wave).</para>
/// </remarks>
public sealed class CatchUpAdmission : IDisposable
{
    /// <summary>
    /// The HTTP catch-up reads (<c>/sync</c>, <c>/changes</c>) one user may have waiting or running on one node at once
    /// (m3-catchup, plan P20 (gt) 4). Three devices that reconnect together, each with four <c>/changes</c> fills and one
    /// <c>/sync</c>, make 15; one more is a client in a loop. A constant, not a setting: it keeps a broken client from
    /// putting everyone's resume behind its own queue, whatever the node's size.
    /// </summary>
    public const int MaxHttpReadsPerUser = 16;

    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _started = new();
    private readonly LinkedList<Waiter> _first = new();
    private readonly Dictionary<Guid, int> _httpByUser = [];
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

    /// <summary>Catch-up reads waiting now, both groups (tests and diagnostics).</summary>
    public int Queued
    {
        get
        {
            lock (_gate)
            {
                return _started.Count + _first.Count;
            }
        }
    }

    /// <summary>HTTP catch-up reads of <paramref name="userId"/> waiting or running now (tests and diagnostics).</summary>
    public int HttpReadsOf(Guid userId)
    {
        lock (_gate)
        {
            return _httpByUser.GetValueOrDefault(userId);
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
    /// Waits for a slot for one SQL read of a resume; never refused, only delayed. <paramref name="started"/> is false
    /// for the replay's first read (the plan read, or the over-budget path's first member-list load) and true for every
    /// later read, which is admitted before the waiters of a first read. Dispose the slot when the read ended, also when it
    /// failed. Throws <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> ends the wait or
    /// the node stops (<see cref="IsStopping"/>); a cancelled waiter holds nothing.
    /// </summary>
    public async ValueTask<IDisposable> EnterResumeAsync(bool started, CancellationToken cancellationToken) =>
        (await EnterAsync(CatchUpKind.Resume, null, started, cancellationToken).ConfigureAwait(false))!;

    /// <summary>
    /// Waits for a slot for <c>/sync</c> or <c>/changes</c> of <paramref name="userId"/>. Returns the slot (dispose it when
    /// the read ended, also when it failed), or null when the request is to be answered <c>429</c>: the HTTP queue is
    /// full, or the user already has <see cref="MaxHttpReadsPerUser"/> HTTP reads waiting or running here. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> ends the wait or the node stops
    /// (<see cref="IsStopping"/>); a cancelled waiter holds nothing.
    /// </summary>
    public ValueTask<IDisposable?> EnterHttpAsync(CatchUpKind kind, Guid userId, CancellationToken cancellationToken)
    {
        if (kind == CatchUpKind.Resume)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "A resume read enters through EnterResumeAsync.");
        }

        return EnterAsync(kind, userId, started: false, cancellationToken);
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
            waiting = [.. _started, .. _first];
            _started.Clear();
            _first.Clear();
            foreach (Waiter w in waiting)
            {
                w.Node = null;
                Dequeued(w);

                // A waiter that never got a slot no longer counts for its user; the slots held still do until they end.
                ReleaseUser(w.UserId);
            }
        }

        foreach (Waiter w in waiting)
        {
            w.Completion.TrySetCanceled();
        }
    }

    private ValueTask<IDisposable?> EnterAsync(CatchUpKind kind, Guid? userId, bool started, CancellationToken cancellationToken)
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

            if (userId is { } user)
            {
                // The refusals touch nothing: a refused read holds no slot and no place in the user's count.
                int own = _httpByUser.GetValueOrDefault(user);
                if (own >= MaxHttpReadsPerUser || _queuedHttp >= _maxQueued)
                {
                    _metrics?.CatchUpRejected(kind);
                    return ValueTask.FromResult<IDisposable?>(null);
                }

                _httpByUser[user] = own + 1;
            }

            // A slot is never free while anyone waits (Release hands it over), so a free slot is this read's.
            if (_inFlight < _maxConcurrent)
            {
                _inFlight++;
                _metrics?.CatchUpAdmitted(kind, TimeSpan.Zero, _inFlight);
                return ValueTask.FromResult<IDisposable?>(new Slot(this, userId));
            }

            waiter = new Waiter(this, kind, userId);
            waiter.Node = (started ? _started : _first).AddLast(waiter);
            queued = _started.Count + _first.Count;
            if (userId is not null)
            {
                _queuedHttp++;
            }
        }

        _metrics?.CatchUpQueued(queued);
        return WaitAsync(waiter, cancellationToken);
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
        return new Slot(this, waiter.UserId);
    }

    private void Cancel(Waiter waiter, CancellationToken token)
    {
        lock (_gate)
        {
            if (waiter.Node is not { } node)
            {
                // Already admitted (the slot is the caller's and goes back when it disposes it) or the node stopped.
                return;
            }

            node.List!.Remove(node);
            waiter.Node = null;
            Dequeued(waiter);
            ReleaseUser(waiter.UserId);
        }

        waiter.Completion.TrySetCanceled(token);
    }

    private void Release(Guid? userId)
    {
        Waiter? next = null;
        lock (_gate)
        {
            ReleaseUser(userId);

            // The later reads of started replays first, then the first reads and HTTP reads, each in arrival order.
            LinkedListNode<Waiter>? head = _started.First ?? _first.First;
            if (_disposed || head is null)
            {
                _inFlight--;
            }
            else
            {
                // The slot passes to the waiter: _inFlight is unchanged.
                next = head.Value;
                head.List!.Remove(head);
                next.Node = null;
                Dequeued(next);
                next.InFlightAtAdmission = _inFlight;
            }
        }

        next?.Completion.TrySetResult();
    }

    /// <summary>Under the lock: a waiter left its list.</summary>
    private void Dequeued(Waiter waiter)
    {
        if (waiter.UserId is not null)
        {
            _queuedHttp--;
        }
    }

    /// <summary>Under the lock: one HTTP read of the user ended (its slot went back, or it stopped waiting).</summary>
    private void ReleaseUser(Guid? userId)
    {
        if (userId is not { } user)
        {
            return;
        }

        int own = _httpByUser[user] - 1;
        Debug.Assert(own >= 0, "an HTTP read was released twice");
        if (own == 0)
        {
            _httpByUser.Remove(user);
        }
        else
        {
            _httpByUser[user] = own;
        }
    }

    private sealed class Waiter(CatchUpAdmission owner, CatchUpKind kind, Guid? userId)
    {
        public CatchUpAdmission Owner { get; } = owner;

        public CatchUpKind Kind { get; } = kind;

        /// <summary>The user of an HTTP read; null for a resume read.</summary>
        public Guid? UserId { get; } = userId;

        public long Started { get; } = Stopwatch.GetTimestamp();

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The waiter's place in its list while it waits; null once admitted, cancelled or stopped (under the lock).</summary>
        public LinkedListNode<Waiter>? Node { get; set; }

        public int InFlightAtAdmission { get; set; }
    }

    /// <summary>One admitted read; disposing it more than once returns the slot once.</summary>
    private sealed class Slot(CatchUpAdmission owner, Guid? userId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(userId);
            }
        }
    }
}
