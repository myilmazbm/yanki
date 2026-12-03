using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime;
using System.Text.Json;

namespace Yanki.Core.Diagnostics;

/// <summary>
/// What a process did inside itself during a run (docs/m2-plan.md section 4, decisions of 2026-11-30, 2 and 6a): garbage
/// collections with their pauses, heap and committed memory, the thread pool, and a pause detector that tells a stop of
/// the whole process from a starved thread pool. Diagnostic only, for load and chaos runs: the node starts one with its
/// instrument dump (<c>Yanki:Realtime:InstrumentDumpPath</c>), the load generator for every run.
/// </summary>
/// <remarks>
/// <para>Nothing of it is on a hot path. Collections are read from the runtime's own events (an in-process listener on the
/// GC keyword at informational level: a handful of events per collection, none per allocation). The detector is one
/// dedicated thread that sleeps <see cref="RuntimeMonitorOptions.DetectorIntervalMs"/> and one thread-pool timer that does
/// the same; each measures how late it woke. A late dedicated thread means the whole process (or the machine) did not
/// run: a blocking collection's suspension stops it too. A thread-pool timer that is late while the dedicated thread is
/// not means the pool did not get to its queue. The dedicated thread also samples memory and the pool once a second.</para>
/// <para>Each lateness at or above <see cref="RuntimeMonitorOptions.PauseThresholdMs"/> and each collection pause at or
/// above it is kept with its time and length. <see cref="TakePauses"/> joins the ones that overlap into one pause, once
/// they are <see cref="SettleDelay"/> old (the runtime's events arrive a little after the fact), so that a caller can log
/// one line per pause; at most <c>MaxKept</c> wait to be taken (a process that never takes them, such as the load
/// generator, keeps the first ones and counts the rest). Thread-safe.</para>
/// <para>When <see cref="RuntimeMonitorOptions.CollectionLogMax"/> is above 0 (only the node's instrument dump asks for it,
/// so the load generator's report stays as it was), each suspension is also kept as one row of a collection log: what the collection was (generation, reason, kind, heaps, the
/// generation-0 budget), where its pause went (suspending the threads, marking by kind of root as the slowest heap saw it,
/// what came after the mark, restarting) and what it found (generation sizes before and after, promoted bytes, pinned
/// objects, handles), from the same informational GC events and <see cref="GC.GetGCMemoryInfo(GCKind)"/>. It also says how
/// short of memory the collector found the machine (m3-memory): the memory load and the high-memory-load threshold of that
/// collection, and the conditions that decided its generation (the runtime's condemn reasons, among them high and very
/// high memory load).</para>
/// </remarks>
public sealed class RuntimeMonitor : IDisposable
{
    /// <summary>How old a lateness or collection must be before <see cref="TakePauses"/> joins it into a pause.</summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2);

    private const int MaxKept = 5_000;
    private const int Generations = 5;
    private const int LongestKept = 20;

    private static readonly double[] PauseBucketsMs = [1, 5, 10, 50, 100, 500, 1_000];

    private readonly RuntimeMonitorOptions _options;
    private readonly TimeProvider _time;
    private readonly long _startTicks;
    private readonly DateTimeOffset _startUtc;
    private readonly TimeSpan _startPause = GC.GetTotalPauseDuration();
    private readonly int[] _startCollections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    private readonly Lock _gate = new();
    private readonly GcListener _listener;
    private readonly Thread _thread;
    private readonly ITimer _poolTimer;
    private readonly CancellationTokenSource _stop = new();

    // Under _gate.
    private readonly List<Lateness> _dedicated = [];
    private readonly List<Lateness> _pool = [];
    private readonly List<GcPause> _gcPausesOverThreshold = [];
    private readonly List<GcPause> _longest = [];
    private readonly long[] _pauseBuckets = new long[PauseBucketsMs.Length + 1];
    private readonly List<Sample> _timeline = [];
    private readonly List<CollectionRow> _collectionLog = [];
    private readonly List<Pause> _pending = [];
    private long _dedicatedDropped;
    private long _collectionLogDropped;
    private long _pendingDropped;
    private long _poolDropped;
    private long _gcPauseCount;
    private double _gcPauseTotalMs;
    private double _dedicatedMaxMs;
    private double _poolMaxMs;
    private long _peakHeap;
    private long _peakCommitted;
    private long _peakWorkingSet;
    private int _peakThreads;
    private long _peakQueued;
    private Sample _period;
    private int _pausesReported;
    private long _poolExpected;

    /// <summary>Starts the listener, the dedicated thread and the thread-pool timer.</summary>
    public RuntimeMonitor(RuntimeMonitorOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new RuntimeMonitorOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.DetectorIntervalMs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.PauseThresholdMs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.TimelineIntervalSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.CollectionLogMax, 0);
        _time = timeProvider ?? TimeProvider.System;
        _startTicks = _time.GetTimestamp();
        _startUtc = _time.GetUtcNow();
        _period = Sample.Empty(0);
        _listener = new GcListener(this);
        _thread = new Thread(DetectorLoop)
        {
            IsBackground = true,
            Name = "yanki-pause-detector",
            // Above the process's own threads, so that a busy process does not read as a stopped one; a suspension for a
            // collection, and a machine that does not run the process, stop it all the same.
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
        _poolExpected = _time.GetTimestamp() + Ticks(_options.DetectorIntervalMs);
        _poolTimer = _time.CreateTimer(static state => ((RuntimeMonitor)state!).PoolTick(), this, TimeSpan.FromMilliseconds(_options.DetectorIntervalMs), Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Pauses at or above the threshold that are at least <see cref="SettleDelay"/> old and were not taken before, each
    /// lateness and collection pause that overlaps another joined into one. For a log line per pause.
    /// </summary>
    /// <param name="all">Takes every pause that is waiting, settled or not (once, when the caller stops).</param>
    public IReadOnlyList<Pause> TakePauses(bool all = false)
    {
        long settled = all ? long.MaxValue : _time.GetTimestamp() - Ticks(SettleDelay.TotalMilliseconds);
        lock (_gate)
        {
            var ready = new List<Pause>();
            _pending.Sort(static (a, b) => a.StartTicks.CompareTo(b.StartTicks));
            int i = 0;
            while (i < _pending.Count && _pending[i].EndTicks <= settled)
            {
                Pause joined = _pending[i];
                int j = i + 1;
                while (j < _pending.Count && _pending[j].StartTicks <= joined.EndTicks)
                {
                    joined = joined.Join(_pending[j]);
                    j++;
                }

                if (joined.EndTicks > settled)
                {
                    break;
                }

                ready.Add(joined with { AtSeconds = Seconds(joined.StartTicks), Utc = Utc(joined.StartTicks) });
                i = j;
            }

            _pending.RemoveRange(0, i);
            _pausesReported += ready.Count;
            return ready;
        }
    }

    /// <summary>Writes the monitor's state as the properties of the current JSON object (see docs/load-tools.md).</summary>
    public void WriteTo(Utf8JsonWriter json)
    {
        ArgumentNullException.ThrowIfNull(json);
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        IReadOnlyDictionary<string, object> config = GC.GetConfigurationVariables();
        lock (_gate)
        {
            json.WriteString("startedUtc", _startUtc.UtcDateTime);
            json.WriteNumber("startedTicks", _startTicks);
            json.WriteNumber("frequency", Stopwatch.Frequency);
            json.WriteNumber("seconds", Math.Round(Seconds(_time.GetTimestamp()), 1));
            json.WriteNumber("pauseThresholdMs", _options.PauseThresholdMs);
            json.WriteNumber("processorCount", Environment.ProcessorCount);

            json.WriteStartObject("gc");
            json.WriteString("mode", GCSettings.IsServerGC ? "server" : "workstation");
            if (config.TryGetValue("HeapCount", out object? heaps))
            {
                json.WriteNumber("heaps", Convert.ToInt64(heaps, CultureInfo.InvariantCulture));
            }
            else
            {
                json.WriteNull("heaps");
            }

            json.WriteString("latencyMode", GCSettings.LatencyMode.ToString());
            json.WriteStartObject("configuration");
            foreach (KeyValuePair<string, object> pair in config.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                json.WriteString(pair.Key, Convert.ToString(pair.Value, CultureInfo.InvariantCulture));
            }

            json.WriteEndObject();
            json.WriteBoolean("eventsSeen", _listener.Enabled);
            json.WriteStartObject("collections");
            json.WriteNumber("gen0", GC.CollectionCount(0) - _startCollections[0]);
            json.WriteNumber("gen1", GC.CollectionCount(1) - _startCollections[1]);
            json.WriteNumber("gen2", GC.CollectionCount(2) - _startCollections[2]);
            json.WriteString("note", "since the monitor started; a gen1 collection also counts in gen0, a gen2 one in gen1 and gen0 (GC.CollectionCount)");
            json.WriteEndObject();
            json.WriteNumber("totalPauseMs", Math.Round((GC.GetTotalPauseDuration() - _startPause).TotalMilliseconds, 3));
            json.WriteNumber("pauses", _gcPauseCount);
            json.WriteNumber("pausesTotalMsFromEvents", Math.Round(_gcPauseTotalMs, 3));
            json.WriteStartObject("pauseHistogramMs");
            for (int b = 0; b < _pauseBuckets.Length; b++)
            {
                json.WriteNumber(b < PauseBucketsMs.Length ? string.Create(CultureInfo.InvariantCulture, $"lt{PauseBucketsMs[b]}") : string.Create(CultureInfo.InvariantCulture, $"ge{PauseBucketsMs[^1]}"), _pauseBuckets[b]);
            }

            json.WriteEndObject();
            json.WriteStartArray("longestPauses");
            foreach (GcPause pause in _longest.OrderByDescending(static p => p.DurationMs))
            {
                WritePause(json, pause);
            }

            json.WriteEndArray();
            json.WriteStartArray("pausesOverThreshold");
            foreach (GcPause pause in _gcPausesOverThreshold)
            {
                WritePause(json, pause);
            }

            json.WriteEndArray();
            if (_options.CollectionLogMax > 0)
            {
                WriteCollectionLog(json);
            }

            json.WriteStartObject("memory");
            json.WriteNumber("heapMb", Mb(info.HeapSizeBytes));
            json.WriteNumber("committedMb", Mb(info.TotalCommittedBytes));
            json.WriteNumber("fragmentedMb", Mb(info.FragmentedBytes));
            json.WriteNumber("peakHeapMb", Mb(_peakHeap));
            json.WriteNumber("peakCommittedMb", Mb(_peakCommitted));
            json.WriteNumber("peakWorkingSetMb", Mb(_peakWorkingSet));
            json.WriteEndObject();
            json.WriteEndObject();

            json.WriteStartObject("threadPool");
            json.WriteNumber("threads", ThreadPool.ThreadCount);
            json.WriteNumber("queued", ThreadPool.PendingWorkItemCount);
            json.WriteNumber("completed", ThreadPool.CompletedWorkItemCount);
            json.WriteNumber("peakThreads", _peakThreads);
            json.WriteNumber("peakQueued", _peakQueued);
            json.WriteEndObject();

            json.WriteStartObject("timeline");
            json.WriteNumber("intervalSeconds", _options.TimelineIntervalSeconds);
            json.WriteString("columns", "atSeconds, heapMbMax, committedMbMax, workingSetMbMax, threadsMax, queuedMax (each the largest one-second sample of the interval)");
            json.WriteStartArray("rows");
            foreach (Sample sample in _timeline.Append(_period).Where(static s => s.Samples > 0))
            {
                json.WriteStartArray();
                json.WriteNumberValue(sample.AtSeconds);
                json.WriteNumberValue(Mb(sample.Heap));
                json.WriteNumberValue(Mb(sample.Committed));
                json.WriteNumberValue(Mb(sample.WorkingSet));
                json.WriteNumberValue(sample.Threads);
                json.WriteNumberValue(sample.Queued);
                json.WriteEndArray();
            }

            json.WriteEndArray();
            json.WriteEndObject();

            json.WriteStartObject("pauseDetector");
            json.WriteNumber("intervalMs", _options.DetectorIntervalMs);
            json.WriteNumber("thresholdMs", _options.PauseThresholdMs);
            json.WriteString("note", "lateness = how much later than its interval a sleeper woke. dedicatedThread late: the whole process (or the machine) did not run, a blocking collection included; threadPoolTimer late with the dedicated thread on time: the thread pool did not get to its queue");
            WriteLateness(json, "dedicatedThread", _dedicated, _dedicatedMaxMs, _dedicatedDropped);
            WriteLateness(json, "threadPoolTimer", _pool, _poolMaxMs, _poolDropped);
            json.WriteNumber("pausesLogged", _pausesReported);
            json.WriteNumber("pausesNotKept", _pendingDropped);
            json.WriteEndObject();
        }
    }

    /// <summary>Stops the thread, the timer and the listener.</summary>
    public void Dispose()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        _stop.Cancel();
        _poolTimer.Dispose();
        _thread.Join(TimeSpan.FromSeconds(2));
        _listener.Dispose();
        _stop.Dispose();
    }

    private static void WritePause(Utf8JsonWriter json, GcPause pause)
    {
        json.WriteStartObject();
        json.WriteString("utc", pause.Utc);
        json.WriteNumber("atSeconds", Math.Round(pause.AtSeconds, 3));
        json.WriteNumber("ticks", pause.StartTicks);
        json.WriteNumber("durationMs", Math.Round(pause.DurationMs, 3));
        json.WriteNumber("gcIndex", pause.Index);
        json.WriteNumber("generation", pause.Generation);
        json.WriteString("reason", pause.Reason);
        json.WriteString("type", pause.Type);
        json.WriteBoolean("blocking", pause.Blocking);
        json.WriteEndObject();
    }

    // Under _gate.
    private void WriteCollectionLog(Utf8JsonWriter json)
    {
        json.WriteStartObject("collectionLog");
        json.WriteNumber("kept", _collectionLog.Count);
        json.WriteNumber("notKept", _collectionLogDropped);
        json.WriteStartArray("markKinds");
        foreach (string kind in GcListener.MarkKindNames)
        {
            json.WriteStringValue(kind);
        }

        json.WriteEndArray();
        json.WriteNumber("totalAvailableMemoryMb", Mb(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes));
        json.WriteString("columns", "gcIndex, utc, atSeconds, generation, reason, type, heaps, gen0BudgetMb, pauseMs, suspendMs, markMs, afterMarkMs, restartMs, markMsByKind[], markPromotedMbByKind[], sizeBeforeMb[gen0..4], sizeAfterMb[gen0..4], promotedMb[gen0..4], pinnedObjects, handles, compacted, mechanisms, pauseMode, memoryPressure, memoryLoadMb, highMemoryLoadThresholdMb, condemnConditions");
        json.WriteString("note", "one row per suspension; markMsByKind is the slowest heap's time per kind of root (the time between its mark events), markMs the slowest heap's whole mark, afterMarkMs from the last mark event to the collection's end (plan, relocate or compact, sweep); compacted from the collection's mechanisms (bit 1), else from GC.GetGCMemoryInfo; memoryPressure is the memory load in percent the collection started with (GCGlobalHeapHistory); memoryLoadMb and highMemoryLoadThresholdMb from GC.GetGCMemoryInfo of that collection (the collector is short of memory at or above the threshold); condemnConditions the bits of the runtime's condemn conditions, OR over the heaps (GCPerHeapHistory CondemnReasons1; bit 2 high memory load, bit 3 very high memory load); -1 or empty where the events did not say; a background collection's rows carry -1 in memoryPressure and condemnConditions and almost always in memoryLoadMb and highMemoryLoadThresholdMb (its history events and its GC.GetGCMemoryInfo come after its suspensions have closed), so -1 there does not mean the machine had room; the ephemeral collection that starts a background one (condemn bit 15) carries memoryPressure 0; gcIndex -1: a suspension for something else");
        json.WriteStartArray("rows");
        foreach (CollectionRow row in _collectionLog)
        {
            json.WriteStartArray();
            json.WriteNumberValue(row.Index);
            json.WriteStringValue(row.Utc);
            json.WriteNumberValue(Math.Round(row.AtSeconds, 3));
            json.WriteNumberValue(row.Generation);
            json.WriteStringValue(row.Reason);
            json.WriteStringValue(row.Type);
            json.WriteNumberValue(row.Heaps);
            json.WriteNumberValue(row.Gen0Budget < 0 ? -1 : Math.Round(row.Gen0Budget / (1024.0 * 1024.0), 2));
            json.WriteNumberValue(Math.Round(row.PauseMs, 3));
            json.WriteNumberValue(Math.Round(row.SuspendMs, 3));
            json.WriteNumberValue(Math.Round(row.MarkMs, 3));
            json.WriteNumberValue(Math.Round(row.AfterMarkMs, 3));
            json.WriteNumberValue(Math.Round(row.RestartMs, 3));
            WriteValues(json, row.MarkMsByKind, 1, 3);
            WriteValues(json, row.MarkBytesByKind, 1024.0 * 1024.0, 2);
            WriteValues(json, row.SizeBefore, 1024.0 * 1024.0, 2);
            WriteValues(json, row.SizeAfter, 1024.0 * 1024.0, 2);
            WriteValues(json, row.Promoted, 1024.0 * 1024.0, 2);
            json.WriteNumberValue(row.Pinned);
            json.WriteNumberValue(row.Handles);
            json.WriteBooleanValue(row.Compacted);
            json.WriteNumberValue(row.Mechanisms);
            json.WriteNumberValue(row.PauseMode);
            json.WriteNumberValue(row.MemoryPressure);
            json.WriteNumberValue(row.MemoryLoad < 0 ? -1 : Mb(row.MemoryLoad));
            json.WriteNumberValue(row.HighMemoryLoadThreshold < 0 ? -1 : Mb(row.HighMemoryLoadThreshold));
            json.WriteNumberValue(row.CondemnConditions);
            json.WriteEndArray();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteValues(Utf8JsonWriter json, double[] values, double divisor, int digits)
    {
        json.WriteStartArray();
        foreach (double value in values)
        {
            json.WriteNumberValue(value < 0 ? -1 : Math.Round(value / divisor, digits));
        }

        json.WriteEndArray();
    }

    private void RecordCollection(CollectionRow row)
    {
        lock (_gate)
        {
            if (_collectionLog.Count < _options.CollectionLogMax)
            {
                _collectionLog.Add(row);
            }
            else
            {
                _collectionLogDropped++;
            }
        }
    }

    private void WriteLateness(Utf8JsonWriter json, string name, List<Lateness> list, double max, long dropped)
    {
        json.WriteStartObject(name);
        json.WriteNumber("maxLatenessMs", Math.Round(max, 3));
        json.WriteNumber("overThreshold", list.Count + dropped);
        json.WriteNumber("notKept", dropped);
        json.WriteStartArray("events");
        foreach (Lateness late in list)
        {
            json.WriteStartObject();
            json.WriteString("utc", Utc(late.StartTicks));
            json.WriteNumber("atSeconds", Math.Round(Seconds(late.StartTicks), 3));
            json.WriteNumber("ticks", late.StartTicks);
            json.WriteNumber("latenessMs", Math.Round(late.Ms, 3));
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    private void DetectorLoop()
    {
        int interval = _options.DetectorIntervalMs;
        long sampleEvery = Ticks(1_000);
        long nextSample = _time.GetTimestamp();
        while (!_stop.IsCancellationRequested)
        {
            long before = _time.GetTimestamp();
            Thread.Sleep(interval);
            long after = _time.GetTimestamp();
            double late = Ms(after - before) - interval;
            if (late >= _options.PauseThresholdMs)
            {
                // The sleeper went to sleep at `before` and should have woken interval ms later: the stop began then.
                long start = before + Ticks(interval);
                RecordLateness(dedicated: true, start, late);
            }

            if (after >= nextSample)
            {
                nextSample = after + sampleEvery;
                SampleRuntime(after);
            }
        }
    }

    private void PoolTick()
    {
        long now = _time.GetTimestamp();
        long expected = Interlocked.Read(ref _poolExpected);
        double late = Ms(now - expected);
        if (late >= _options.PauseThresholdMs)
        {
            RecordLateness(dedicated: false, expected, late);
        }

        if (_stop.IsCancellationRequested)
        {
            return;
        }

        Interlocked.Exchange(ref _poolExpected, _time.GetTimestamp() + Ticks(_options.DetectorIntervalMs));
        try
        {
            _poolTimer.Change(TimeSpan.FromMilliseconds(_options.DetectorIntervalMs), Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private void RecordLateness(bool dedicated, long start, double ms)
    {
        lock (_gate)
        {
            List<Lateness> list = dedicated ? _dedicated : _pool;
            if (list.Count < MaxKept)
            {
                list.Add(new Lateness(start, ms));
            }
            else if (dedicated)
            {
                _dedicatedDropped++;
            }
            else
            {
                _poolDropped++;
            }

            if (dedicated)
            {
                _dedicatedMaxMs = Math.Max(_dedicatedMaxMs, ms);
            }
            else
            {
                _poolMaxMs = Math.Max(_poolMaxMs, ms);
            }

            long end = start + Ticks(ms);
            AddPending(dedicated
                ? new Pause { StartTicks = start, EndTicks = end, DedicatedLatenessMs = ms }
                : new Pause { StartTicks = start, EndTicks = end, ThreadPoolLatenessMs = ms });
        }
    }

    // Under _gate.
    private void AddPending(Pause pause)
    {
        if (_pending.Count < MaxKept)
        {
            _pending.Add(pause);
        }
        else
        {
            _pendingDropped++;
        }
    }

    private void RecordGcPause(GcPause pause)
    {
        lock (_gate)
        {
            _gcPauseCount++;
            _gcPauseTotalMs += pause.DurationMs;
            int bucket = Array.FindIndex(PauseBucketsMs, b => pause.DurationMs < b);
            _pauseBuckets[bucket < 0 ? PauseBucketsMs.Length : bucket]++;
            if (_longest.Count < LongestKept)
            {
                _longest.Add(pause);
            }
            else
            {
                int shortest = 0;
                for (int i = 1; i < _longest.Count; i++)
                {
                    if (_longest[i].DurationMs < _longest[shortest].DurationMs)
                    {
                        shortest = i;
                    }
                }

                if (_longest[shortest].DurationMs < pause.DurationMs)
                {
                    _longest[shortest] = pause;
                }
            }

            if (pause.DurationMs >= _options.PauseThresholdMs)
            {
                if (_gcPausesOverThreshold.Count < MaxKept)
                {
                    _gcPausesOverThreshold.Add(pause);
                }

                AddPending(new Pause
                {
                    StartTicks = pause.StartTicks,
                    EndTicks = pause.StartTicks + Ticks(pause.DurationMs),
                    GcPauseMs = pause.DurationMs,
                    GcGeneration = pause.Generation,
                    GcReason = pause.Reason,
                    GcBlocking = pause.Blocking,
                });
            }
        }
    }

    private void SampleRuntime(long now)
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long heap = info.HeapSizeBytes;
        long committed = info.TotalCommittedBytes;
        long workingSet = Environment.WorkingSet;
        int threads = ThreadPool.ThreadCount;
        long queued = ThreadPool.PendingWorkItemCount;
        double at = Seconds(now);
        lock (_gate)
        {
            _peakHeap = Math.Max(_peakHeap, heap);
            _peakCommitted = Math.Max(_peakCommitted, committed);
            _peakWorkingSet = Math.Max(_peakWorkingSet, workingSet);
            _peakThreads = Math.Max(_peakThreads, threads);
            _peakQueued = Math.Max(_peakQueued, queued);
            double periodStart = Math.Floor(at / _options.TimelineIntervalSeconds) * _options.TimelineIntervalSeconds;
            if (_period.Samples > 0 && periodStart > _period.AtSeconds)
            {
                _timeline.Add(_period);
                _period = Sample.Empty(periodStart);
            }
            else if (_period.Samples == 0)
            {
                _period = Sample.Empty(periodStart);
            }

            _period = new Sample(
                _period.AtSeconds,
                _period.Samples + 1,
                Math.Max(_period.Heap, heap),
                Math.Max(_period.Committed, committed),
                Math.Max(_period.WorkingSet, workingSet),
                Math.Max(_period.Threads, threads),
                Math.Max(_period.Queued, queued));
        }
    }

    private double Seconds(long ticks) => (ticks - _startTicks) / (double)Stopwatch.Frequency;

    private DateTime Utc(long ticks) => _startUtc.UtcDateTime + TimeSpan.FromSeconds(Seconds(ticks));

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    private static double Mb(long bytes) => Math.Round(bytes / (1024.0 * 1024.0), 1);

    private readonly record struct Lateness(long StartTicks, double Ms);

    private readonly record struct Sample(double AtSeconds, int Samples, long Heap, long Committed, long WorkingSet, int Threads, long Queued)
    {
        public static Sample Empty(double at) => new(at, 0, 0, 0, 0, 0, 0);
    }

    private sealed record GcPause(long StartTicks, DateTime Utc, double AtSeconds, double DurationMs, long Index, int Generation, string Reason, string Type, bool Blocking);

    private sealed record CollectionRow(
        long Index,
        DateTime Utc,
        double AtSeconds,
        int Generation,
        string Reason,
        string Type,
        long Heaps,
        long Gen0Budget,
        double PauseMs,
        double SuspendMs,
        double MarkMs,
        double AfterMarkMs,
        double RestartMs,
        double[] MarkMsByKind,
        double[] MarkBytesByKind,
        double[] SizeBefore,
        double[] SizeAfter,
        double[] Promoted,
        long Pinned,
        long Handles,
        bool Compacted,
        long Mechanisms,
        long PauseMode,
        long MemoryPressure,
        long MemoryLoad,
        long HighMemoryLoadThreshold,
        long CondemnConditions);

    /// <summary>The runtime's GC events (provider <c>Microsoft-Windows-DotNETRuntime</c>, keyword GC, informational).</summary>
    private sealed class GcListener : EventListener
    {
        private const string RuntimeProvider = "Microsoft-Windows-DotNETRuntime";
        private const EventKeywords GcKeyword = (EventKeywords)0x1;
        private const long CompactionMechanism = 1 << 1;

        // Field initializers run before the base constructor, which may already call OnEventSourceCreated.
        private readonly List<EventSource> _early = [];
        private readonly Lock _gate = new();
        private RuntimeMonitor? _owner;
        private long _suspendTicks;
        private DateTime _suspendUtc;
        private long _gcIndex = -1;
        private int _gcGeneration;
        private uint _gcReason;
        private uint _gcType;
        private bool _gcInSuspension;
        private long _backgroundIndex = -1;

        // The suspension being described for the collection log; all on the listener's one dispatch thread.
        private readonly Dictionary<long, (long Last, double[] Ms)> _markByHeap = [];
        private readonly double[] _markBytes = new double[MarkKindNames.Count];
        private long _suspendEndTicks;
        private long _gcStartTicks;
        private long _gcEndTicks;
        private long _restartBeginTicks;
        private long _heaps = -1;
        private long _gen0Budget = -1;
        private long _mechanisms = -1;
        private long _pauseMode = -1;
        private long _memoryPressure = -1;
        private double[]? _sizeAfter;
        private double[]? _promoted;
        private long _pinned = -1;
        private long _handles = -1;
        private long _condemnConditions = -1;

        public GcListener(RuntimeMonitor owner)
        {
            lock (_gate)
            {
                _owner = owner;
                foreach (EventSource source in _early)
                {
                    EnableEvents(source, EventLevel.Informational, GcKeyword);
                }

                _early.Clear();
            }
        }

        /// <summary>The runtime's kinds of mark root (GCMarkWithType's Type), by number.</summary>
        public static IReadOnlyList<string> MarkKindNames { get; } =
            ["stack", "finalizeQueue", "handles", "olderGenerations", "sizedRef", "overflow", "dependentHandles", "newFinalizeQueue", "steal", "background"];

        public bool Enabled { get; private set; }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name != RuntimeProvider)
            {
                return;
            }

            lock (_gate)
            {
                if (_owner is null)
                {
                    _early.Add(eventSource);
                    return;
                }
            }

            EnableEvents(eventSource, EventLevel.Informational, GcKeyword);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            RuntimeMonitor? owner = _owner;
            if (owner is null)
            {
                return;
            }

            Enabled = true;
            bool log = owner._options.CollectionLogMax > 0;
            switch (eventData.EventId)
            {
                case 9: // GCSuspendEEBegin_V1
                    _suspendTicks = owner.ToTicks(eventData.TimeStamp);
                    _suspendUtc = eventData.TimeStamp.ToUniversalTime();
                    _gcInSuspension = false;
                    ResetDetail();
                    break;
                case 8: // GCSuspendEEEnd_V1
                    _suspendEndTicks = owner.ToTicks(eventData.TimeStamp);
                    break;
                case 7: // GCRestartEEBegin_V1
                    _restartBeginTicks = owner.ToTicks(eventData.TimeStamp);
                    break;
                case 202: // GCMarkWithType
                    if (log && _gcStartTicks != 0 && _gcEndTicks == 0)
                    {
                        Mark(owner.ToTicks(eventData.TimeStamp), Long(eventData, "HeapNum"), Long(eventData, "Type"), Long(eventData, "Bytes"));
                    }

                    break;
                case 205: // GCGlobalHeapHistory
                    if (log && _suspendTicks != 0)
                    {
                        _gen0Budget = Long(eventData, "FinalYoungestDesired");
                        _heaps = Long(eventData, "NumHeaps");
                        _mechanisms = Long(eventData, "GlobalMechanisms");
                        _pauseMode = Long(eventData, "PauseMode");
                        _memoryPressure = Long(eventData, "MemoryPressure");
                    }

                    break;
                case 204: // GCPerHeapHistory_V3: one per heap; the conditions that decided the generation
                    if (log && _suspendTicks != 0)
                    {
                        long conditions = Long(eventData, "CondemnReasons1");
                        if (conditions >= 0)
                        {
                            _condemnConditions = Math.Max(0, _condemnConditions) | conditions;
                        }
                    }

                    break;
                case 4: // GCHeapStats_V2
                    if (log && _suspendTicks != 0)
                    {
                        _sizeAfter = [.. Enumerable.Range(0, Generations).Select(g => (double)Long(eventData, string.Create(CultureInfo.InvariantCulture, $"GenerationSize{g}")))];
                        _promoted = [.. Enumerable.Range(0, Generations).Select(g => (double)Long(eventData, string.Create(CultureInfo.InvariantCulture, $"TotalPromotedSize{g}")))];
                        _pinned = Long(eventData, "PinnedObjectCount");
                        _handles = Long(eventData, "GCHandleCount");
                    }

                    break;
                case 1: // GCStart_V2
                    _gcIndex = Convert.ToInt64(Payload(eventData, "Count"), CultureInfo.InvariantCulture);
                    _gcGeneration = Convert.ToInt32(Payload(eventData, "Depth"), CultureInfo.InvariantCulture);
                    _gcReason = Convert.ToUInt32(Payload(eventData, "Reason"), CultureInfo.InvariantCulture);
                    _gcType = Convert.ToUInt32(Payload(eventData, "Type"), CultureInfo.InvariantCulture);
                    _gcInSuspension = _suspendTicks != 0;
                    _gcStartTicks = owner.ToTicks(eventData.TimeStamp);
                    if (_gcType == 1)
                    {
                        _backgroundIndex = _gcIndex;
                    }

                    break;
                case 2: // GCEnd_V1
                    if (_gcStartTicks != 0 && _gcEndTicks == 0)
                    {
                        _gcEndTicks = owner.ToTicks(eventData.TimeStamp);
                    }

                    if (Convert.ToInt64(Payload(eventData, "Count"), CultureInfo.InvariantCulture) == _backgroundIndex)
                    {
                        _backgroundIndex = -1;
                    }

                    break;
                case 3: // GCRestartEEEnd_V1
                    if (_suspendTicks != 0)
                    {
                        long end = owner.ToTicks(eventData.TimeStamp);
                        double ms = Math.Max(0, Ms(end - _suspendTicks));
                        GcPause pause = _gcInSuspension
                            ? new GcPause(_suspendTicks, _suspendUtc, owner.Seconds(_suspendTicks), ms, _gcIndex, _gcGeneration, ReasonName(_gcReason), TypeName(_gcType), _gcType != 1)
                            : _backgroundIndex >= 0
                                ? new GcPause(_suspendTicks, _suspendUtc, owner.Seconds(_suspendTicks), ms, _backgroundIndex, 2, "BackgroundGCSuspension", "background", false)
                                : new GcPause(_suspendTicks, _suspendUtc, owner.Seconds(_suspendTicks), ms, -1, -1, "NotForGC", "suspension", true);
                        owner.RecordGcPause(pause);
                        if (log)
                        {
                            owner.RecordCollection(Describe(pause, end));
                        }

                        _suspendTicks = 0;
                    }

                    break;
                default:
                    break;
            }
        }

        private void ResetDetail()
        {
            _markByHeap.Clear();
            Array.Clear(_markBytes);
            _suspendEndTicks = 0;
            _gcStartTicks = 0;
            _gcEndTicks = 0;
            _restartBeginTicks = 0;
            _heaps = -1;
            _gen0Budget = -1;
            _mechanisms = -1;
            _pauseMode = -1;
            _memoryPressure = -1;
            _sizeAfter = null;
            _promoted = null;
            _pinned = -1;
            _handles = -1;
            _condemnConditions = -1;
        }

        // A heap's mark event closes the time since its previous one (or since the collection started) for that kind.
        private void Mark(long at, long heap, long kind, long bytes)
        {
            if (kind < 0 || kind >= MarkKindNames.Count)
            {
                return;
            }

            (long last, double[] ms) = _markByHeap.TryGetValue(heap, out (long Last, double[] Ms) known) ? known : (_gcStartTicks, new double[MarkKindNames.Count]);
            ms[kind] += Math.Max(0, Ms(at - last));
            _markByHeap[heap] = (at, ms);
            _markBytes[kind] += Math.Max(0, bytes);
        }

        private CollectionRow Describe(GcPause pause, long restartEnd)
        {
            double[] markMs = new double[MarkKindNames.Count];
            double markTotal = -1;
            long lastMark = 0;
            foreach ((long last, double[] ms) in _markByHeap.Values)
            {
                for (int k = 0; k < markMs.Length; k++)
                {
                    markMs[k] = Math.Max(markMs[k], ms[k]);
                }

                markTotal = Math.Max(markTotal, Ms(last - _gcStartTicks));
                lastMark = Math.Max(lastMark, last);
            }

            double[] sizeBefore = [.. Enumerable.Repeat(-1.0, Generations)];
            bool compacted = false;
            long memoryLoad = -1;
            long threshold = -1;
            if (pause.Index >= 0)
            {
                // The runtime's own account of its last collection of each kind, when one is still this one (the events
                // arrive a little late, so a later collection may have replaced it: the row then says -1).
                GCMemoryInfo info = default;
                foreach (GCKind kind in (ReadOnlySpan<GCKind>)[GCKind.Any, GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background])
                {
                    info = GC.GetGCMemoryInfo(kind);
                    if (info.Index == pause.Index)
                    {
                        break;
                    }
                }

                if (info.Index == pause.Index)
                {
                    ReadOnlySpan<GCGenerationInfo> generations = info.GenerationInfo;
                    for (int g = 0; g < Math.Min(Generations, generations.Length); g++)
                    {
                        sizeBefore[g] = generations[g].SizeBeforeBytes;
                    }

                    compacted = info.Compacted;
                    memoryLoad = info.MemoryLoadBytes;
                    threshold = info.HighMemoryLoadThresholdBytes;
                }
            }

            // The collection's own mechanisms say whether it compacted (gc_global_mechanism_p: bit 1 = compaction) also
            // when a later collection has already replaced it in GC.GetGCMemoryInfo.
            if (_mechanisms >= 0)
            {
                compacted = (_mechanisms & CompactionMechanism) != 0;
            }

            bool marked = _markByHeap.Count > 0;
            return new CollectionRow(
                pause.Index,
                pause.Utc,
                pause.AtSeconds,
                pause.Generation,
                pause.Reason,
                pause.Type,
                _heaps,
                _gen0Budget,
                pause.DurationMs,
                _suspendEndTicks != 0 ? Math.Max(0, Ms(_suspendEndTicks - _suspendTicks)) : -1,
                marked ? markTotal : -1,
                marked && _gcEndTicks != 0 ? Math.Max(0, Ms(_gcEndTicks - lastMark)) : -1,
                _restartBeginTicks != 0 ? Math.Max(0, Ms(restartEnd - _restartBeginTicks)) : -1,
                marked ? markMs : [],
                marked ? [.. _markBytes] : [],
                sizeBefore,
                _sizeAfter ?? [],
                _promoted ?? [],
                _pinned,
                _handles,
                compacted,
                _mechanisms,
                _pauseMode,
                _memoryPressure,
                memoryLoad,
                threshold,
                _condemnConditions);
        }

        private static long Long(EventWrittenEventArgs e, string name)
        {
            int index = e.PayloadNames?.IndexOf(name) ?? -1;
            if (index < 0 || e.Payload is not { } payload || index >= payload.Count || payload[index] is not IConvertible value)
            {
                return -1;
            }

            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }

        private static object? Payload(EventWrittenEventArgs e, string name)
        {
            int index = e.PayloadNames?.IndexOf(name) ?? -1;
            return index >= 0 && e.Payload is { } payload && index < payload.Count ? payload[index] : 0;
        }

        private static string ReasonName(uint reason) => reason switch
        {
            0 => "AllocSmall",
            1 => "Induced",
            2 => "LowMemory",
            3 => "Empty",
            4 => "AllocLarge",
            5 => "OutOfSpaceSOH",
            6 => "OutOfSpaceLOH",
            7 => "InducedNotForced",
            8 => "Internal",
            9 => "InducedLowMemory",
            10 => "InducedCompacting",
            11 => "LowMemoryHost",
            12 => "PMFullGC",
            13 => "LowMemoryHostBlocking",
            _ => reason.ToString(CultureInfo.InvariantCulture),
        };

        private static string TypeName(uint type) => type switch
        {
            0 => "blocking",
            1 => "background",
            2 => "foreground",
            _ => type.ToString(CultureInfo.InvariantCulture),
        };
    }

    private long ToTicks(DateTime timestamp) =>
        _startTicks + Ticks((timestamp.ToUniversalTime() - _startUtc.UtcDateTime).TotalMilliseconds);

    /// <summary>
    /// One pause: overlapping latenesses of the two sleepers and collection pauses, joined. <see cref="Kind"/> says
    /// what it was: <c>gc</c> (a blocking collection's suspension covers it), <c>process</c> (the dedicated thread was
    /// late too, with no collection that explains it: the process or the machine did not run) or <c>thread_pool</c>
    /// (only the thread-pool timer was late).
    /// </summary>
    public sealed record Pause
    {
        public long StartTicks { get; init; }

        public long EndTicks { get; init; }

        public double AtSeconds { get; init; }

        public DateTime Utc { get; init; }

        public double DedicatedLatenessMs { get; init; }

        public double ThreadPoolLatenessMs { get; init; }

        public double GcPauseMs { get; init; }

        public int GcGeneration { get; init; } = -1;

        public string? GcReason { get; init; }

        public bool GcBlocking { get; init; }

        public double DurationMs => Math.Max(GcPauseMs, Math.Max(DedicatedLatenessMs, ThreadPoolLatenessMs));

        public string Kind => GcPauseMs > 0 && GcBlocking && GcPauseMs >= 0.5 * DurationMs
            ? "gc"
            : DedicatedLatenessMs > 0 || GcPauseMs > 0 ? "process" : "thread_pool";

        internal Pause Join(Pause other) => new()
        {
            StartTicks = Math.Min(StartTicks, other.StartTicks),
            EndTicks = Math.Max(EndTicks, other.EndTicks),
            DedicatedLatenessMs = Math.Max(DedicatedLatenessMs, other.DedicatedLatenessMs),
            ThreadPoolLatenessMs = Math.Max(ThreadPoolLatenessMs, other.ThreadPoolLatenessMs),
            GcPauseMs = Math.Max(GcPauseMs, other.GcPauseMs),
            GcGeneration = other.GcPauseMs > GcPauseMs ? other.GcGeneration : GcGeneration,
            GcReason = other.GcPauseMs > GcPauseMs ? other.GcReason : GcReason,
            GcBlocking = other.GcPauseMs > GcPauseMs ? other.GcBlocking : GcBlocking,
        };
    }
}

/// <summary>Settings of a <see cref="RuntimeMonitor"/>.</summary>
public sealed record RuntimeMonitorOptions
{
    /// <summary>How long each of the two sleepers sleeps (ms).</summary>
    public int DetectorIntervalMs { get; init; } = 50;

    /// <summary>Latenesses and collection pauses at or above this (ms) are kept one by one and make a pause.</summary>
    public int PauseThresholdMs { get; init; } = 100;

    /// <summary>One timeline row per this many seconds (each the largest one-second sample in it).</summary>
    public int TimelineIntervalSeconds { get; init; } = 10;

    /// <summary>
    /// What the node's instrument dump keeps (<see cref="CollectionLogMax"/>): a node's whole load run and about an hour of
    /// the search process's collections.
    /// </summary>
    public const int DumpCollectionLogMax = 20_000;

    /// <summary>
    /// Most suspensions kept as rows of the collection log (the first ones; the rest are counted). 0, the default: no log,
    /// and the report has no <c>collectionLog</c> (the load generator's report stays as it was).
    /// </summary>
    public int CollectionLogMax { get; init; }
}
