using Yanki.Core.Diagnostics;
using Yanki.Media.LiveKit;
using Yanki.Server.CallJobs;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>How a series turns measurements into a minute row (<c>metrics_1m</c>: count, sum, min, max, p50, p95, p99).</summary>
public enum MinuteSeriesKind
{
    /// <summary>A histogram: count, sum, min, max of the values and the three percentiles.</summary>
    Distribution,

    /// <summary>A counter: <c>sum</c> is the minute's total of the added values, <c>count</c> the number of additions.</summary>
    Total,

    /// <summary>
    /// Occurrences of a histogram's measurements (the value is ignored): <c>sum</c> = <c>count</c> = the number in the
    /// minute.
    /// </summary>
    Occurrences,

    /// <summary>
    /// An up-down counter read as a level: <c>sum</c> is the level at the end of the minute, <c>min</c> and <c>max</c>
    /// its range during the minute, <c>count</c> the changes. Written every minute, also without changes.
    /// </summary>
    Level,

    /// <summary>An observable gauge or up-down counter, read once at the end of the minute: <c>sum</c> = <c>min</c> = <c>max</c> = its value.</summary>
    Gauge,

    /// <summary>An observable counter (a running total), read once at the end of the minute: <c>sum</c> is the increase since the previous minute.</summary>
    Increase,
}

/// <summary>
/// One series of <c>metrics_1m</c>: which instrument it reads, which of its measurements (an optional filter on one tag
/// from a closed set), how they are folded, and why an operator would look at it. The name carries the tag it filters
/// on, so a name is the whole identity of a row and stays within the column's 64 characters.
/// </summary>
/// <param name="Name">The row's <c>name</c>: ASCII, at most 64 characters, unique.</param>
/// <param name="Meter">The meter's name.</param>
/// <param name="Instrument">The instrument's name.</param>
/// <param name="Kind">How measurements are folded.</param>
/// <param name="Reason">What the series answers (the operator's table in docs/operations.md).</param>
/// <param name="TagKey">The tag the filter reads; null = every measurement.</param>
/// <param name="TagFilter">True for the measurements to count (receives the tag's value, null when absent).</param>
/// <param name="Scale">Multiplies each value (seconds to milliseconds: 1000).</param>
public sealed record MinuteSeries(
    string Name,
    string Meter,
    string Instrument,
    MinuteSeriesKind Kind,
    string Reason,
    string? TagKey = null,
    Func<object?, bool>? TagFilter = null,
    double Scale = 1d);

/// <summary>
/// The chosen series (T11: not every instrument times every tag). No series reads an instrument recorded once per
/// recipient or per frame written (<c>yanki.realtime.frames</c>): the listener then sees each send a handful of times,
/// never once per member of a large channel. Each is one row per node and minute, so the table
/// grows by at most <see cref="All"/>.Count rows per node per minute and the names form a closed set. No series
/// carries a user, a session, a conversation or any other id: every filter reads a tag whose values are a closed set
/// (<see cref="YankiInstruments.Tags"/>, the HTTP status code, the route template, the GC generation).
/// </summary>
public static class MinuteSeriesCatalog
{
    /// <summary>The meter of ASP.NET Core's request metrics.</summary>
    public const string AspNetCoreHostingMeter = "Microsoft.AspNetCore.Hosting";

    /// <summary>The meter of the .NET runtime's metrics.</summary>
    public const string RuntimeMeter = "System.Runtime";

    /// <summary>The longest name <c>metrics_1m.name</c> holds.</summary>
    public const int MaxNameLength = 64;

    /// <summary>Every series, in the order the operator's table lists them.</summary>
    public static IReadOnlyList<MinuteSeries> All { get; } =
    [
        // The hot paths (§1.3 item 3).
        Request("sendMessage", "Server side of send->ack: socket read to Ack queued, SQL included (p99 budget 30 ms end to end)."),
        Request("editMessage", "The same for edits (rev traffic)."),
        Request("addReaction", "The same for reactions (rev traffic)."),
        new("ws.request_errors", YankiInstruments.Meters.Realtime, YankiInstruments.Inbound.Requests, MinuteSeriesKind.Total,
            "WebSocket requests answered with an error (any code but ok).", YankiInstruments.Tags.Code, static v => !Is(v, "ok")),
        new("ws.rate_limited", YankiInstruments.Meters.Realtime, YankiInstruments.Inbound.RateLimited, MinuteSeriesKind.Total,
            "RATE_LIMITED answers: clients pushing faster than their budget."),
        new("ws.connections", YankiInstruments.Meters.Realtime, "yanki.realtime.connections", MinuteSeriesKind.Level,
            "Open WebSocket connections on the node (load balance, reconnect waves)."),
        new("ws.replay_ms", YankiInstruments.Meters.Realtime, YankiInstruments.Inbound.ReplayDuration, MinuteSeriesKind.Distribution,
            "Welcome to ReplayComplete: how long a reconnect takes to catch up."),
        new("catch_up.wait_ms", YankiInstruments.Meters.Realtime, YankiInstruments.Inbound.CatchUpWait, MinuteSeriesKind.Distribution,
            "Wait of an admitted catch-up read (resume read, /sync, /changes) for the node's catch-up admission (0 when a slot was free)."),
        new("catch_up.queued", YankiInstruments.Meters.Realtime, YankiInstruments.Inbound.CatchUpQueued, MinuteSeriesKind.Distribution,
            "Catch-up reads waiting when one starts to wait, itself included: the admission's queue in a reconnect wave."),
        FanOut("message_appended", "Fan-out of a new message to local connections (p99 budget 150 ms end to end)."),
        FanOut("message_changed", "Fan-out of an edit, reaction or delete."),
        new("delivery.frames", YankiInstruments.Meters.Realtime, YankiInstruments.Delivery.Deliveries, MinuteSeriesKind.Total,
            "Event frames queued to connections: the node's delivery volume."),
        new("delivery.queue_overflows", YankiInstruments.Meters.Realtime, YankiInstruments.Delivery.QueueOverflows, MinuteSeriesKind.Total,
            "Outbound queue overflows (should be 0; each forces a resync)."),
        new("delivery.resyncs", YankiInstruments.Meters.Realtime, YankiInstruments.Delivery.ResyncRequired, MinuteSeriesKind.Total,
            "ResyncRequired frames sent (clients forced to reload)."),
        new("delivery.gap_fills", YankiInstruments.Meters.Realtime, YankiInstruments.Delivery.GapFills, MinuteSeriesKind.Total,
            "Sequencer gaps filled from SQL (events arriving out of order)."),
        new("sql.append_wait_ms{operation=append}", YankiInstruments.Meters.Data, YankiInstruments.Data.ConnectionWait, MinuteSeriesKind.Distribution,
            "Of a send, the wait for an open SQL connection (pool pressure).", YankiInstruments.Tags.Operation, static v => Is(v, "append")),
        new("sql.statement_ms{operation=append}", YankiInstruments.Meters.Data, YankiInstruments.Data.StatementDuration, MinuteSeriesKind.Distribution,
            "Of a send, the SQL batch itself (SQL Server's share of send->ack).", YankiInstruments.Tags.Operation, static v => Is(v, "append")),
        new("session.lookup_ms", YankiInstruments.Meters.Identity, YankiInstruments.Identity.SessionLookupDuration, MinuteSeriesKind.Distribution,
            "Session lookups that missed the cache (every Hello and HTTP request may wait for one)."),
        new("session.lookup_timeouts", YankiInstruments.Meters.Identity, YankiInstruments.Identity.SessionLookupTimeouts, MinuteSeriesKind.Total,
            "Session lookups over their time limit (requests refused as unavailable)."),

        // The mesh.
        new("mesh.links", YankiInstruments.Meters.Cluster, YankiInstruments.Cluster.Links, MinuteSeriesKind.Level,
            "Established links to peer nodes (should equal the peers)."),
        new("mesh.frames_dropped", YankiInstruments.Meters.Cluster, YankiInstruments.Cluster.FramesDropped, MinuteSeriesKind.Total,
            "Mesh frames dropped by backpressure (recovered by catch-up)."),
        new("mesh.round_trip_ms", YankiInstruments.Meters.Cluster, YankiInstruments.Cluster.RoundTrip, MinuteSeriesKind.Distribution,
            "Heartbeat round trip between nodes (network health)."),
        new("mesh.clock_skew_ms", YankiInstruments.Meters.Cluster, YankiInstruments.Cluster.ClockSkew, MinuteSeriesKind.Distribution,
            "Clock difference to peers (time service health)."),

        // HTTP API (ASP.NET Core's own instrument, in seconds).
        // Only the API routes: the WebSocket's upgrade request lasts as long as the connection and would swamp the series.
        new("http.request_ms{route=/api}", AspNetCoreHostingMeter, "http.server.request.duration", MinuteSeriesKind.Distribution,
            "Every HTTP API request (sync, history, search, admin), the host's view.", "http.route",
            static v => v is string route && route.StartsWith("/api/", StringComparison.Ordinal), Scale: 1000d),
        // The hot HTTP routes, one series each (P20, the m3-ops entry): the same measurement the host records per request,
        // told apart by its route template (a closed set: the mapped routes), so nothing new is measured on a request.
        HttpRoute("/api/v1/sync", "GET /sync: a cold start, a reconnect or a periodic reconcile reads every conversation."),
        HttpRoute("/api/v1/conversations/{id}/messages", "The history page (scrolling back, gap fill, a jump to a seq)."),
        HttpRoute("/api/v1/conversations/{id}/changes", "The change page (rev catch-up after a reconnect)."),
        HttpRoute("/api/v1/search", "The search endpoint, the host's view (search.request_ms is the api node's own)."),
        new("http.5xx", AspNetCoreHostingMeter, "http.server.request.duration", MinuteSeriesKind.Occurrences,
            "HTTP answers 500-599 (unavailable SQL, bugs).", "http.response.status_code", static v => v is int code && code >= 500),

        // Search.
        new("search.request_ms", YankiInstruments.Meters.Search, YankiInstruments.Search.RequestDuration, MinuteSeriesKind.Distribution,
            "A search on the api node, authorization read and failover included (p99 budget 100 ms)."),
        new("search.failovers", YankiInstruments.Meters.Search, YankiInstruments.Search.Failovers, MinuteSeriesKind.Total,
            "Searches sent on to another search node (a search node is unwell)."),
        new("search.feed_lag_ms", YankiInstruments.Meters.Search, YankiInstruments.Search.FeedLag, MinuteSeriesKind.Distribution,
            "Commit to searchable (budget 2 s)."),
        new("search.index_documents", YankiInstruments.Meters.Search, YankiInstruments.Search.IndexDocuments, MinuteSeriesKind.Gauge,
            "Documents in the serving index of a search node."),

        // Operations.
        new("ops.client_errors", YankiInstruments.Meters.Operations, YankiInstruments.Operations.ClientErrors, MinuteSeriesKind.Total,
            "Client error reports stored (a client release gone wrong shows here first).", YankiInstruments.Tags.Result, static v => Is(v, "stored")),

        // Files (M4): what an operator acts on. A harmful or unscannable file, a check that slows (the share or the
        // scanner), an upload part's latency, a sweeper pass that stopped (the share or SQL); the rest stays in the logs.
        new("files.verdicts{outcome=harmful}", YankiInstruments.Meters.Files, YankiInstruments.Files.Verdicts, MinuteSeriesKind.Total,
            "Files the scanner found harmful (each also writes event 4301 and an audit row).", "outcome", static v => Is(v, "harmful")),
        new("files.verdicts{outcome=failed}", YankiInstruments.Meters.Files, YankiInstruments.Files.Verdicts, MinuteSeriesKind.Total,
            "Files that could not be scanned (a part mismatch, a scanner error, the deadline): never downloadable.", "outcome", static v => Is(v, "failed")),
        new("files.check_ms", YankiInstruments.Meters.Files, YankiInstruments.Files.CheckDuration, MinuteSeriesKind.Distribution,
            "One file check on a worker node: read, hash and scan (a slow share or scanner shows here)."),
        new(Yanki.Files.Scanning.FileScannerDoctorCheck.StuckCallsSeries, YankiInstruments.Meters.Files, YankiInstruments.Files.ScanStuckCalls, MinuteSeriesKind.Gauge,
            "Antimalware provider calls still running past their file's scan deadline (event 4316; yanki doctor reads this row): should be 0; it goes back to 0 when the calls return, and a restart of the service is the way out when they do not."),
        HttpRoute("/api/v1/uploads/{id}/parts/{part}", "One upload part (8 MiB): received, written, flushed and recorded before the answer."),
        new("files.upload_stalled_parts", YankiInstruments.Meters.Files, YankiInstruments.Files.StalledParts, MinuteSeriesKind.Total,
            "Part requests ended because their body brought no byte for 30 s (event 4012): mostly clients whose network went away silently; on HTTP/2 also siblings holding the connection's receive window."),
        new("files.sweep_stopped", YankiInstruments.Meters.Files, YankiInstruments.Files.SweepPasses, MinuteSeriesKind.Total,
            "Sweeper passes stopped before their end (share unavailable, SQL error, other failure; event 4070).", "result",
            static v => Is(v, "share-unavailable") || Is(v, "sql-error") || Is(v, "failed")),

        // Calls and media (P58 e, the part moved forward from M7): "calls are failing" and "the media node is away" without
        // reading a log. Placements that moved are left out: such a call goes on, and the gauge shows why it moved.
        new("media.nodes_healthy", YankiInstruments.Meters.Media, LiveKitMetrics.NodesHealthy, MinuteSeriesKind.Gauge,
            "Configured media nodes this api node's probe finds healthy: below the number configured, a media node is away (event 5301); 0, no call can start and new calls are refused (in no other series). Read once, at the minute's end: a shorter outage is only in the log. No row from a node without the api role; an api node with no media node configured always reports 0."),
        new("media.signal_connections", YankiInstruments.Meters.Media, YankiInstruments.MediaProxy.ConnectionsOpen, MinuteSeriesKind.Level,
            "Open media signalling connections through the node: about the people in calls; a sudden drop to 0 is a media node or network that went away."),
        new("media.placements{result=none}", YankiInstruments.Meters.Media, LiveKitMetrics.Placements, MinuteSeriesKind.Total,
            "Attempts to place a new call on a media node still believed healthy, or to place a running call again, that no node took (event 5306; attempts, not calls). Calls and joins refused at once because media.nodes_healthy is 0 are not counted: that gauge is the outage signal.",
            YankiInstruments.Tags.Result, static v => Is(v, "none")),
        // Only a media node that could not be reached: "upgrade" is also counted when an established socket is reset at an
        // ordinary hang-up, so an unfiltered series would show failures on a healthy day.
        new("media.proxy_failures", YankiInstruments.Meters.Media, YankiInstruments.MediaProxy.UpstreamFailures, MinuteSeriesKind.Total,
            "Signalling requests whose media node refused the connection or did not answer in time (event 5402, connect and timed_out only).",
            YankiInstruments.MediaProxy.ErrorTag,
            static v => Is(v, YankiInstruments.MediaProxy.ErrorConnect) || Is(v, YankiInstruments.MediaProxy.ErrorTimedOut)),
        new("media.webhook_refused", YankiInstruments.Meters.Media, LiveKitMetrics.WebhookRefused, MinuteSeriesKind.Total,
            "Media node events refused or not taken (wrong key or clock, unknown node name, SQL away, full queue): joins and leaves reach calls late, by the reconciliation."),
        new("calls.job_actions{action=media_gone}", YankiInstruments.Meters.CallJobs, CallJobsMetrics.Actions, MinuteSeriesKind.Total,
            "Seats ended because their media stayed gone for 45 s (event 5119): one now and then is a closed tab or a lost network, many together a media node or network fault.",
            "action", static v => Is(v, "media_gone")),
        new("calls.job_actions{action=unplaced_ended}", YankiInstruments.Meters.CallJobs, CallJobsMetrics.Actions, MinuteSeriesKind.Total,
            "Meetings whose start was cut off before they were placed (usually the Yanki node stopped at that moment), ended as failed after a minute (event 5114): should be 0. Not counted: calls refused because no media node took them, ringing calls never placed (the ring pass ends them).",
            "action", static v => Is(v, "unplaced_ended")),
        new("calls.job_passes_failed", YankiInstruments.Meters.CallJobs, CallJobsMetrics.Passes, MinuteSeriesKind.Total,
            "Passes of the call jobs (ring, reconciliation, ring announcement) that failed or ran past their budget: calls ring or hang on too long while it repeats (SQL or a media node is slow or away). One call that fails inside a pass is only in the log (events 5110 to 5112, 5116, 5120).",
            YankiInstruments.Tags.Result, static v => Is(v, "failed") || Is(v, "overrun")),

        // The process (the .NET runtime's own instruments).
        new("process.cpu_ms", RuntimeMeter, "dotnet.process.cpu.time", MinuteSeriesKind.Increase,
            "CPU time the process used in the minute (60,000 = one core busy).", Scale: 1000d),
        new("process.working_set_bytes", RuntimeMeter, "dotnet.process.memory.working_set", MinuteSeriesKind.Gauge,
            "Physical memory of the process."),
        new("gc.pause_ms", RuntimeMeter, "dotnet.gc.pause.time", MinuteSeriesKind.Increase,
            "Time the GC paused the process in the minute (latency spikes).", Scale: 1000d),
        new("gc.collections{generation=gen2}", RuntimeMeter, "dotnet.gc.collections", MinuteSeriesKind.Increase,
            "Full collections in the minute (memory pressure).", "gc.heap.generation", static v => Is(v, "gen2")),
        new("gc.allocated_bytes", RuntimeMeter, "dotnet.gc.heap.total_allocated", MinuteSeriesKind.Increase,
            "Bytes allocated in the minute (allocation rate)."),
        new("threadpool.queue_length", RuntimeMeter, "dotnet.thread_pool.queue.length", MinuteSeriesKind.Gauge,
            "Work items waiting for a thread (thread pool starvation)."),
    ];

    private static MinuteSeries Request(string type, string reason) =>
        new($"ws.request_ms{{type={type}}}", YankiInstruments.Meters.Realtime, YankiInstruments.Inbound.RequestDuration,
            MinuteSeriesKind.Distribution, reason, YankiInstruments.Tags.Type, v => Is(v, type));

    private static MinuteSeries HttpRoute(string route, string reason) =>
        new($"http.request_ms{{route={route}}}", AspNetCoreHostingMeter, "http.server.request.duration",
            MinuteSeriesKind.Distribution, reason, "http.route", v => Is(v, route), Scale: 1000d);

    private static MinuteSeries FanOut(string kind, string reason) =>
        new($"delivery.fanout_ms{{kind={kind}}}", YankiInstruments.Meters.Realtime, YankiInstruments.Delivery.FanOutDuration,
            MinuteSeriesKind.Distribution, reason, YankiInstruments.Tags.Kind, v => Is(v, kind));

    private static bool Is(object? value, string expected) => value is string text && string.Equals(text, expected, StringComparison.Ordinal);
}
