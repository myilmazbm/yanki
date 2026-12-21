using System.Diagnostics;

namespace Yanki.WsLoad;

/// <summary>A latency distribution in milliseconds (NaN when empty).</summary>
internal sealed record Dist(long Count, double P50, double P99, double P999, double Max)
{
    public static readonly Dist Empty = new(0, double.NaN, double.NaN, double.NaN, double.NaN);

    public static Dist Of(Histogram histogram) =>
        new(histogram.Count, histogram.PercentileMs(50), histogram.PercentileMs(99), histogram.PercentileMs(99.9), histogram.MaxMs);
}

/// <summary>One send stream's numbers over the steady state.</summary>
internal sealed record StreamSummary
{
    public required string Name { get; init; }

    public double TargetRate { get; init; }

    public double AchievedRate { get; init; }

    public long Scheduled { get; init; }

    public long Sent { get; init; }

    public long Acked { get; init; }

    public long RateLimited { get; init; }

    public long Errors { get; init; }

    public long Timeouts { get; init; }

    public long SkippedDisconnected { get; init; }

    public Dist Ack { get; init; } = Dist.Empty;

    public Dist LiveDelivery { get; init; } = Dist.Empty;

    public Dist SlowestRecipient { get; init; } = Dist.Empty;

    /// <summary>Acks at or above <see cref="SlowAcks.LimitMs"/>, warm-up included: how many, and the kept ones by intended time.</summary>
    public long SlowAckCount { get; init; }

    public IReadOnlyList<(DateTime IntendedUtc, double Ms)> SlowAcks { get; init; } = [];
}

/// <summary>
/// Every number of a run, taken once at its end: what the report writes and what <see cref="LoadReport.Evaluate"/>
/// judges. Plain values only, so the judgement is testable without a run.
/// </summary>
internal sealed record RunSummary
{
    public string RunId { get; init; } = string.Empty;

    public DateTime StartedUtc { get; init; }

    public DateTime TrafficStartUtc { get; init; }

    public double SteadySeconds { get; init; }

    /// <summary>Steady-window sends without an answer in 15 s (m5-measure-load): stream, intended moment, metadata sequence, connection gone.</summary>
    public IReadOnlyList<(string Stream, DateTime IntendedUtc, long Sequence, bool ConnectionGone)> TimedOutSends { get; init; } = [];

    /// <summary>M5: the call load (null without <c>--call-rate</c>).</summary>
    public CallTraffic? Calls { get; init; }

    public int Users { get; init; }

    public int EverWelcomed { get; init; }

    public int Synced { get; init; }

    public int ConnectionsMinSteady { get; init; }

    public int ConnectionsMaxSteady { get; init; }

    public double ConnectionsAvgSteady { get; init; }

    public long ConnectFailures { get; init; }

    public long HelloFailures { get; init; }

    public long AuthFailures { get; init; }

    /// <summary>Clients never welcomed, by the cause of their last attempt (report <c>connections.neverWelcomedBy</c>).</summary>
    public IReadOnlyDictionary<string, long> NeverWelcomedBy { get; init; } = new Dictionary<string, long>();

    public long Evicted { get; init; }

    public long UncontrolledCloses { get; init; }

    public long ServerReconnects { get; init; }

    public long PortExhaustionErrors { get; init; }

    public Dist SchedulerLag { get; init; } = Dist.Empty;

    /// <summary>The largest scheduler lag (ms) of each second of the steady window, counted from its start (lead decision 2 of 2026-11-30).</summary>
    public double[] SchedulerLagPerSecond { get; init; } = [];

    /// <summary>The process's runtime monitor, written into the report as <c>runtime</c>.</summary>
    public Yanki.Core.Diagnostics.RuntimeMonitor? Runtime { get; init; }

    public double CpuPercentOfAllotted { get; init; }

    public int AllottedCores { get; init; }

    public bool HighResolutionTimer { get; init; }

    public StreamSummary? Fanout { get; init; }

    public StreamSummary? Chat { get; init; }

    /// <summary>The rev scenario's reaction stream (sustained toggles and the burst's adds).</summary>
    public StreamSummary? Reaction { get; init; }

    public StreamSummary? Edit { get; init; }

    /// <summary>M4 file messages in the fan-out channel (their own flow; no limit of their own, docs/load-tools.md).</summary>
    public StreamSummary? FileFanout { get; init; }

    /// <summary>M4 file messages in the chats.</summary>
    public StreamSummary? FileChat { get; init; }

    /// <summary>M4 upload phase: the messages that bind the uploads (target rate 0: as many as the uploads finish).</summary>
    public StreamSummary? Upload { get; init; }

    /// <summary>M4 file traffic and the base streams cut by the upload phase; null without file traffic.</summary>
    public FileSummary? Files { get; init; }

    /// <summary>The rev scenario's phases, changes and <c>/changes</c> reads; null without rev traffic.</summary>
    public RevMetrics? Rev { get; init; }

    /// <summary>The fan-out and chat streams' targets (the per-phase checks need them).</summary>
    public bool HasRev => Rev is not null;

    public long[] FirstArrivals { get; init; } = new long[DeliveryPaths.Count];

    /// <summary>First arrivals by path of the messages intended in the steady window (summed over recipients).</summary>
    public long[] SteadyFirstArrivals { get; init; } = new long[DeliveryPaths.Count];

    public long[] Duplicates { get; init; } = new long[DeliveryPaths.Count];

    public long[] WsDuplicates { get; init; } = new long[DeliveryPaths.Count];

    /// <summary>The repeats the protocol allows (<see cref="RunMetrics.ReplayBoundRepeats"/>): reported, never a failed check.</summary>
    public long[] ReplayBoundRepeats { get; init; } = new long[DeliveryPaths.Count];

    /// <summary>
    /// Rev scenario with a wave: the wire duplicates by path that arrived inside the wave phase (a reconnect's replay
    /// overlapping live, as M2's chaos record allows inside its intervals); null otherwise. Outside it they still fail.
    /// </summary>
    public long[]? WsDuplicatesInWave { get; init; }

    /// <summary>Send→ack in the wave's minute: [fan-out, chat][not aborted, aborted]; null without a wave.</summary>
    public Histogram[][]? WaveSplit { get; init; }

    public Dist[] DeliveryByPath { get; init; } = [.. Enumerable.Repeat(Dist.Empty, DeliveryPaths.Count)];

    public long IdMismatches { get; init; }

    public long ResyncFull { get; init; }

    public long ResyncScoped { get; init; }

    public long ResyncConversations { get; init; }

    public long WsRateLimited { get; init; }

    public long HttpRateLimited { get; init; }

    /// <summary>
    /// Rev scenario with a burst: the WS <c>RATE_LIMITED</c> answers (part of <see cref="WsRateLimited"/>) whose request
    /// was intended in the burst phase, by stream kind (index <see cref="StreamKind"/>); null without a burst.
    /// </summary>
    public long[]? WsRateLimitedInBurst { get; init; }

    public IReadOnlyDictionary<string, long> ErrorCodes { get; init; } = new Dictionary<string, long>();

    public long HttpFillRequests { get; init; }

    public long HttpFillErrors { get; init; }

    public long HttpFillTruncated { get; init; }

    public Dist InitialSync { get; init; } = Dist.Empty;

    public bool HasHttp { get; init; }

    public double HttpTargetRate { get; init; }

    public double HttpAchievedRate { get; init; }

    public long HttpScheduled { get; init; }

    public long HttpOk { get; init; }

    public long HttpErrors { get; init; }

    public IReadOnlyDictionary<int, long> HttpStatuses { get; init; } = new Dictionary<int, long>();

    public Dist HttpHistory { get; init; } = Dist.Empty;

    public Dist HttpSync { get; init; } = Dist.Empty;

    public Dist HttpSyncTopDecile { get; init; } = Dist.Empty;

    public int HttpSyncTopDecileFrom { get; init; }

    public bool HasWave { get; init; }

    public long ReconnectEvents { get; init; }

    public long ReconnectPendingAtEnd { get; init; }

    public long ReconnectsWithResume { get; init; }

    public long RecoverySyncFailures { get; init; }

    public long CatchUpRetried { get; init; }

    public Dist ReconnectWelcome { get; init; } = Dist.Empty;

    public Dist ReconnectReplay { get; init; } = Dist.Empty;

    public Dist ReconnectSync { get; init; } = Dist.Empty;

    /// <summary>M5 (<c>--calls</c>): kill → the calls are known.</summary>
    public Dist ReconnectCalls { get; init; } = Dist.Empty;

    /// <summary>M5 (<c>--calls http</c>): calls reads that did not return 200.</summary>
    public long CallsReadFailures { get; init; }

    public Transport? Ports { get; init; }

    public static RunSummary From(
        LoadOptions options,
        RunMetrics metrics,
        Transport transport,
        IReadOnlyList<VirtualClient> clients,
        ConnectionSampler connections,
        double cpuPercent,
        int cores,
        bool highResolution,
        Guid fanoutConversation)
    {
        double steady = Math.Max(0, (metrics.SteadyEnd - metrics.SteadyStart) / (double)Stopwatch.Frequency);
        (Dist topDecile, int topFrom) = TopDecile(metrics, clients);
        return new RunSummary
        {
            RunId = metrics.RunId,
            StartedUtc = metrics.StartedUtc,
            TrafficStartUtc = metrics.TrafficStartUtc,
            SteadySeconds = steady,
            TimedOutSends = [.. metrics.TimedOutSends.Select(x => (x.Stream.ToString().ToLowerInvariant(), metrics.ToUtc(x.Intended), x.Sequence, x.ConnectionGone)).OrderBy(static x => x.Item2)],
            Users = clients.Count,
            EverWelcomed = clients.Count(c => c.EverWelcomed),
            Synced = clients.Count(c => c.Synced),
            ConnectionsMinSteady = connections.Samples == 0 ? 0 : connections.Min,
            ConnectionsMaxSteady = connections.Max,
            ConnectionsAvgSteady = connections.Average,
            ConnectFailures = Interlocked.Read(ref metrics.ConnectFailures),
            HelloFailures = Interlocked.Read(ref metrics.HelloFailures),
            AuthFailures = Interlocked.Read(ref metrics.AuthFailures),
            NeverWelcomedBy = clients
                .Where(static c => !c.EverWelcomed)
                .GroupBy(static c => c.NeverWelcomedCause)
                .ToDictionary(static g => NeverWelcomedKey(g.Key), static g => (long)g.Count()),
            Evicted = Interlocked.Read(ref metrics.Evicted),
            UncontrolledCloses = Interlocked.Read(ref metrics.UncontrolledCloses),
            ServerReconnects = Interlocked.Read(ref metrics.ServerReconnects),
            PortExhaustionErrors = transport.PortExhaustionErrors,
            SchedulerLag = Dist.Of(metrics.SchedulerLag),
            SchedulerLagPerSecond = metrics.LagTimeline?.LargestPerSecond(metrics.SteadyStart, metrics.SteadyEnd) ?? [],
            Runtime = metrics.Runtime,
            CpuPercentOfAllotted = cpuPercent,
            AllottedCores = cores,
            HighResolutionTimer = highResolution,
            Fanout = options.HasFanout ? Stream(metrics, StreamKind.Fanout, "fanout", options.FanoutRate, steady, metrics.Registry.Where(p => p.Key.Conversation == fanoutConversation).Select(p => p.Value), isFanout: true) : null,
            Chat = options.HasChat ? Stream(metrics, StreamKind.Chat, "chat", options.ChatRate, steady, [], isFanout: false) : null,
            Reaction = options.HasRev ? Stream(metrics, StreamKind.Reaction, "reaction", options.ReactionRate, steady, [], isFanout: false) : null,
            Edit = options.HasRev ? Stream(metrics, StreamKind.Edit, "edit", options.EditRate, steady, [], isFanout: false) : null,
            Rev = options.HasRev ? metrics.Rev : null,
            FileFanout = options.HasFiles ? Stream(metrics, StreamKind.FileFanout, "fileFanout", options.FileRate * FileTraffic.FanoutShare(options), steady, [], isFanout: false, offered: true) : null,
            FileChat = options.HasFiles ? Stream(metrics, StreamKind.FileChat, "fileChat", options.FileRate * (1 - FileTraffic.FanoutShare(options)), steady, [], isFanout: false, offered: true) : null,
            Upload = options.HasUploads ? Stream(metrics, StreamKind.Upload, "upload", 0, steady, [], isFanout: false) : null,
            Files = metrics.Files is { } files ? FileSummary.From(files, metrics) : null,
            WaveSplit = options.ReconnectAt is not null ? metrics.WaveSplit : null,
            FirstArrivals = [.. metrics.FirstArrivals],
            SteadyFirstArrivals = SteadyPaths(metrics),
            Duplicates = [.. metrics.Duplicates],
            WsDuplicates = [.. metrics.WsDuplicates],
            ReplayBoundRepeats = [.. metrics.ReplayBoundRepeats],
            WsDuplicatesInWave = options.HasRev && options.HasWave ? InWindow(metrics.WireDuplicates, metrics.Rev.WaveFromTicks, metrics.Rev.WaveToTicks) : null,
            DeliveryByPath = [.. metrics.DeliveryByPath.Select(Dist.Of)],
            IdMismatches = Interlocked.Read(ref metrics.IdMismatches),
            ResyncFull = Interlocked.Read(ref metrics.ResyncFull),
            ResyncScoped = Interlocked.Read(ref metrics.ResyncScoped),
            ResyncConversations = Interlocked.Read(ref metrics.ResyncConversations),
            WsRateLimited = Interlocked.Read(ref metrics.WsRateLimited),
            HttpRateLimited = Interlocked.Read(ref metrics.HttpRateLimited),
            WsRateLimitedInBurst = options.HasRev && options.ReactBurstAt is not null ? [.. Enumerable.Range(0, metrics.Rev.BurstRateLimited.Length).Select(i => Interlocked.Read(ref metrics.Rev.BurstRateLimited[i]))] : null,
            ErrorCodes = new Dictionary<string, long>(metrics.ErrorCodes),
            HttpFillRequests = Interlocked.Read(ref metrics.HttpFillRequests),
            HttpFillErrors = Interlocked.Read(ref metrics.HttpFillErrors),
            HttpFillTruncated = Interlocked.Read(ref metrics.HttpFillTruncated),
            InitialSync = Dist.Of(metrics.InitialSync),
            HasHttp = options.HasHttp,
            HttpTargetRate = options.HttpRate,
            HttpAchievedRate = steady > 0 ? Interlocked.Read(ref metrics.HttpOk) / steady : 0,
            HttpScheduled = Interlocked.Read(ref metrics.HttpScheduled),
            HttpOk = Interlocked.Read(ref metrics.HttpOk),
            HttpErrors = Interlocked.Read(ref metrics.HttpErrors),
            HttpStatuses = new Dictionary<int, long>(metrics.HttpStatuses),
            HttpHistory = Dist.Of(metrics.HttpHistory),
            HttpSync = Dist.Of(metrics.HttpSync),
            HttpSyncTopDecile = topDecile,
            HttpSyncTopDecileFrom = topFrom,
            HasWave = options.HasWave,
            ReconnectEvents = Interlocked.Read(ref metrics.ReconnectEvents),
            ReconnectPendingAtEnd = clients.Count(c => c.ReconnectPending),
            ReconnectsWithResume = Interlocked.Read(ref metrics.ReconnectsWithResume),
            RecoverySyncFailures = Interlocked.Read(ref metrics.RecoverySyncFailures),
            CatchUpRetried = Interlocked.Read(ref metrics.CatchUpRetried),
            ReconnectWelcome = Dist.Of(metrics.ReconnectWelcome),
            ReconnectReplay = Dist.Of(metrics.ReconnectReplay),
            ReconnectSync = Dist.Of(metrics.ReconnectSync),
            ReconnectCalls = Dist.Of(metrics.ReconnectCalls),
            CallsReadFailures = Interlocked.Read(ref metrics.CallsReadFailures),
            Ports = transport,
        };
    }

    private static StreamSummary Stream(
        RunMetrics metrics,
        StreamKind kind,
        string name,
        double target,
        double steadySeconds,
        IEnumerable<MessageRecord> records,
        bool isFanout,
        bool offered = false)
    {
        StreamMetrics s = metrics.Streams[(int)kind];
        var slowest = new Histogram();
        if (isFanout)
        {
            // Per message, the slowest live recipient: fan-out is only as fast as its last recipient.
            foreach (MessageRecord record in records)
            {
                if (record.Steady && record.MaxLiveLatency >= 0)
                {
                    slowest.RecordTicks(record.MaxLiveLatency);
                }
            }
        }

        long acked = Interlocked.Read(ref s.Acked);

        // A file message that failed was still offered: its failure is the product's (a check), the rate is the load's.
        long counted = offered ? acked + Interlocked.Read(ref s.Errors) + Interlocked.Read(ref s.Timeouts) + Interlocked.Read(ref s.RateLimited) : acked;
        return new StreamSummary
        {
            Name = name,
            TargetRate = target,
            AchievedRate = steadySeconds > 0 ? counted / steadySeconds : 0,
            Scheduled = Interlocked.Read(ref s.Scheduled),
            Sent = Interlocked.Read(ref s.Sent),
            Acked = acked,
            RateLimited = Interlocked.Read(ref s.RateLimited),
            Errors = Interlocked.Read(ref s.Errors),
            Timeouts = Interlocked.Read(ref s.Timeouts),
            SkippedDisconnected = Interlocked.Read(ref s.SkippedDisconnected),
            Ack = Dist.Of(s.AckLatency),
            LiveDelivery = Dist.Of(s.LiveDelivery),
            SlowestRecipient = isFanout ? Dist.Of(slowest) : Dist.Empty,
            SlowAckCount = s.SlowAcks.Count,
            SlowAcks = [.. s.SlowAcks.Snapshot().Select(e => (metrics.ToUtc(e.Intended), e.LatencyTicks * 1000.0 / Stopwatch.Frequency))],
        };
    }

    /// <summary>Per path, the timeline's counts in the buckets that lie inside [<paramref name="from"/>, <paramref name="to"/>).</summary>
    private static long[] InWindow(ArrivalTimeline timeline, long from, long to)
    {
        var counts = new long[DeliveryPaths.Count];
        long bucket = Stopwatch.Frequency * ArrivalTimeline.BucketMs / 1000;
        for (int p = 0; p < DeliveryPaths.Count; p++)
        {
            long[] series = timeline.Counts[p];
            for (int b = 0; b < series.Length; b++)
            {
                long start = timeline.Origin + (b * bucket);
                if (start >= from && start + bucket <= to)
                {
                    counts[p] += Interlocked.Read(ref series[b]);
                }
            }
        }

        return counts;
    }

    private static long[] SteadyPaths(RunMetrics metrics)
    {
        var paths = new long[DeliveryPaths.Count];
        foreach (MessageRecord record in metrics.Registry.Values)
        {
            if (!record.Steady)
            {
                continue;
            }

            for (int p = 0; p < DeliveryPaths.Count; p++)
            {
                paths[p] += Interlocked.Read(ref record.Paths[p]);
            }
        }

        return paths;
    }

    /// <summary><c>/sync</c> latency of the users whose membership count is in the top decile (plan §1.3 item 5).</summary>
    /// <summary>The report key of a cause (the chaos verdict reads these names).</summary>
    internal static string NeverWelcomedKey(VirtualClient.NotWelcomedCause cause) => cause switch
    {
        VirtualClient.NotWelcomedCause.Connect => "connect",
        VirtualClient.NotWelcomedCause.HelloRefused => "helloRefused",
        VirtualClient.NotWelcomedCause.HelloUnanswered => "helloUnanswered",
        VirtualClient.NotWelcomedCause.HelloClosed => "helloClosed",
        VirtualClient.NotWelcomedCause.Auth => "auth",
        _ => "noAttempt",
    };

    private static (Dist, int) TopDecile(RunMetrics metrics, IReadOnlyList<VirtualClient> clients)
    {
        (long Ticks, int Memberships)[] samples = [.. metrics.SyncSamples];
        if (samples.Length == 0)
        {
            return (Dist.Empty, 0);
        }

        int[] counts = [.. clients.Where(c => c.Synced).Select(c => c.Memberships).Order()];
        if (counts.Length == 0)
        {
            return (Dist.Empty, 0);
        }

        int from = counts[(int)((counts.Length - 1) * 0.9)];
        var histogram = new Histogram();
        foreach ((long ticks, int memberships) in samples)
        {
            if (memberships >= from)
            {
                histogram.RecordTicks(ticks);
            }
        }

        return (Dist.Of(histogram), from);
    }
}

/// <summary>M4 file traffic of a run, as plain values (what the report writes and <see cref="LoadReport.Evaluate"/> judges).</summary>
internal sealed record FileSummary
{
    public bool HasPhase { get; init; }

    public int Concurrency { get; init; }

    /// <summary>Each slot's pace on the wire (bytes per second).</summary>
    public double SlotBytesPerSecond { get; init; }

    public long UploadBytes { get; init; }

    public DateTime NominalFromUtc { get; init; }

    public DateTime NominalToUtc { get; init; }

    /// <summary>End of the window the base streams are cut by (nominal end + one upload's time + 5 s).</summary>
    public DateTime PhaseToUtc { get; init; }

    public double NominalSeconds { get; init; }

    public double PhaseSeconds { get; init; }

    public long UploadsStarted { get; init; }

    public long UploadsBound { get; init; }

    public long UploadsFailed { get; init; }

    public long UploadsBoundAfterWindow { get; init; }

    public long PartsSent { get; init; }

    public long PartsResent { get; init; }

    public long UploadBodyBytes { get; init; }

    public long FileBodyBytes { get; init; }

    public long UploadBytesInWindow { get; init; }

    /// <summary>Bytes written in the nominal window over its length: the pace really reached, all slots together.</summary>
    public double AchievedBytesPerSecond { get; init; }

    /// <summary>The fewest uploads in flight at any moment of the nominal window.</summary>
    public int MinInFlight { get; init; }

    public int[] InFlightMinPerSecond { get; init; } = [];

    public double MaxReplaceGapMs { get; init; }

    /// <summary>Bytes the slots' clocks gave up after a pause longer than <see cref="UploadSlot.MaxBehind"/> (not made up in a burst).</summary>
    public long ClockShortfallBytes { get; init; }

    public long ClockSkips { get; init; }

    /// <summary>The largest single skip of a slot's clock, in bytes.</summary>
    public long MaxClockSkipBytes { get; init; }

    /// <summary>
    /// The release clock's stalls inside the phase's window [nominalFrom, phaseTo): the time its ticks were more than
    /// 100 ms behind their earliest block (<see cref="ReleaseClock.StallsSnapshot"/>), in ms.
    /// </summary>
    public double ClockStallMs { get; init; }

    /// <summary>
    /// M3's scheduler-lag probe cut by the same window: the time the generator's sends were more than 100 ms late
    /// (<see cref="LagTimeline.StallStretches"/>), in ms; NaN when the probe has no sample in the window.
    /// </summary>
    public double SchedulerStallMs { get; init; } = double.NaN;

    /// <summary>
    /// The thread-pool probe's stalls cut by the same window: the time a probe item waited more than 100 ms for the
    /// generator's thread pool, where the upload slots run (<see cref="ThreadPoolProbe.StallsSnapshot"/>), in ms; NaN
    /// when the probe took no sample in the window (the run is then invalid: <see cref="LoadReport.DecideUploadLoad"/>).
    /// </summary>
    public double ThreadPoolStallMs { get; init; }

    /// <summary>The bound the three stall sums are held to: 0.5 % of the nominal window's length, in ms (1.5 s for five minutes).</summary>
    public double StallBoundMs { get; init; }

    /// <summary>The thread-pool probe's items' lateness (queued to ran), those queued in the phase.</summary>
    public Dist ThreadPoolLateness { get; init; } = Dist.Empty;

    /// <summary>Times a slot found no welcomed, free chat sender (one episode lasts until it found one).</summary>
    public long SenderIdleEpisodes { get; init; }

    public double SenderIdleSeconds { get; init; }

    public double MaxSenderIdleMs { get; init; }

    public Dist UploadDuration { get; init; } = Dist.Empty;

    /// <summary>Every block's release against its due time, including blocks already due when asked (a slot behind its clock).</summary>
    public Dist PacerLateness { get; init; } = Dist.Empty;

    /// <summary>The release clock's own lateness: each tick against the due time of the blocks it released, in the phase.</summary>
    public Dist ClockTickLateness { get; init; } = Dist.Empty;

    /// <summary>503 (HTTP) and UNAVAILABLE (bind) answers the generator received, by step (<see cref="FileMetrics.UnavailableSteps"/>).</summary>
    public IReadOnlyDictionary<string, long> Unavailable { get; init; } = new Dictionary<string, long>();

    public double[] UploadPaceMBps { get; init; } = [];

    public Dist FileUploadTime { get; init; } = Dist.Empty;

    public long FileMessageFailures { get; init; }

    public long FileMessagesUnfinished { get; init; }

    public IReadOnlyDictionary<string, long> Failures { get; init; } = new Dictionary<string, long>();

    /// <summary>Base streams by phase (index <see cref="FileMetrics.Outside"/>, <see cref="FileMetrics.InPhase"/>).</summary>
    public Dist[] FanoutAck { get; init; } = [Dist.Empty, Dist.Empty];

    public Dist[] ChatAck { get; init; } = [Dist.Empty, Dist.Empty];

    public Dist[] FanoutLive { get; init; } = [Dist.Empty, Dist.Empty];

    public Dist[] ChatLive { get; init; } = [Dist.Empty, Dist.Empty];

    public static FileSummary From(FileMetrics f, RunMetrics metrics)
    {
        double frequency = Stopwatch.Frequency;
        (int min, int[] perSecond) = f.HasPhase ? f.InFlight() : (0, []);
        double nominal = f.HasPhase ? (f.NominalTo - f.NominalFrom) / frequency : 0;
        double ms = 1000.0 / frequency;
        double clockStall = f.HasPhase && f.ClockStalls is { } clockStalls ? Stalls.Within(clockStalls(), f.NominalFrom, f.PhaseTo) * ms : 0;
        double poolStall = f.HasPhase && f.ThreadPoolStalls is { } poolStalls ? Stalls.Within(poolStalls(), f.NominalFrom, f.PhaseTo) * ms : 0;
        if (f.HasPhase && poolStall == 0 && (f.ThreadPoolLateness?.Count ?? 0) == 0)
        {
            // The probe queued no item in the phase and has no stretch there: it did not measure, which is not "no stall".
            poolStall = double.NaN;
        }
        double schedulerStall = double.NaN;
        if (f.HasPhase && metrics.LagTimeline is { } timeline && HasSamples(timeline, f.NominalFrom, f.PhaseTo))
        {
            schedulerStall = Stalls.Within(timeline.StallStretches(), f.NominalFrom, f.PhaseTo) * ms;
        }

        return new FileSummary
        {
            HasPhase = f.HasPhase,
            Concurrency = f.Options.UploadConcurrency,
            SlotBytesPerSecond = f.Options.UploadBytesPerSecond,
            UploadBytes = f.Options.UploadBytes,
            NominalFromUtc = f.HasPhase ? metrics.ToUtc(f.NominalFrom) : default,
            NominalToUtc = f.HasPhase ? metrics.ToUtc(f.NominalTo) : default,
            PhaseToUtc = f.HasPhase ? metrics.ToUtc(f.PhaseTo) : default,
            NominalSeconds = nominal,
            PhaseSeconds = f.HasPhase ? (f.PhaseTo - f.NominalFrom) / frequency : 0,
            UploadsStarted = Interlocked.Read(ref f.UploadsStarted),
            UploadsBound = Interlocked.Read(ref f.UploadsBound),
            UploadsFailed = Interlocked.Read(ref f.UploadsFailed),
            UploadsBoundAfterWindow = Interlocked.Read(ref f.UploadsBoundAfterWindow),
            PartsSent = Interlocked.Read(ref f.PartsSent),
            PartsResent = Interlocked.Read(ref f.PartsResent),
            UploadBodyBytes = Interlocked.Read(ref f.UploadBodyBytes),
            FileBodyBytes = Interlocked.Read(ref f.FileBodyBytes),
            UploadBytesInWindow = Interlocked.Read(ref f.UploadBytesInWindow),
            AchievedBytesPerSecond = nominal > 0 ? Interlocked.Read(ref f.UploadBytesInWindow) / nominal : 0,
            MinInFlight = min,
            InFlightMinPerSecond = perSecond,
            MaxReplaceGapMs = Interlocked.Read(ref f.MaxReplaceGapTicks) * 1000.0 / frequency,
            ClockShortfallBytes = Interlocked.Read(ref f.ClockShortfallBytes),
            ClockSkips = Interlocked.Read(ref f.ClockSkips),
            MaxClockSkipBytes = Interlocked.Read(ref f.MaxClockSkipBytes),
            ClockStallMs = clockStall,
            SchedulerStallMs = schedulerStall,
            ThreadPoolStallMs = poolStall,
            ThreadPoolLateness = f.ThreadPoolLateness is { } pool ? Dist.Of(pool) : Dist.Empty,
            StallBoundMs = nominal * 1000 * LoadReport.GeneratorStallShare,
            SenderIdleEpisodes = Interlocked.Read(ref f.SenderIdleEpisodes),
            SenderIdleSeconds = Interlocked.Read(ref f.SenderIdleTicks) / frequency,
            MaxSenderIdleMs = Interlocked.Read(ref f.MaxSenderIdleTicks) * ms,
            UploadDuration = Dist.Of(f.UploadDuration),
            PacerLateness = f.PacerLateness is { } lateness ? Dist.Of(lateness) : Dist.Empty,
            ClockTickLateness = f.ClockTickLateness is { } ticks ? Dist.Of(ticks) : Dist.Empty,
            Unavailable = new Dictionary<string, long>(f.Unavailable),
            UploadPaceMBps = [.. f.UploadPaceMBps.Order()],
            FileUploadTime = Dist.Of(f.FileUploadTime),
            FileMessageFailures = Interlocked.Read(ref f.FileMessageFailures),
            FileMessagesUnfinished = Interlocked.Read(ref f.FileMessagesUnfinished),
            Failures = new Dictionary<string, long>(f.Failures),
            FanoutAck = [Dist.Of(f.AckByPhase[0][(int)StreamKind.Fanout]), Dist.Of(f.AckByPhase[1][(int)StreamKind.Fanout])],
            ChatAck = [Dist.Of(f.AckByPhase[0][(int)StreamKind.Chat]), Dist.Of(f.AckByPhase[1][(int)StreamKind.Chat])],
            FanoutLive = [Dist.Of(f.FanoutLiveByPhase[0]), Dist.Of(f.FanoutLiveByPhase[1])],
            ChatLive = [Dist.Of(f.ChatLiveByPhase[0]), Dist.Of(f.ChatLiveByPhase[1])],
        };
    }

    /// <summary>Whether the scheduler-lag probe has a sample whose bucket starts inside [<paramref name="from"/>, <paramref name="to"/>).</summary>
    private static bool HasSamples(LagTimeline timeline, long from, long to)
    {
        long bucket = Stopwatch.Frequency * ArrivalTimeline.BucketMs / 1000;
        for (int b = 0; b < timeline.Samples.Length; b++)
        {
            long start = timeline.Origin + (b * bucket);
            if (start >= from && start < to && Volatile.Read(ref timeline.Samples[b]) > 0)
            {
                return true;
            }
        }

        return false;
    }
}