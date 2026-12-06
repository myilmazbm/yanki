using System.Diagnostics;

namespace Yanki.WsLoad;

/// <summary>
/// The generator's thread pool's own lateness (the lead's decision on the reader's R1, 2026-12-06): the upload slots run
/// on the thread pool (the release clock releases each slot through a continuation that runs there), so a backed-up
/// pool makes the slots ask for their blocks late although the release clock and M3's scheduler-lag probe stay on time.
/// A dedicated background thread wakes every <see cref="Interval"/>; when no probe item is outstanding it queues one
/// work item to the pool and remembers the moment it queued it. When the item runs, its lateness is the time since. A
/// lateness above <see cref="Stalls.Above"/> is a stall stretch <c>[queued + 100 ms, ran)</c>, kept like the release
/// clock's stalls; the report cuts the stretches by the phase's window (<see cref="Stalls.Within"/>). Only one item is
/// outstanding at a time, so a long backlog is one stretch and the probe adds no load.
/// </summary>
internal sealed class ThreadPoolProbe : IDisposable
{
    private const long NotQueued = long.MinValue;

    /// <summary>How often the probe's thread looks (an item is queued only when none is outstanding).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(20);

    private readonly Action<Action> _queue;
    private readonly Func<long> _now;
    private readonly Func<long, bool>? _counts;
    private readonly List<(long From, long To)> _stalls = [];
    private readonly long _stallTicks = Ticks.Of(Stalls.Above);
    private Thread? _thread;
    private long _queuedAt = NotQueued;
    private int _outstanding;
    private volatile bool _stopped;

    /// <param name="queue">Queues a work item to the thread pool (the default); a test passes its own.</param>
    /// <param name="now">The clock (Stopwatch ticks, the one the other stall sums use; the default).</param>
    /// <param name="counts">Which queued moments <see cref="Lateness"/> keeps (the upload phase); null keeps every item.</param>
    public ThreadPoolProbe(Action<Action>? queue = null, Func<long>? now = null, Func<long, bool>? counts = null)
    {
        _queue = queue ?? (static item => ThreadPool.UnsafeQueueUserWorkItem(static run => run(), item, preferLocal: false));
        _now = now ?? Stopwatch.GetTimestamp;
        _counts = counts;
    }

    /// <summary>Each probe item's lateness (ran − queued), for the items queued in the counted moments.</summary>
    public Histogram Lateness { get; } = new();

    /// <summary>A test's hook: runs inside <see cref="StallsSnapshot"/> between its two reads.</summary>
    internal Action? AfterFirstRead { get; set; }

    /// <summary>Starts the probe's thread (once).</summary>
    public void Start()
    {
        if (_thread is null)
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "wsload-threadpool-probe", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    /// <summary>
    /// The stall stretches so far. An item still outstanding more than 100 ms is a stretch up to now, so a pool that
    /// never ran it is not a pool without stalls.
    /// </summary>
    public IReadOnlyList<(long From, long To)> StallsSnapshot()
    {
        // The outstanding item first, then the list: an item that runs in between has added its stretch (under the
        // lock) before it cleared its queued moment, so it is in the copied list; read the other way round it would be
        // in neither. The open stretch overlapping the item's own is harmless: the sum counts each moment once.
        long queued = Interlocked.Read(ref _queuedAt);
        long now = _now();
        AfterFirstRead?.Invoke();
        List<(long From, long To)> stretches;
        lock (_stalls)
        {
            stretches = [.. _stalls];
        }

        if (queued != NotQueued && now > queued + _stallTicks)
        {
            stretches.Add((queued + _stallTicks, now));
        }

        return stretches;
    }

    public void Dispose()
    {
        _stopped = true;
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    /// <summary>One look of the probe's thread: queues an item when none is outstanding.</summary>
    internal void Tick()
    {
        if (Interlocked.CompareExchange(ref _outstanding, 1, 0) != 0)
        {
            return;
        }

        long queued = _now();
        Interlocked.Exchange(ref _queuedAt, queued);
        _queue(() => Ran(queued));
    }

    private void Ran(long queued)
    {
        long ran = _now();
        if (_counts?.Invoke(queued) ?? true)
        {
            Lateness.RecordTicks(ran - queued);
        }

        long from = queued + _stallTicks;
        if (ran > from)
        {
            lock (_stalls)
            {
                _stalls.Add((from, ran));
            }
        }

        Interlocked.Exchange(ref _queuedAt, NotQueued);
        Volatile.Write(ref _outstanding, 0);
    }

    private void Loop()
    {
        using var pacer = new Pacer();
        long interval = Ticks.Of(Interval);
        while (!_stopped)
        {
            Tick();
            pacer.WaitUntil(Stopwatch.GetTimestamp() + interval);
        }
    }
}
