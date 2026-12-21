using System.Collections.Concurrent;
using System.Diagnostics;

namespace Yanki.WsLoad;

/// <summary>The traffic streams of a run.</summary>
internal enum StreamKind
{
    Fanout = 0,
    Chat = 1,

    /// <summary>M3 reactions on the fan-out channel (rev scenario; add and remove toggle).</summary>
    Reaction = 2,

    /// <summary>M3 edits of the fan-out channel's messages by their senders (rev scenario).</summary>
    Edit = 3,

    /// <summary>M4 file messages (a small file and its thumbnail, then the message) in the fan-out channel.</summary>
    FileFanout = 4,

    /// <summary>M4 file messages in the clients' DMs and groups.</summary>
    FileChat = 5,

    /// <summary>M4 upload phase: the message that binds each large upload (line 8's ten uploads in flight).</summary>
    Upload = 6,
}

/// <summary>Counters and histograms of one send stream (only sends intended inside the steady window count).</summary>
internal sealed class StreamMetrics
{
    public Histogram AckLatency { get; } = new();

    /// <summary>Live-path deliveries of this stream's messages (fan-out p99: every delivery).</summary>
    public Histogram LiveDelivery { get; } = new();

    /// <summary>Acknowledgements at or above the slow-ack limit, by intended time (report: when acks were slow).</summary>
    public SlowAcks SlowAcks { get; } = new();

    public long Scheduled;
    public long Sent;
    public long Acked;
    public long RateLimited;
    public long Errors;
    public long Timeouts;

    /// <summary>A scheduled send whose client was not connected at its intended time (open loop: not sent).</summary>
    public long SkippedDisconnected;
}

/// <summary>
/// The acknowledgements that took <see cref="LimitMs"/> or longer from their intended time, each as (intended time,
/// latency), the first <see cref="Capacity"/> kept and all counted. A distribution says how many sends were slow; this
/// says when, so a slow send can be put on one time line with the node's log (event 1092) and SQL's trace. Lock-free.
/// </summary>
internal sealed class SlowAcks
{
    /// <summary>Most entries kept per stream (a 0.7 s stall at 700 sends/s is ~500).</summary>
    public const int Capacity = 20_000;

    /// <summary>
    /// The limit (the record's "ten acks of 100 ms or more within one second" stall rule); the node logs an append from
    /// 150 ms (event 1092).
    /// </summary>
    public const double LimitMs = 100;

    private static readonly long LimitTicks = (long)(LimitMs * Stopwatch.Frequency / 1000);

    private readonly ConcurrentQueue<(long Intended, long LatencyTicks)> _entries = new();
    private long _count;
    private long _kept;

    public long Count => Interlocked.Read(ref _count);

    public void Add(long intended, long latencyTicks)
    {
        if (latencyTicks < LimitTicks)
        {
            return;
        }

        Interlocked.Increment(ref _count);
        if (Interlocked.Increment(ref _kept) <= Capacity)
        {
            _entries.Enqueue((intended, latencyTicks));
        }
    }

    /// <summary>The kept entries in order of intended time.</summary>
    public (long Intended, long LatencyTicks)[] Snapshot() => [.. _entries.OrderBy(e => e.Intended)];
}

/// <summary>
/// Shared state of a run: the timeline, every counter and histogram the report reads, and the message registry.
/// The steady window is decided by a message's intended time, so a slow delivery of a steady-state message is
/// counted even when it arrives after the window closed.
/// </summary>
internal sealed class RunMetrics
{
    private long _steadyStart = long.MaxValue;
    private long _steadyEnd = long.MaxValue;

    public RunMetrics(string runId, TimeSpan? span = null)
    {
        RunId = runId;
        StartedUtc = DateTime.UtcNow;
        StartedTicks = Stopwatch.GetTimestamp();
        Timeline = new ArrivalTimeline(StartedTicks, span ?? TimeSpan.FromHours(1));
        WireDuplicates = new ArrivalTimeline(StartedTicks, span ?? TimeSpan.FromHours(1));
        ReplayBoundRepeatTimeline = new ArrivalTimeline(StartedTicks, span ?? TimeSpan.FromHours(1));
        UnmovedTimeline = new ArrivalTimeline(StartedTicks, span ?? TimeSpan.FromHours(1));
    }

    /// <summary>First arrivals by path per 100 ms since the start (events file: liveness outside the kill windows).</summary>
    public ArrivalTimeline Timeline { get; }

    /// <summary>
    /// The <see cref="WsDuplicates"/> (wire duplicates: the server sent a seq twice) by path per 100 ms since the
    /// start, by arrival time (events file: the chaos verdict counts them per kill and rehome interval).
    /// </summary>
    public ArrivalTimeline WireDuplicates { get; }

    /// <summary>The <see cref="ReplayBoundRepeats"/> by path per 100 ms since the start, by arrival time (events file).</summary>
    public ArrivalTimeline ReplayBoundRepeatTimeline { get; }

    /// <summary>
    /// The <see cref="Timeline"/> without the clients that a rehome is moving (from its schedule until the recovery
    /// after the move): inside a rehome interval the liveness rule excuses only the moved clients (lead decision R3).
    /// </summary>
    public ArrivalTimeline UnmovedTimeline { get; }

    public string RunId { get; }

    public DateTime StartedUtc { get; }

    public long StartedTicks { get; }

    public long SteadyStart => Interlocked.Read(ref _steadyStart);

    public long SteadyEnd => Interlocked.Read(ref _steadyEnd);

    public DateTime TrafficStartUtc { get; set; }

    public long TrafficStartTicks { get; set; }

    public StreamMetrics[] Streams { get; } = [new(), new(), new(), new(), new(), new(), new()];

    /// <summary>M4 file traffic: file messages, the upload phase and the base streams cut by that phase; null without it.</summary>
    public FileMetrics? Files { get; set; }

    /// <summary>The rev scenario's phases, changes and <c>/changes</c> reads (docs/m3-plan.md §6).</summary>
    public RevMetrics Rev { get; } = new();

    /// <summary>
    /// The reconnect wave's minute (any run with <c>--reconnect-at</c>), for the send→ack split by sender: index 0 fan-out,
    /// 1 chat; inner index 0 senders the wave did not abort, 1 senders it aborted (diagnostic, lead 2026-12-01).
    /// </summary>
    public Histogram[][] WaveSplit { get; } = [[new(), new()], [new(), new()]];

    public long WaveSplitFrom;

    public long WaveSplitTo;

    /// <summary>Scheduler lag of every WebSocket send and HTTP request intended in the steady window.</summary>
    public Histogram SchedulerLag { get; } = new();

    /// <summary>
    /// The scheduler lag samples by intended time per 100 ms, with those above the saturation limit (events file: the
    /// chaos report shows where in the run the generator lagged; reported, not judged). Null until the runner sets it.
    /// </summary>
    public LagTimeline? LagTimeline { get; set; }

    /// <summary>The process's runtime monitor (collections, thread pool, pause detector); the report carries its state.</summary>
    public Yanki.Core.Diagnostics.RuntimeMonitor? Runtime { get; set; }

    /// <summary>Deliveries of this run's steady-state messages by path (first arrivals per recipient).</summary>
    public Histogram[] DeliveryByPath { get; } = Enumerable.Range(0, DeliveryPaths.Count).Select(_ => new Histogram()).ToArray();

    public long[] FirstArrivals { get; } = new long[DeliveryPaths.Count];

    public long[] Duplicates { get; } = new long[DeliveryPaths.Count];

    /// <summary>
    /// Duplicates by path that arrived over the WebSocket for a seq whose first arrival was not the client's own HTTP
    /// fill: the server sent the seq twice. Must be 0. The repeats the protocol allows are not here: see
    /// <see cref="ReplayBoundRepeats"/>.
    /// </summary>
    public long[] WsDuplicates { get; } = new long[DeliveryPaths.Count];

    /// <summary>
    /// Server duplicates by path that the protocol allows (docs/protocol.md "Kapı ve tampon"): the first repeat of a seq at
    /// or below the bound that the connection's own <c>ReplayComplete</c> announced for its conversation, on a live path
    /// (<see cref="ReplayRepeats"/>). Counted and reported, never a failed check.
    /// </summary>
    public long[] ReplayBoundRepeats { get; } = new long[DeliveryPaths.Count];

    public long IdMismatches;
    public long ResyncFull;
    public long ResyncScoped;
    public long ResyncConversations;
    public long ChangeEvents;
    public long WsRateLimited;
    public long HttpRateLimited;
    public long ConnectFailures;
    public long HelloFailures;
    public long AuthFailures;
    public long Evicted;
    public long UncontrolledCloses;

    /// <summary>Graceful closes of a rehome (chaos driver).</summary>
    public long Rehomes;

    /// <summary>The last rehome request of the control file this process applied (status file); 0 before any.</summary>
    public int RehomeSeq;

    /// <summary>Rehome tasks that ended in an exception (a tool fault; the chaos run is invalid, lead decision R2).</summary>
    public long RehomeFaults;
    public long ServerReconnects;
    public long HttpFillRequests;
    public long HttpFillErrors;
    public long HttpFillTruncated;

    public ConcurrentDictionary<string, long> ErrorCodes { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<(Guid Conversation, long Seq), MessageRecord> Registry { get; } = new();

    public Histogram ReconnectWelcome { get; } = new();

    public Histogram ReconnectReplay { get; } = new();

    public Histogram ReconnectSync { get; } = new();

    /// <summary>
    /// Steady-window sends that got no answer in 15 s: stream, intended tick, metadata sequence (<c>n</c>), and whether the
    /// connection it was written on was gone by then (m5-measure-load: the unacknowledged sends of m5-integration).
    /// </summary>
    public System.Collections.Concurrent.ConcurrentQueue<(StreamKind Stream, long Intended, long Sequence, bool ConnectionGone)> TimedOutSends { get; } = new();

    /// <summary>M5 (<c>--calls</c>): kill → the calls are known (the <c>GET /api/v1/calls</c> answer's last byte).</summary>
    public Histogram ReconnectCalls { get; } = new();

    /// <summary>M5 (<c>--calls http</c>): calls reads that did not return 200.</summary>
    public long CallsReadFailures;

    public long ReconnectEvents;
    public long ReconnectFailures;

    /// <summary>Reconnects whose Hello carried a resume set (each owes one <c>ReplayComplete</c>).</summary>
    public long ReconnectsWithResume;

    /// <summary>Recovery <c>/sync</c> calls (after a reconnect or <c>ResyncRequired</c>) that did not return 200.</summary>
    public long RecoverySyncFailures;

    /// <summary>
    /// HTTP 429s of a recovery <c>/sync</c> or <c>/changes</c> page (the node's catch-up admission) retried after their
    /// <c>retryAfterMs</c> inside the reconcile window: neither failures nor <see cref="HttpRateLimited"/>.
    /// </summary>
    public long CatchUpRetried;

    public Histogram InitialSync { get; } = new();

    public Histogram HttpHistory { get; } = new();

    public Histogram HttpSync { get; } = new();

    public long HttpScheduled;
    public long HttpOk;
    public long HttpErrors;

    public ConcurrentDictionary<int, long> HttpStatuses { get; } = new();

    /// <summary>Steady-state <c>/sync</c> samples (latency ticks, memberships), split by membership decile at the end.</summary>
    public ConcurrentQueue<(long Ticks, int Memberships)> SyncSamples { get; } = new();

    public void SetSteady(long start, long end)
    {
        Interlocked.Exchange(ref _steadyStart, start);
        Interlocked.Exchange(ref _steadyEnd, end);
    }

    public bool InSteady(long intended) => intended >= SteadyStart && intended < SteadyEnd;

    public DateTime ToUtc(long ticks) =>
        StartedUtc + TimeSpan.FromSeconds((ticks - StartedTicks) / (double)Stopwatch.Frequency);

    public void CountError(string code) => ErrorCodes.AddOrUpdate(code, 1, static (_, n) => n + 1);

    /// <summary>A decided server duplicate: the allowed repeat goes to <see cref="ReplayBoundRepeats"/>, every other to <see cref="WsDuplicates"/>.</summary>
    public void Repeat(int path, long at, RepeatVerdict verdict)
    {
        if (verdict == RepeatVerdict.Expected)
        {
            Interlocked.Increment(ref ReplayBoundRepeats[path]);
            ReplayBoundRepeatTimeline.Add(path, at);
        }
        else
        {
            Interlocked.Increment(ref WsDuplicates[path]);
            WireDuplicates.Add(path, at);
        }
    }
}

/// <summary>
/// Scheduler lag samples, those above a limit and the largest lag, per 100 ms bucket of the intended time (the chaos
/// verdict's rule on the generator's stops, lead decision 2 of 2026-11-30, reads the largest); and per bucket the stretch
/// in which a send of it was more than <see cref="Stalls.Above"/> late (M4 line 8's stall sum). Lock-free.
/// </summary>
internal sealed class LagTimeline(long origin, TimeSpan span, double limitMs)
{
    private readonly long _bucketTicks = Stopwatch.Frequency * ArrivalTimeline.BucketMs / 1000;
    private readonly long _limitTicks = (long)(limitMs * Stopwatch.Frequency / 1000);
    private readonly long _stallTicks = Ticks.Of(Stalls.Above);

    public long Origin { get; } = origin;

    public double LimitMs { get; } = limitMs;

    public long[] Samples { get; } = new long[Math.Max(1, (int)Math.Ceiling(span.TotalMilliseconds / ArrivalTimeline.BucketMs))];

    public long[] Over { get; } = new long[Math.Max(1, (int)Math.Ceiling(span.TotalMilliseconds / ArrivalTimeline.BucketMs))];

    /// <summary>The largest lag of each bucket, in Stopwatch ticks.</summary>
    public long[] Max { get; } = new long[Math.Max(1, (int)Math.Ceiling(span.TotalMilliseconds / ArrivalTimeline.BucketMs))];

    /// <summary>Per bucket, the earliest <c>intended + 100 ms</c> of a send more than 100 ms late (0: none).</summary>
    public long[] StallFrom { get; } = new long[Math.Max(1, (int)Math.Ceiling(span.TotalMilliseconds / ArrivalTimeline.BucketMs))];

    /// <summary>Per bucket, the latest moment a send more than 100 ms late was taken (<c>intended + lag</c>).</summary>
    public long[] StallTo { get; } = new long[Math.Max(1, (int)Math.Ceiling(span.TotalMilliseconds / ArrivalTimeline.BucketMs))];

    public void Add(long intended, long lagTicks)
    {
        long index = Math.Clamp((intended - Origin) / _bucketTicks, 0, Samples.Length - 1);
        Interlocked.Increment(ref Samples[index]);
        if (lagTicks > _limitTicks)
        {
            Interlocked.Increment(ref Over[index]);
        }

        if (lagTicks > _stallTicks)
        {
            long from = intended + _stallTicks;
            long seenFrom = Volatile.Read(ref StallFrom[index]);
            while (seenFrom == 0 || from < seenFrom)
            {
                long previous = Interlocked.CompareExchange(ref StallFrom[index], from, seenFrom);
                if (previous == seenFrom)
                {
                    break;
                }

                seenFrom = previous;
            }

            long to = intended + lagTicks;
            long seenTo = Volatile.Read(ref StallTo[index]);
            while (to > seenTo)
            {
                long previous = Interlocked.CompareExchange(ref StallTo[index], to, seenTo);
                if (previous == seenTo)
                {
                    break;
                }

                seenTo = previous;
            }
        }

        long seen = Volatile.Read(ref Max[index]);
        while (lagTicks > seen)
        {
            long previous = Interlocked.CompareExchange(ref Max[index], lagTicks, seen);
            if (previous == seen)
            {
                break;
            }

            seen = previous;
        }
    }

    /// <summary>
    /// The stretches in which the generator's sends were more than <see cref="Stalls.Above"/> late: per bucket, from the
    /// earliest such send's <c>intended + 100 ms</c> to the latest such send's write (one stall of 150 ms gives about
    /// 50 ms; the report cuts them by a window with <see cref="Stalls.Within"/>).
    /// </summary>
    public IEnumerable<(long From, long To)> StallStretches()
    {
        for (int b = 0; b < StallTo.Length; b++)
        {
            long to = Volatile.Read(ref StallTo[b]);
            long from = Volatile.Read(ref StallFrom[b]);
            if (to != 0 && from != 0 && to > from)
            {
                yield return (from, to);
            }
        }
    }

    /// <summary>
    /// The largest lag (ms) of each whole second of intended time in [<paramref name="from"/>, <paramref name="to"/>),
    /// counted from <paramref name="from"/>: second k covers the buckets that start in it.
    /// </summary>
    public double[] LargestPerSecond(long from, long to)
    {
        if (to <= from || from <= 0 || to == long.MaxValue)
        {
            return [];
        }

        long second = Stopwatch.Frequency;
        var result = new double[(int)Math.Ceiling((to - from) / (double)second)];
        for (int b = 0; b < Max.Length; b++)
        {
            long start = Origin + (b * _bucketTicks);
            if (start < from || start >= to)
            {
                continue;
            }

            int k = (int)((start - from) / second);
            result[k] = Math.Max(result[k], Volatile.Read(ref Max[b]) * 1000.0 / Stopwatch.Frequency);
        }

        return result;
    }
}

/// <summary>
/// First arrivals of every message (this run's and others) by delivery path in 100 ms buckets from the run's start;
/// arrivals past the planned span land in the last bucket. Lock-free.
/// </summary>
internal sealed class ArrivalTimeline
{
    public const int BucketMs = 100;

    private readonly long _bucketTicks = Stopwatch.Frequency * BucketMs / 1000;

    public ArrivalTimeline(long origin, TimeSpan span)
    {
        Origin = origin;
        int buckets = Math.Max(1, (int)Math.Ceiling(span.TotalMilliseconds / BucketMs));
        Counts = [.. Enumerable.Range(0, DeliveryPaths.Count).Select(_ => new long[buckets])];
    }

    /// <summary>Stopwatch ticks of bucket 0's start.</summary>
    public long Origin { get; }

    /// <summary>Per path, the first arrivals per bucket.</summary>
    public long[][] Counts { get; }

    public void Add(int path, long now)
    {
        long[] counts = Counts[path];
        long index = (now - Origin) / _bucketTicks;
        Interlocked.Increment(ref counts[Math.Clamp(index, 0, counts.Length - 1)]);
    }
}
