namespace Yanki.Files.Uploads;

/// <summary>
/// The stall rule of one part's request body (docs/protocol.md "Yükleme (T8)", "Durgun parça"; <c>FileContract.PartStallTimeout</c>):
/// every read of the body goes through <see cref="ReadAsync"/>, and a read that waits for the client longer than the limit
/// is cancelled and ends in <see cref="UploadPartStalledException"/>. Kestrel's minimum body rate is an average over the
/// whole body, so a request that delivered most of its part quickly may otherwise stay silent for hours while it holds
/// the part's gate (<see cref="PartWriteGate"/>).
/// </summary>
/// <remarks>
/// <para>The clock runs only while a read is pending: the time the node spends hashing and writing to the share between
/// reads never counts, and every read that returns a byte starts the clock again, so a line that trickles is alive.</para>
/// <para>The rule holds per request. On HTTP/2 the streams of one connection share its receive window, and Kestrel gives a
/// stream's bytes back to that window only as the application reads them: streams that are not reading (writing to a slow
/// share, waiting at a part's gate) can hold the whole window, and a sibling stream that is in a read then gets no byte and
/// is cut here although its client is alive. With Kestrel's defaults (connection 1 MiB, stream 768 KiB) two such streams
/// suffice (docs/protocol.md "Durgun parça", "HTTP/2'de sınır").</para>
/// <para>Cost: one timer per request, which re-arms itself at most once per limit (it never moves per read); a read
/// costs two timestamps and two volatile writes.</para>
/// <para>A long pause of the whole process (the garbage collector, a starved thread pool) could let the timer run before
/// the continuation of a read whose bytes arrived during the pause. So the limit is confirmed once: when it is reached the
/// timer looks again <see cref="Confirmation"/> later, and cuts only if the same read is still waiting.</para>
/// </remarks>
public sealed class PartBodyWatch : IDisposable
{
    /// <summary>How long after the limit the same pending read is looked at again before the cut.</summary>
    public static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time;
    private readonly TimeSpan _limit;
    private readonly CancellationToken _requestAborted;
    private readonly CancellationTokenSource _stalled = new();
    private readonly CancellationTokenSource _reads;
    private readonly ITimer _timer;
    private readonly Lock _lock = new();

    // The timestamp at which the pending read started waiting; 0 while no read is pending.
    private long _waitingSince;

    // The wait (its start) whose limit was reached once and is being confirmed.
    private long _confirming;
    private bool _disposed;

    /// <summary>Starts watching a body.</summary>
    /// <param name="time">The clock.</param>
    /// <param name="limit">How long one read may wait for the client.</param>
    /// <param name="requestAborted">The request's own token (the client reset the connection, the node is stopping).</param>
    public PartBodyWatch(TimeProvider time, TimeSpan limit, CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
        _time = time;
        _limit = limit;
        _requestAborted = requestAborted;
        _reads = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _stalled.Token);
        _timer = time.CreateTimer(static state => ((PartBodyWatch)state!).Check(), this, limit, Timeout.InfiniteTimeSpan);
    }

    /// <summary>True once a read waited longer than the limit.</summary>
    public bool Stalled => _stalled.IsCancellationRequested;

    /// <summary>
    /// Reads from <paramref name="body"/> into <paramref name="buffer"/> with the clock running.
    /// </summary>
    /// <exception cref="UploadPartStalledException">The read waited for the client longer than the limit.</exception>
    public async ValueTask<int> ReadAsync(Stream body, Memory<byte> buffer)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Stalled)
        {
            throw new UploadPartStalledException();
        }

        // 0 means "not waiting"; a timestamp of 0 is moved to 1 (one tick does not matter).
        Volatile.Write(ref _waitingSince, Math.Max(1, _time.GetTimestamp()));
        try
        {
            return await body.ReadAsync(buffer, _reads.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Stalled && !_requestAborted.IsCancellationRequested)
        {
            throw new UploadPartStalledException();
        }
        finally
        {
            Volatile.Write(ref _waitingSince, 0);
        }
    }

    /// <summary>Stops the clock.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Dispose();
        }

        // _stalled holds no timer or handle and is never disposed, so a cut racing this dispose cannot meet a disposed source.
        _reads.Dispose();
    }

    /// <summary>The timer: cut the pending read once its wait reached the limit twice, else re-arm for the earliest possible cut.</summary>
    private void Check()
    {
        lock (_lock)
        {
            if (_disposed || Stalled)
            {
                return;
            }

            long since = Volatile.Read(ref _waitingSince);
            TimeSpan due;
            if (since == 0)
            {
                // No read pending: the next one cannot reach the limit sooner than a limit from now.
                _confirming = 0;
                due = _limit;
            }
            else
            {
                TimeSpan waited = _time.GetElapsedTime(since);
                if (waited < _limit)
                {
                    due = _limit - waited;
                }
                else if (_confirming != since)
                {
                    _confirming = since;
                    due = Confirmation;
                }
                else
                {
                    due = Timeout.InfiniteTimeSpan;
                }
            }

            if (due != Timeout.InfiniteTimeSpan)
            {
                _timer.Change(due, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        // Outside the lock: the cancellation runs the read's callbacks, and they may end the request inline.
        try
        {
            _stalled.Cancel();
        }
        catch (AggregateException)
        {
            // A callback of the read failed; the read still ends (its token is cancelled). A timer callback must not throw.
        }
    }
}

/// <summary>A part's request body brought no byte for <c>FileContract.PartStallTimeout</c>: the endpoint aborts the request.</summary>
public sealed class UploadPartStalledException : Exception
{
    /// <summary>The default message.</summary>
    public UploadPartStalledException()
        : base("The part's request body made no progress within the stall limit; the request is aborted.")
    {
    }

    /// <summary>With a message.</summary>
    public UploadPartStalledException(string message)
        : base(message)
    {
    }

    /// <summary>With a message and an inner exception.</summary>
    public UploadPartStalledException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
