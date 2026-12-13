using System.Collections.Concurrent;

namespace Yanki.Files;

/// <summary>
/// One lane of the store's own workers (m4-share-silence): every call of <see cref="ShareBlobStore"/> that can block in the
/// file system runs on one of a lane's few dedicated threads, never on the caller's (a thread-pool thread of a request or a
/// job). A silent SMB server can therefore hold at most the lanes' bounds together, whatever the number of requests that
/// meet it.
/// </summary>
/// <remarks>
/// <para>A caller waits without a thread. It waits for a free worker at most the call limit
/// (<c>ShareProbeTimeoutSeconds</c>); a call that finds none in that time ends "unavailable" without touching the share and
/// without marking it (the workers are busy, the share itself was not asked). A call that runs longer than the limit
/// ends "unavailable" for its caller at that moment and is reported; the worker stays
/// with the blocked call until the file system returns, and what it returns then is handed to the call's
/// <c>late</c> action (a handle opened late is closed there) and nothing else. So a caller waits at most twice the limit:
/// once for a worker, once for its call. A running call that exceeds its limit is reported through the constructor's
/// callback.</para>
/// <para>Threads are started when calls wait and no worker is free, up to the bound, and end after a minute without work.</para>
/// <para>"No free worker" is never evidence about the share, for a request or for the share check: such a call ends with
/// <see cref="ShareCallTimeoutException.Ran"/> false and nothing is reported. The store keeps three sets of workers: the
/// requests' (<c>Yanki:Files:ShareCallWorkers</c>: opens, flushes, closes and the other calls), the I/O lane (as many
/// again, only to issue reads and writes on open handles, so an issue never waits behind a flush; m4-share-writes) and
/// the share check's own lane (one worker, outside both), so a full queue of request calls can neither delay a check nor
/// fail it. The check's lane does not queue behind a call of an earlier check
/// that is still blocked in the file system, nor behind posted work (<c>failWhenHeld</c>): its next call ends at once,
/// without a worker.</para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The workers live as long as their store (a singleton). SemaphoreSlim holds no kernel handle unless AvailableWaitHandle is read, which it never is; idle threads end by themselves.")]
internal sealed class ShareCallWorkers
{
    /// <summary>A worker without work for this long ends.</summary>
    internal static readonly TimeSpan IdleExit = TimeSpan.FromMinutes(1);

    [ThreadStatic]
    private static WorkItem? t_current;

    private readonly ConcurrentQueue<WorkItem> _queue = new();
    private readonly SemaphoreSlim _ready = new(0);
    private readonly Lock _gate = new();
    private readonly int _max;
    private readonly TimeProvider _time;
    private readonly Action<ShareOperation>? _timedOut;
    private readonly bool _failWhenHeld;
    private readonly string _name;
    private int _threads;
    private int _busy;
    private int _maxThreads;
    private int _held;
    private int _posted;

    /// <summary>Creates the workers.</summary>
    /// <param name="max">The most threads at once.</param>
    /// <param name="limit">The call limit.</param>
    /// <param name="time">The clock of the limits.</param>
    /// <param name="timedOut">Called on the caller's side each time a running call exceeds its limit; the store reports it.</param>
    /// <param name="failWhenHeld">
    /// True for the share check's lane: when every worker is held by a call whose caller has left (it exceeded its limit and
    /// is still blocked in the file system) or taken by posted work (<see cref="Post"/>, waiting or running), a new call does
    /// not wait for one and ends at once ("no free worker"). A call never waits in the lane's queue.
    /// </param>
    /// <param name="name">The name of the lane's threads (seen in a dump and by the tests).</param>
    public ShareCallWorkers(int max, TimeSpan limit, TimeProvider time, Action<ShareOperation>? timedOut = null, bool failWhenHeld = false, string name = "yanki-share")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
        _max = max;
        Limit = limit;
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _timedOut = timedOut;
        _failWhenHeld = failWhenHeld;
        _name = name ?? throw new ArgumentNullException(nameof(name));
    }

    /// <summary>A call's limit (and a caller's longest wait for a worker).</summary>
    public TimeSpan Limit { get; }

    /// <summary>The bound on threads.</summary>
    public int MaxWorkers => _max;

    /// <summary>Threads alive now.</summary>
    public int Threads => Volatile.Read(ref _threads);

    /// <summary>The most threads alive at once since the workers were made.</summary>
    public int MaxThreads => Volatile.Read(ref _maxThreads);

    /// <summary>Workers inside a call now (the store's gauge of workers in use reads it).</summary>
    public int Busy => Volatile.Read(ref _busy);

    /// <summary>Workers held by a call whose caller has left while it ran (blocked past its limit, or its caller cancelled).</summary>
    public int Held => Math.Max(0, Volatile.Read(ref _held));

    /// <summary>Posted work (<see cref="Post"/>) not finished yet, waiting or running.</summary>
    public int Posted => Volatile.Read(ref _posted);

    /// <summary>
    /// True on a worker whose call's caller has left (the call exceeded its limit or the caller was cancelled): what
    /// the call finds is no longer anybody's news, and the store does not report it (a late failure must not mark a share
    /// that a check has found available since).
    /// </summary>
    public static bool CurrentCallAbandoned => t_current is { IsAbandoned: true };

    /// <summary>
    /// Runs <paramref name="call"/> on a worker and waits for it within the limits above.
    /// </summary>
    /// <param name="operation">What the call does (named when it exceeds its limit).</param>
    /// <param name="call">The synchronous file system call. Its exceptions reach the caller as they are.</param>
    /// <param name="late">
    /// Runs on the worker with the call's result (default when it failed) when the call finishes after its caller left:
    /// closes what the call opened. Its own failures are swallowed.
    /// </param>
    /// <param name="cancellationToken">The caller's token: the caller leaves at once; the call is treated as late.</param>
    /// <exception cref="ShareCallTimeoutException">No worker in time, or the call exceeded its limit.</exception>
    public async Task<T> RunAsync<T>(ShareOperation operation, Func<T> call, Action<T?>? late, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();
        if (_failWhenHeld && Held + Posted >= _max)
        {
            // Every worker of the lane is still blocked in a call whose caller left, or taken by posted work that nobody
            // limits: waiting would measure that work, not the share now.
            throw new ShareCallTimeoutException(operation, ran: false, Limit);
        }

        var item = new WorkItem<T>(call, late);
        Enqueue(item);

        // Waiting for a worker.
        try
        {
            await item.Started.WaitAsync(Limit, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) when (item.TryAbandon(WorkItem.Queued))
        {
            throw new ShareCallTimeoutException(operation, ran: false, Limit);
        }
        catch (TimeoutException)
        {
            // Taken by a worker at that very moment: its own limit runs from its start.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!item.TryAbandon(WorkItem.Queued))
            {
                Leave(item, late);
            }

            throw;
        }

        // The call runs: its limit counts from its start on the worker.
        TimeSpan left = Limit - _time.GetElapsedTime(item.StartedAt);
        try
        {
            return await item.Result.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) when (AbandonRunning(item))
        {
            _timedOut?.Invoke(operation);
            throw new ShareCallTimeoutException(operation, ran: true, Limit);
        }
        catch (TimeoutException)
        {
            // Finished at that very moment.
            return await item.Result.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Leave(item, late);
            throw;
        }
    }

    /// <summary>
    /// The caller leaves a call that a worker has taken. While the call runs, its result goes to <paramref name="late"/> on
    /// the worker. When it finished for its caller at that very moment (state Done), nobody will read the result: it is
    /// handed to <paramref name="late"/> on a worker here (a handle opened just then is closed, not leaked).
    /// </summary>
    private void Leave<T>(WorkItem<T> item, Action<T?>? late)
    {
        if (AbandonRunning(item) || late is null)
        {
            return;
        }

        // Done: the result is set right after the state changes, so wait for it without a thread.
        _ = item.Result.ContinueWith(
            done =>
            {
                if (done.IsCompletedSuccessfully)
                {
                    T value = done.Result;
                    Post(() => late(value));
                }
                else
                {
                    _ = done.Exception; // observed: the caller has left
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Runs <paramref name="action"/> on a worker without waiting for it (closing a handle on a share known to be down: the
    /// request does not wait for SMB a second time). Its failures are swallowed.
    /// </summary>
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var item = new WorkItem<bool>(
            () =>
            {
                action();
                return true;
            },
            late: null);
        item.TryAbandon(WorkItem.Queued, keep: true);
        Interlocked.Increment(ref _posted);
        Enqueue(item);
    }

    /// <summary>The caller leaves a running call: true when it still ran (its worker counts as held until it returns).</summary>
    private bool AbandonRunning(WorkItem item)
    {
        if (!item.TryAbandon(WorkItem.Running))
        {
            return false;
        }

        Interlocked.Increment(ref _held);
        return true;
    }

    private void Enqueue(WorkItem item)
    {
        _queue.Enqueue(item);
        _ready.Release();
        EnsureWorkers();
    }

    /// <summary>Starts a thread when calls wait that no free worker will take, up to the bound.</summary>
    private void EnsureWorkers()
    {
        lock (_gate)
        {
            while (_threads < _max && _threads - Volatile.Read(ref _busy) < _queue.Count)
            {
                _threads++;
                if (_threads > _maxThreads)
                {
                    Volatile.Write(ref _maxThreads, _threads);
                }

                // UnsafeStart: a worker does not carry the context of the caller that happened to start it.
                var thread = new Thread(Work) { IsBackground = true, Name = _name };
                thread.UnsafeStart();
            }
        }
    }

    private void Work()
    {
        while (true)
        {
            if (!_ready.Wait(IdleExit))
            {
                lock (_gate)
                {
                    if (_ready.CurrentCount == 0)
                    {
                        _threads--;
                        return;
                    }
                }

                continue;
            }

            if (!_queue.TryDequeue(out WorkItem? item))
            {
                continue;
            }

            Interlocked.Increment(ref _busy);
            bool posted = item.IsPosted;
            try
            {
                // Calls still waiting behind this one get a thread of their own, up to the bound.
                EnsureWorkers();
                t_current = item;
                if (item.Execute(_time) && item.IsLeftWhileRunning)
                {
                    // Its caller left while it ran (AbandonRunning counted it): the worker is free again.
                    Interlocked.Decrement(ref _held);
                }
            }
            finally
            {
                t_current = null;
                if (posted)
                {
                    Interlocked.Decrement(ref _posted);
                }

                Interlocked.Decrement(ref _busy);
            }
        }
    }

    /// <summary>A call waiting for, or on, a worker.</summary>
    private abstract class WorkItem
    {
        public const int Queued = 0;
        public const int Running = 1;
        public const int Done = 2;
        public const int Abandoned = 3;

        // Posted work: runs even though nobody waits for it.
        private const int Detached = 4;

        private int _state;

        public TaskCompletionSource StartedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => StartedSource.Task;

        public long StartedAt { get; private set; }

        public bool IsAbandoned => Volatile.Read(ref _state) is Abandoned or Detached;

        /// <summary>Posted work: nobody waits for it (its state never changes).</summary>
        public bool IsPosted => Volatile.Read(ref _state) == Detached;

        /// <summary>After <see cref="Execute"/> returned true: the caller left while the call ran.</summary>
        public bool IsLeftWhileRunning => Volatile.Read(ref _state) == Abandoned;

        /// <summary>The caller leaves: true when the call was still in <paramref name="from"/>.</summary>
        public bool TryAbandon(int from, bool keep = false) =>
            Interlocked.CompareExchange(ref _state, keep ? Detached : Abandoned, from) == from;

        /// <summary>Runs the call unless its caller left while it waited; true when it ran.</summary>
        public bool Execute(TimeProvider time)
        {
            StartedAt = time.GetTimestamp();
            int state = Interlocked.CompareExchange(ref _state, Running, Queued);
            if (state == Abandoned)
            {
                return false; // the caller left while it waited: never touch the share for it
            }

            StartedSource.TrySetResult();
            Run(detached: state == Detached);
            return true;
        }

        /// <summary>Runs the call; hands its result to the caller, or to the late action when the caller has left.</summary>
        protected abstract void Run(bool detached);

        /// <summary>True when the call's result is the caller's (it had not left).</summary>
        protected bool TryFinish() => Interlocked.CompareExchange(ref _state, Done, Running) == Running;
    }

    private sealed class WorkItem<T>(Func<T> call, Action<T?>? late) : WorkItem
    {
        private readonly TaskCompletionSource<T> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Result => _result.Task;

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "A worker survives every failure of a call: the failure belongs to the caller, or to nobody once the caller left.")]
        protected override void Run(bool detached)
        {
            T? value = default;
            Exception? error = null;
            try
            {
                value = call();
            }
            catch (Exception ex)
            {
                error = ex;
            }

            if (!detached && TryFinish())
            {
                if (error is null)
                {
                    _result.TrySetResult(value!);
                }
                else
                {
                    _result.TrySetException(error);
                }

                return;
            }

            if (late is null)
            {
                return;
            }

            try
            {
                late(error is null ? value : default);
            }
            catch (Exception)
            {
                // Cleaning up after a caller that left: nobody to tell.
            }
        }
    }
}

/// <summary>A store call that found no worker within its limit, or ran longer than its limit (the share does not answer).</summary>
internal sealed class ShareCallTimeoutException : TimeoutException
{
    public ShareCallTimeoutException(ShareOperation operation, bool ran, TimeSpan limit)
        : base(ran
            ? $"A file share call ({operation}) did not return within {limit.TotalSeconds:0.#} s."
            : $"No file share worker was free within {limit.TotalSeconds:0.#} s for a call ({operation}).")
    {
        Operation = operation;
        Ran = ran;
    }

    public ShareCallTimeoutException()
    {
    }

    public ShareCallTimeoutException(string message)
        : base(message)
    {
    }

    public ShareCallTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The call.</summary>
    public ShareOperation Operation { get; }

    /// <summary>True when the call ran and exceeded its limit; false when it found no worker.</summary>
    public bool Ran { get; }
}
