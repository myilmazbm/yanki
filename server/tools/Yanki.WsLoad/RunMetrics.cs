using System.Collections.Concurrent;
using System.Diagnostics;

namespace Yanki.WsLoad;

/// <summary>The traffic streams of a run.</summary>
internal enum StreamKind
{
    Fanout = 0,
    Chat = 1,
}

/// <summary>Counters and histograms of one send stream (only sends intended inside the steady window count).</summary>
internal sealed class StreamMetrics
{
    public Histogram AckLatency { get; } = new();

    /// <summary>Live-path deliveries of this stream's messages (fan-out p99: every delivery).</summary>
    public Histogram LiveDelivery { get; } = new();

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
/// Shared state of a run: the timeline, every counter and histogram the report reads, and the message registry.
/// The steady window is decided by a message's intended time, so a slow delivery of a steady-state message is
/// counted even when it arrives after the window closed.
/// </summary>
internal sealed class RunMetrics
{
    private long _steadyStart = long.MaxValue;
    private long _steadyEnd = long.MaxValue;

    public RunMetrics(string runId)
    {
        RunId = runId;
        StartedUtc = DateTime.UtcNow;
        StartedTicks = Stopwatch.GetTimestamp();
    }

    public string RunId { get; }

    public DateTime StartedUtc { get; }

    public long StartedTicks { get; }

    public long SteadyStart => Interlocked.Read(ref _steadyStart);

    public long SteadyEnd => Interlocked.Read(ref _steadyEnd);

    public DateTime TrafficStartUtc { get; set; }

    public long TrafficStartTicks { get; set; }

    public StreamMetrics[] Streams { get; } = [new(), new()];

    /// <summary>Scheduler lag of every WebSocket send and HTTP request intended in the steady window.</summary>
    public Histogram SchedulerLag { get; } = new();

    /// <summary>Deliveries of this run's steady-state messages by path (first arrivals per recipient).</summary>
    public Histogram[] DeliveryByPath { get; } = Enumerable.Range(0, DeliveryPaths.Count).Select(_ => new Histogram()).ToArray();

    public long[] FirstArrivals { get; } = new long[DeliveryPaths.Count];

    public long[] Duplicates { get; } = new long[DeliveryPaths.Count];

    /// <summary>
    /// Duplicates by path that arrived over the WebSocket for a seq whose first arrival was not the client's own HTTP
    /// fill: the server sent the seq twice (for example replay overlapping live). Must be 0.
    /// </summary>
    public long[] WsDuplicates { get; } = new long[DeliveryPaths.Count];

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
    public long ServerReconnects;
    public long HttpFillRequests;
    public long HttpFillErrors;
    public long HttpFillTruncated;

    public ConcurrentDictionary<string, long> ErrorCodes { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<(Guid Conversation, long Seq), MessageRecord> Registry { get; } = new();

    public Histogram ReconnectWelcome { get; } = new();

    public Histogram ReconnectReplay { get; } = new();

    public Histogram ReconnectSync { get; } = new();

    public long ReconnectEvents;
    public long ReconnectFailures;

    /// <summary>Reconnects whose Hello carried a resume set (each owes one <c>ReplayComplete</c>).</summary>
    public long ReconnectsWithResume;

    /// <summary>Recovery <c>/sync</c> calls (after a reconnect or <c>ResyncRequired</c>) that did not return 200.</summary>
    public long RecoverySyncFailures;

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
}
