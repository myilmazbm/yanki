using System.Diagnostics;
using Yanki.Cluster;
using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// M4 line 8's tools (docs/load-tools.md "M4 eklemeleri"): the decision rules of the generator (upload phase) and of the
/// cluster driver (scans), the in-flight count, the split of file messages and the pace on the wire. A regression in any
/// of them would only show in a recorded run, where it would pass or spoil a run that took an hour.
/// </summary>
public sealed class FileTrafficTests
{
    private static readonly Thresholds Limits = new();

    [Fact]
    public void A_held_phase_passes_and_each_broken_condition_is_named_as_invalid_or_failed()
    {
        Assert.Empty(Judge(Held()).Invalid);
        Assert.All(Judge(Held()).Checks, static c => Assert.True(c.Passed, c.Name));

        // The product did not hold: a failed check, the run stays valid.
        (List<string> invalid, List<Check> checks) = Judge(Held() with { UploadsFailed = 1, UploadsStarted = 41 });
        Assert.Empty(invalid);
        Assert.False(checks.Single(static c => c.Name == "files.uploads.failed").Passed);

        // Each phase is its own check: slow only in the phase fails only the phase's check.
        Dist slow = new(1_000, 5, 31, 40, 50);
        (_, checks) = Judge(Held() with { FanoutAck = [Fast, slow] });
        Assert.False(checks.Single(static c => c.Name == "files.inUploadPhase.fanout.ack.p99Ms").Passed);
        Assert.True(checks.Single(static c => c.Name == "files.outsideUploadPhase.fanout.ack.p99Ms").Passed);

        // A phase without a sample cannot hold.
        (_, checks) = Judge(Held() with { FanoutLive = [Fast, Dist.Empty] });
        Assert.False(checks.Single(static c => c.Name == "files.inUploadPhase.fanout.liveDelivery.p99Ms").Passed);
    }

    [Fact]
    public void A_load_the_upload_phase_did_not_reach_is_invalid_only_when_the_generator_was_late()
    {
        // The node slow, the generator on time: each symptom is a failed check named for it, the run stays valid.
        foreach ((FileSummary slow, string name) in new[]
        {
            (Held() with { AchievedBytesPerSecond = 120e6, ClockShortfallBytes = 0 }, "files.upload.pace"),
            (Held() with { UploadsBoundAfterWindow = 1 }, "files.upload.boundInWindow"),
            (Held() with { MinInFlight = 9 }, "files.upload.inFlight"),
        })
        {
            (List<string> invalid, List<Check> checks) = Judge(slow);
            Assert.Empty(invalid);
            Assert.False(checks.Single(c => c.Name == name).Passed, name);
            Assert.Equal("failed: the node did not take the load (the generator was on time)", Decide(slow).Rule);
        }

        // Uploads failed and their pauses lowered the pace: failed by the uploads and by the pace, never invalid.
        FileSummary failedUploads = Held() with { UploadsStarted = 44, UploadsBound = 40, UploadsFailed = 4, AchievedBytesPerSecond = 110e6, ClockShortfallBytes = 4_000_000 };
        (List<string> afterFailures, List<Check> failedChecks) = Judge(failedUploads);
        Assert.Empty(afterFailures);
        Assert.False(failedChecks.Single(static c => c.Name == "files.uploads.failed").Passed);
        Assert.False(failedChecks.Single(static c => c.Name == "files.upload.pace").Passed);
        Assert.StartsWith("failed: 4 upload(s) failed", Decide(failedUploads).Rule, StringComparison.Ordinal);

        // The generator late, by the release clock's own lateness in the phase: invalid, with or without a symptom, and
        // no pace check is judged (a late generator gives neither a pass nor a fail).
        Dist lateClock = new(10_000, 1, 60, 80, 120);
        FileSummary late = Held() with { ClockTickLateness = lateClock, AchievedBytesPerSecond = 120e6 };
        (List<string> lateInvalid, List<Check> lateChecks) = Judge(late);
        Assert.Contains(lateInvalid, static r => r.Contains("release clock lateness", StringComparison.Ordinal));
        Assert.Contains(lateInvalid, static r => r.Contains("MB/s", StringComparison.Ordinal));
        Assert.DoesNotContain(lateChecks, static c => c.Name.StartsWith("files.upload.", StringComparison.Ordinal));
        Assert.Equal("invalid: generator late", Decide(late).Rule);
        Assert.NotEmpty(Judge(Held() with { ClockTickLateness = lateClock }).Invalid);

        // The generator late by M3's saturation rule (scheduler lag): Evaluate already says so; the symptom is invalid too.
        var saturated = new RunSummary { SchedulerLag = new Dist(10_000, 1, 8, 9, 12), Files = Held() with { AchievedBytesPerSecond = 120e6 } };
        Assert.Equal("invalid: generator late", LoadReport.DecideUploadLoad(saturated, saturated.Files, Limits).Rule);
        Assert.Empty(LoadReport.DecideUploadLoad(saturated, saturated.Files, Limits).Checks);

        // A clock that ticked on time in the phase (p99 under the limit) is not a late generator.
        Assert.Equal("held", Decide(Held() with { ClockTickLateness = new Dist(10_000, 1, 14, 30, 93) }).Rule);
    }

    [Fact]
    public void A_short_generator_stall_harms_nothing_long_ones_are_invalid_and_a_slow_node_fails_on_the_pace()
    {
        long ms = Stopwatch.Frequency / 1000;
        long t0 = Stopwatch.GetTimestamp();
        long phaseFrom = t0;
        long phaseTo = t0 + (300_000 * ms);

        // One stall of 150 ms: the clock's tick comes 150 ms after the block's due time and the slot is 150 ms behind.
        // The slot gives up the 50 ms beyond its 100 ms (a shortfall above zero), the stall sum is those 50 ms, and the
        // pace stays inside its tolerance: the run is valid and passes.
        using var clock = new ReleaseClock();
        var metrics = new FileMetrics(LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws"], TextWriter.Null)!);
        long due = t0 + (60_000 * ms);
        clock.Stalled(due, due + (150 * ms));
        var slot = new UploadSlot(0, due, 12_500_000, clock, metrics);
        _ = slot.WaitAsync(FileTraffic.BlockBytes, due + (150 * ms));
        double stallMs = Stalls.Within(clock.StallsSnapshot(), phaseFrom, phaseTo) / (double)ms;
        Assert.InRange(stallMs, 49.9, 50.1);
        Assert.InRange(metrics.ClockShortfallBytes, 620_000, 630_000);
        FileSummary shortStall = Held() with
        {
            ClockShortfallBytes = metrics.ClockShortfallBytes,
            ClockSkips = metrics.ClockSkips,
            MaxClockSkipBytes = metrics.MaxClockSkipBytes,
            ClockStallMs = stallMs,
            SchedulerStallMs = 120,
            AchievedBytesPerSecond = 125_000_000 - (metrics.ClockShortfallBytes / 300.0),
        };
        (List<string> shortInvalid, List<Check> shortChecks) = Judge(shortStall);
        Assert.Empty(shortInvalid);
        Assert.All(shortChecks, static c => Assert.True(c.Passed, c.Name));
        Assert.DoesNotContain(shortChecks, static c => c.Name.Contains("Shortfall", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("held", Decide(shortStall).Rule);

        // Stalls of the generator summing above 0.5 % of the phase with a missed pace: invalid, by the release clock's sum
        // and by M3's scheduler-lag probe alike, and no pace check is judged.
        foreach (FileSummary stalled in new[]
        {
            Held() with { ClockStallMs = 1_600, AchievedBytesPerSecond = 120e6 },
            Held() with { SchedulerStallMs = 1_600, AchievedBytesPerSecond = 120e6 },
        })
        {
            (List<string> invalid, List<Check> checks) = Judge(stalled);
            Assert.Contains(invalid, static r => r.Contains("above 100 ms sum", StringComparison.Ordinal));
            Assert.DoesNotContain(checks, static c => c.Name.StartsWith("files.upload.", StringComparison.Ordinal));
            Assert.Equal("invalid: generator late", Decide(stalled).Rule);
        }

        // The node slow, the generator on time (its stalls far under the bound): failed on the pace, valid.
        FileSummary slowNode = Held() with { ClockStallMs = 40, SchedulerStallMs = 20, ClockShortfallBytes = 900_000_000, AchievedBytesPerSecond = 100e6 };
        (List<string> slowInvalid, List<Check> slowChecks) = Judge(slowNode);
        Assert.Empty(slowInvalid);
        Assert.False(slowChecks.Single(static c => c.Name == "files.upload.pace").Passed);
        Assert.Equal("failed: the node did not take the load (the generator was on time)", Decide(slowNode).Rule);
    }

    [Fact]
    public void A_thread_pool_stalled_beyond_the_bound_is_the_generators_and_under_it_a_slow_node_fails_on_the_pace()
    {
        // The slots run on the thread pool: its stalls above the bound with a missed pace make the run invalid, by name.
        FileSummary stalledPool = Held() with { ThreadPoolStallMs = 1_600, AchievedBytesPerSecond = 120e6 };
        (List<string> invalid, List<Check> checks) = Judge(stalledPool);
        Assert.Contains(invalid, static r => r.Contains("thread pool lateness above 100 ms sums to 1600 ms", StringComparison.Ordinal));
        Assert.DoesNotContain(checks, static c => c.Name.StartsWith("files.upload.", StringComparison.Ordinal));
        Assert.Equal("invalid: generator late", Decide(stalledPool).Rule);
        Assert.Contains("thread pool", Decide(stalledPool).Generator, StringComparison.Ordinal);

        // Under the bound, the node slow: failed on the pace, valid.
        FileSummary slowNode = Held() with { ThreadPoolStallMs = 300, AchievedBytesPerSecond = 100e6 };
        (List<string> slowInvalid, List<Check> slowChecks) = Judge(slowNode);
        Assert.Empty(slowInvalid);
        Assert.False(slowChecks.Single(static c => c.Name == "files.upload.pace").Passed);
        Assert.Equal("failed: the node did not take the load (the generator was on time)", Decide(slowNode).Rule);
    }

    [Fact]
    public void The_thread_pool_probe_keeps_the_lateness_above_100_ms_as_one_stretch()
    {
        long ms = Stopwatch.Frequency / 1000;
        long now = 1_000_000 * ms;
        long delay = 300 * ms;
        int queued = 0;

        // The injected pool runs the item 300 ms after it was queued: one stretch from queued + 100 ms to the run.
        using var late = new ThreadPoolProbe(item => { queued++; now += delay; item(); }, () => now);
        long first = now;
        late.Tick();
        Assert.Equal((first + (100 * ms), first + (300 * ms)), Assert.Single(late.StallsSnapshot()));
        Assert.Equal(1, late.Lateness.Count);
        Assert.InRange(late.Lateness.MaxMs, 299.9, 300.1);

        // A pool that runs the item at once: no stretch.
        delay = 0;
        using var prompt = new ThreadPoolProbe(item => { queued++; now += delay; item(); }, () => now);
        prompt.Tick();
        prompt.Tick();
        Assert.Empty(prompt.StallsSnapshot());
        Assert.Equal(2, prompt.Lateness.Count);

        // Only one item is outstanding: a pool that has not run it is not given a second, and its wait is a stretch so far.
        Action? held = null;
        using var backlog = new ThreadPoolProbe(item => { queued++; held = item; }, () => now);
        int before = queued;
        long start = now;
        backlog.Tick();
        now += 50 * ms;
        backlog.Tick();
        Assert.Equal(before + 1, queued);
        Assert.Empty(backlog.StallsSnapshot());
        now += 450 * ms;
        Assert.Equal((start + (100 * ms), now), Assert.Single(backlog.StallsSnapshot()));
        held!();
        Assert.Equal((start + (100 * ms), start + (500 * ms)), Assert.Single(backlog.StallsSnapshot()));
    }

    [Fact]
    public void An_item_that_runs_while_the_snapshot_is_read_keeps_its_stretch()
    {
        long ms = Stopwatch.Frequency / 1000;
        long now = 1_000_000 * ms;
        Action? held = null;
        using var probe = new ThreadPoolProbe(item => held = item, () => now);
        long start = now;
        probe.Tick();
        now += 500 * ms;

        // The held item runs at the moment the snapshot has read its first source: its stretch is still in the snapshot.
        probe.AfterFirstRead = () =>
        {
            held?.Invoke();
            held = null;
        };
        IReadOnlyList<(long From, long To)> stretches = probe.StallsSnapshot();
        Assert.Equal(400 * ms, Stalls.Within(stretches, start, start + (60_000 * ms)));
    }

    [Fact]
    public void A_phase_the_thread_pool_probe_did_not_sample_is_invalid()
    {
        FileSummary unmeasured = Held() with { ThreadPoolStallMs = double.NaN };
        (List<string> invalid, List<Check> checks) = Judge(unmeasured);
        Assert.Contains(LoadReport.ThreadPoolNoSample, invalid);
        Assert.DoesNotContain(checks, static c => c.Name.StartsWith("files.upload.", StringComparison.Ordinal));
        Assert.Equal("invalid: generator not measured", Decide(unmeasured).Rule);

        // Without an upload phase nothing is asked of the probe.
        Assert.DoesNotContain(LoadReport.ThreadPoolNoSample, Judge(unmeasured with { HasPhase = false }).Invalid);
    }

    [Fact]
    public async Task The_file_traffic_starts_the_thread_pool_probe_with_the_phase()
    {
        long ms = Stopwatch.Frequency / 1000;
        LoadOptions options = LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws"], TextWriter.Null)!;
        var files = new FileMetrics(options);
        long from = Stopwatch.GetTimestamp();
        files.SetPhase(from, from + (200 * ms));
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler());
        await using var traffic = new FileTraffic(options, new RunContext(options, new RunMetrics("pool-probe"), [], invoker), files);

        // No chat sender: the slots idle; the probe's items are queued and run inside the phase's window.
        traffic.Start([], []);
        long deadline = Stopwatch.GetTimestamp() + (10_000 * ms);
        while (files.ThreadPoolLateness!.Count == 0 && Stopwatch.GetTimestamp() < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(files.ThreadPoolLateness.Count > 0, "the probe ran an item inside the phase");
    }

    [Fact]
    public void The_stall_sums_are_cut_by_the_phase_window()
    {
        long ms = Stopwatch.Frequency / 1000;
        long from = 1_000_000 * ms;
        long to = from + (300_000 * ms);

        // Outside the window: nothing. Across its start: only the part inside. Overlapping stretches: each moment once.
        Assert.Equal(0, Stalls.Within([(from - (900 * ms), from - (100 * ms))], from, to));
        Assert.Equal(200 * ms, Stalls.Within([(from - (300 * ms), from + (200 * ms))], from, to));
        Assert.Equal(400 * ms, Stalls.Within([(from + (1_000 * ms), from + (1_300 * ms)), (from + (1_200 * ms), from + (1_400 * ms))], from, to));
        Assert.Equal(100 * ms, Stalls.Within([(to - (100 * ms), to + (5_000 * ms))], from, to));

        // The release clock keeps a tick's stretch above 100 ms only, whatever the window; the report cuts it.
        using var clock = new ReleaseClock();
        long due = Stopwatch.GetTimestamp();
        clock.Stalled(due, due + (90 * ms));
        clock.Stalled(due, due + (400 * ms));
        Assert.Equal((due + (100 * ms), due + (400 * ms)), Assert.Single(clock.StallsSnapshot()));

        // M3's scheduler-lag probe: a send 150 ms late gives 50 ms; the window keeps only its own buckets' stretches.
        var timeline = new LagTimeline(0, TimeSpan.FromMinutes(30), 5);
        timeline.Add(from + (10_000 * ms), 150 * ms);
        timeline.Add(from - (60_000 * ms), 2_000 * ms);
        timeline.Add(from + (20_000 * ms), 40 * ms);
        Assert.Equal(50 * ms, Stalls.Within(timeline.StallStretches(), from, to));
    }

    [Fact]
    public async Task The_summary_sums_the_real_clocks_stalls_and_the_lag_probes_over_the_phase_window()
    {
        long ms = Stopwatch.Frequency / 1000;
        LoadOptions options = LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws"], TextWriter.Null)!;

        // The file traffic hands its release clock's stalls to the metrics the summary reads.
        var wired = new FileMetrics(options);
        var runMetrics = new RunMetrics("stall-sums");
        using (var invoker = new HttpMessageInvoker(new SocketsHttpHandler()))
        {
            await using var traffic = new FileTraffic(options, new RunContext(options, runMetrics, [], invoker), wired);
            Assert.NotNull(wired.ClockStalls);
            Assert.Empty(wired.ClockStalls());
            Assert.NotNull(wired.ThreadPoolStalls);
            Assert.Empty(wired.ThreadPoolStalls());
            Assert.NotNull(wired.ThreadPoolLateness);
        }

        // The real clock thread held up once (its tick blocked inside the phase test, as a collection or a preempted
        // thread would): two blocks become due meanwhile, and the next tick, one the phase test does not count, releases
        // both late. The stall is still kept, from the earliest block's due + 100 ms.
        using var hold = new ManualResetEventSlim();
        using var holding = new ManualResetEventSlim();
        int calls = 0;
        using var clock = new ReleaseClock(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                holding.Set();
                hold.Wait(TimeSpan.FromSeconds(10));
            }

            return false;
        });
        Task first = clock.WaitUntilAsync(Stopwatch.GetTimestamp() + (5 * ms));
        Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
        long early = Stopwatch.GetTimestamp() + (2 * ms);
        Task second = clock.WaitUntilAsync(early);
        Task third = clock.WaitUntilAsync(early + (20 * ms));
        await Task.Delay(300);
        hold.Set();
        await Task.WhenAll(first, second, third);
        (long From, long To) real = Assert.Single(clock.StallsSnapshot());
        Assert.Equal(early + (100 * ms), real.From);
        Assert.True(real.To - real.From >= 150 * ms, "the tick came about 300 ms after the earliest due");
        Assert.Equal(0, clock.TickLateness.Count);

        // The phase: nominal 300 s around the real stall; the steady window narrower, so a cut by it would differ.
        var files = new FileMetrics(options) { ClockStalls = clock.StallsSnapshot };
        long from = early - (10_000 * ms);
        long nominalTo = from + (300_000 * ms);
        files.SetPhase(from, nominalTo);
        var metrics = new RunMetrics("stall-sums", TimeSpan.FromHours(2));
        metrics.SetSteady(from + (60_000 * ms), from + (120_000 * ms));

        // Clock stretches before the phase and after its tail do not count; one between the nominal end and the tail does.
        clock.Stalled(from - (5_000 * ms), from - (4_000 * ms));
        clock.Stalled(nominalTo, nominalTo + (400 * ms));
        clock.Stalled(files.PhaseTo, files.PhaseTo + (1_000 * ms));

        // The lag probe without a sample in the window: no sum (NaN), not zero.
        metrics.LagTimeline = new LagTimeline(from - (60_000 * ms), TimeSpan.FromMinutes(30), 5);
        metrics.LagTimeline.Add(from - (30_000 * ms), 2_000 * ms);
        FileSummary none = FileSummary.From(files, metrics);
        Assert.True(double.IsNaN(none.SchedulerStallMs));

        // With samples: 50 ms inside the nominal window, 200 ms between its end and the tail; the one before stays out.
        metrics.LagTimeline.Add(from + (10_000 * ms), 150 * ms);
        metrics.LagTimeline.Add(nominalTo + (1_000 * ms), 300 * ms);
        FileSummary summary = FileSummary.From(files, metrics);
        double expectedClock = ((real.To - real.From) + (300 * ms)) * 1000.0 / Stopwatch.Frequency;
        Assert.Equal(expectedClock, summary.ClockStallMs, 6);
        Assert.Equal(250, summary.SchedulerStallMs, 6);
        Assert.Equal(1_500, summary.StallBoundMs, 6);

        // No thread-pool probe sample in the phase: no sum (NaN, written as null), not zero.
        Assert.True(double.IsNaN(summary.ThreadPoolStallMs));

        // The thread-pool probe (its pool and clock injected): an item late long before the phase does not count, one
        // across the phase's start counts its inside part, one inside counts whole, one after the tail does not.
        long now = 0;
        long delay = 0;
        using var pool = new ThreadPoolProbe(item => { now += delay; item(); }, () => now, at => files.PhaseOf(at) == FileMetrics.InPhase);
        foreach ((long at, long lateMs) in new[] { (from - (5_000 * ms), 1_000L), (from - (200 * ms), 600L), (from + (20_000 * ms), 400L), (files.PhaseTo + (1_000 * ms), 900L) })
        {
            now = at;
            delay = lateMs * ms;
            pool.Tick();
        }

        files.ThreadPoolStalls = pool.StallsSnapshot;
        files.ThreadPoolLateness = pool.Lateness;
        FileSummary withPool = FileSummary.From(files, metrics);
        Assert.Equal(400 + 300, withPool.ThreadPoolStallMs, 6);
        Assert.Equal(1, withPool.ThreadPoolLateness.Count);
        Assert.InRange(withPool.ThreadPoolLateness.Max, 399.9, 400.1);
    }

    [Fact]
    public void A_configuration_with_too_few_chat_senders_is_refused_and_an_idle_slot_is_reported()
    {
        // Fewer welcomed chat senders than twice the slots: refused before the traffic, with the sentence.
        string? refusal = LoadRunner.UploadSendersRefusal(19, 10);
        Assert.NotNull(refusal);
        Assert.Contains("fewer than twice --upload-concurrency (20)", refusal, StringComparison.Ordinal);
        Assert.Null(LoadRunner.UploadSendersRefusal(20, 10));

        // The configurations the documents give pass: the small diagnostic (400 users, 3 slots) and line 8 (15,000, 10).
        Assert.Null(LoadRunner.UploadSendersRefusal(400, 3));
        Assert.Null(LoadRunner.UploadSendersRefusal(15_000, 10));

        // A slot that found no free sender during the run is in the report and in the summary line's sentence.
        LoadOptions options = LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws"], TextWriter.Null)!;
        FileSummary idle = Held() with { MinInFlight = 9, SenderIdleEpisodes = 2, SenderIdleSeconds = 0.8, MaxSenderIdleMs = 500 };
        var summary = new RunSummary { Fanout = new StreamSummary { Name = "fanout" }, Files = idle };
        using var report = new MemoryStream();
        LoadReport.Write(summary, options, LoadReport.Evaluate(summary, options), report);
        using var document = System.Text.Json.JsonDocument.Parse(report.ToArray());
        System.Text.Json.JsonElement noFree = document.RootElement.GetProperty("files").GetProperty("uploadPhase").GetProperty("noFreeSender");
        Assert.Equal(2, noFree.GetProperty("times").GetInt64());
        Assert.Equal(0.8, noFree.GetProperty("seconds").GetDouble(), 3);
        Assert.Contains("found no welcomed free chat sender 2 time(s)", Decide(idle).Rule, StringComparison.Ordinal);
        Assert.Contains("2 time(s), 0.8 s in all (longest 500 ms)", FilesRule.IdleSentence((2, 0.8, 500)), StringComparison.Ordinal);
        Assert.Null(FilesRule.IdleSentence((0, 0, 0)));
    }

    [Fact]
    public async Task The_generator_lateness_is_the_clock_ticks_own_and_only_in_the_phase()
    {
        long ms = Stopwatch.Frequency / 1000;
        using (var clock = new ReleaseClock())
        {
            // A block already due (its slot was held up by its request) is not the clock's lateness.
            await clock.WaitUntilAsync(Stopwatch.GetTimestamp() - (500 * ms));
            Assert.Equal(1, clock.Lateness.Count);
            Assert.Equal(0, clock.TickLateness.Count);

            // A block the clock thread released at its tick is.
            await clock.WaitUntilAsync(Stopwatch.GetTimestamp() + (5 * ms));
            Assert.Equal(1, clock.TickLateness.Count);
        }

        // Outside the phase the tick is not kept.
        using var outside = new ReleaseClock(static _ => false);
        await outside.WaitUntilAsync(Stopwatch.GetTimestamp() + (5 * ms));
        Assert.Equal(0, outside.TickLateness.Count);
        Assert.Equal(1, outside.Lateness.Count);
    }

    [Fact]
    public void The_scan_rule_tells_a_scan_that_did_not_run_from_a_product_failure()
    {
        FilesFacts clean = new() { FilesDumpPresent = true, Drained = true, Clean = 300, ScansDone = 300 };
        Assert.Equal((0, 0), Rule(clean));

        // Not scanned (no proof): the scan did not run, the load is not line 8's.
        Assert.Equal((1, 0), Rule(clean with { NotScanned = new Dictionary<string, long> { ["noProof"] = 3 } }));

        // A clean verdict without its timed scan, or no instruments at all: invalid.
        Assert.Equal((1, 0), Rule(clean with { ScansDone = 299 }));
        Assert.Equal((1, 0), Rule(clean with { FilesDumpPresent = false }));

        // The product's outcome: failed.
        Assert.Equal((0, 1), Rule(clean with { Pending = 2 }));
        Assert.Equal((0, 1), Rule(clean with { Drained = false }));
        Assert.Equal((0, 1), Rule(clean with { CouldNotScan = new Dictionary<string, long> { ["timedOut"] = 1 } }));
        Assert.Equal((0, 1), Rule(clean with { Harmful = 1 }));
        Assert.Equal((0, 1), Rule(clean with { StalledParts = 1 }));
        Assert.Equal((0, 1), Rule(clean with { UnboundFiles = 1 }));
    }

    [Fact]
    public void The_share_outages_are_the_nodes_own_status_cut_by_the_window()
    {
        DateTime t0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        DateTime At(double seconds) => t0.AddSeconds(seconds);

        // Unknown (available) at the start; down 10 s at 100 s; down again at 300 s until the node stopped at 320 s.
        List<(DateTime, bool)> changes = [(At(0), true), (At(5), true), (At(100), false), (At(110), true), (At(300), false)];
        Assert.Equal(new ShareOutages(2, 30, 20), ShareOutages.Cut(changes, At(320), At(0), At(400)));

        // Only what lies inside the window counts: half of the first outage, none of the second.
        Assert.Equal(new ShareOutages(1, 5, 5), ShareOutages.Cut(changes, At(320), At(105), At(200)));
        Assert.Equal(new ShareOutages(0, 0, 0), ShareOutages.Cut(changes, At(320), At(120), At(290)));

        // The summary line names the share whenever it was down or the generator got 503, and not otherwise.
        Assert.Null(FilesRule.ShareSentence(new ShareOutages(0, 0, 0), new Dictionary<string, long> { ["open"] = 0 }));
        string? sentence = FilesRule.ShareSentence(new ShareOutages(1, 10, 10), new Dictionary<string, long> { ["open"] = 12, ["part"] = 3 });
        Assert.Contains("unavailable 1 time(s)", sentence, StringComparison.Ordinal);
        Assert.Contains("open 12, part 3", sentence, StringComparison.Ordinal);

        // A test node that did not read its status cannot name the share: invalid.
        Assert.Equal((1, 0), Rule(new FilesFacts { FilesDumpPresent = true, Drained = true, ShareStatusRead = false }));
    }

    [Fact]
    public void Uploads_replaced_at_once_stay_in_flight_and_a_gap_shows()
    {
        long s = Stopwatch.Frequency;

        // Two slots over [0, 10 s): slot A replaces at 4 s and 7 s (end and start at the same tick), slot B at 5 s.
        List<(long, int)> events = [(0, 1), (4 * s, -1), (4 * s, 1), (7 * s, -1), (7 * s, 1), (11 * s, -1), (0, 1), (5 * s, -1), (5 * s, 1), (12 * s, -1)];
        (int min, int[] perSecond) = FileMetrics.InFlight(events, 0, 10 * s);
        Assert.Equal(2, min);
        Assert.All(perSecond, static v => Assert.Equal(2, v));

        // Slot B idle from 5 s to 5.5 s: one in flight then, in that second only.
        events = [(0, 1), (11 * s, -1), (0, 1), (5 * s, -1), ((5 * s) + (s / 2), 1), (12 * s, -1)];
        (min, perSecond) = FileMetrics.InFlight(events, 0, 10 * s);
        Assert.Equal(1, min);
        Assert.Equal(1, perSecond[5]);
        Assert.Equal(2, perSecond[4]);
        Assert.Equal(2, perSecond[6]);
    }

    [Fact]
    public void File_messages_follow_the_base_streams_share_exactly()
    {
        // 200 fan-out to 500 chat: 2 of every 7.
        double share = 200.0 / 700;
        int fanout = Enumerable.Range(0, 7_000).Count(k => FileTraffic.IsFanout(k, share));
        Assert.Equal(2_000, fanout);
        Assert.Equal(0, Enumerable.Range(0, 100).Count(k => FileTraffic.IsFanout(k, 0)));
        Assert.Equal(100, Enumerable.Range(0, 100).Count(k => FileTraffic.IsFanout(k, 1)));
    }

    [Fact]
    public async Task A_paced_part_goes_on_the_wire_block_by_block_at_its_slot_pace()
    {
        const double rate = 8_000_000;
        const int length = 2 * 1024 * 1024;
        using var clock = new ReleaseClock();
        var metrics = new FileMetrics(LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws"], TextWriter.Null)!);
        long origin = Stopwatch.GetTimestamp();
        var slot = new UploadSlot(0, origin, rate, clock, metrics);
        var wire = new TimedStream();
        var owner = new UploadClient(null!, string.Empty, metrics);
        using var content = new PartContent(new byte[length], length, slot, owner, metrics, upload: true);

        await content.CopyToAsync(wire);

        // Never ahead of the pace by more than one block; at the end within 30 % of the paced duration (a shared machine).
        double frequency = Stopwatch.Frequency;
        foreach ((long at, long total) in wire.Writes)
        {
            double allowed = ((at - origin) / frequency * rate) + FileTraffic.BlockBytes;
            Assert.True(total <= allowed, $"{total} bytes by {(at - origin) / frequency:F3} s");
        }

        double seconds = (wire.Writes[^1].At - origin) / frequency;
        double paced = (length - FileTraffic.BlockBytes) / rate;
        Assert.InRange(seconds, paced * 0.98, paced * 1.3);
        Assert.Equal(length / FileTraffic.BlockBytes, wire.Writes.Count);
        Assert.Equal(length, owner.BodyBytes);
    }

    [Fact]
    public void A_slot_that_fell_behind_gives_the_lag_up_instead_of_bursting()
    {
        // 1 MB/s: one 64 KiB block every 65.5 ms. The slot is 2 s behind (a stall): only what is due within the last
        // 100 ms goes at once (the block at -100 ms and the one at -34 ms); the next waits for its moment (+31 ms).
        const double rate = 1_000_000;
        using var clock = new ReleaseClock();
        var metrics = new FileMetrics(LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws"], TextWriter.Null)!);
        long now = Stopwatch.GetTimestamp();
        var slot = new UploadSlot(0, now - (2 * Stopwatch.Frequency), rate, clock, metrics);

        bool[] immediate = [.. Enumerable.Range(0, 3).Select(_ => slot.WaitAsync(FileTraffic.BlockBytes, now).IsCompleted)];

        Assert.Equal([true, true, false], immediate);
        Assert.Equal(1, metrics.ClockSkips);
        Assert.InRange(metrics.ClockShortfallBytes, 1_899_000, 1_901_000);
    }

    private static readonly Dist Fast = new(1_000, 2, 9, 12, 20);

    private static FileSummary Held() => new()
    {
        HasPhase = true,
        Concurrency = 10,
        SlotBytesPerSecond = 12_500_000,
        UploadsStarted = 40,
        UploadsBound = 40,
        MinInFlight = 10,
        AchievedBytesPerSecond = 125_000_000,
        NominalSeconds = 300,
        StallBoundMs = 1_500,
        FanoutAck = [Fast, Fast],
        ChatAck = [Fast, Fast],
        FanoutLive = [Fast, Fast],
        ChatLive = [Fast, Fast],
    };

    private static (List<string> Invalid, List<Check> Checks) Judge(FileSummary files)
    {
        var summary = new RunSummary
        {
            Fanout = new StreamSummary { Name = "fanout" },
            Chat = new StreamSummary { Name = "chat" },
            Files = files,
        };
        var invalid = new List<string>();
        var checks = new List<Check>();
        LoadReport.EvaluateFiles(summary, files, Limits, invalid, checks);
        return (invalid, checks);
    }

    private static UploadLoadDecision Decide(FileSummary files) =>
        LoadReport.DecideUploadLoad(new RunSummary { Files = files }, files, Limits);

    private static (int Invalid, int Failures) Rule(FilesFacts facts)
    {
        var invalid = new List<string>();
        var failures = new List<string>();
        FilesRule.Judge(facts, invalid, failures);
        return (invalid.Count, failures.Count);
    }

    /// <summary>A stream that notes when each write happened and how many bytes it had taken by then.</summary>
    private sealed class TimedStream : Stream
    {
        private long _total;

        public List<(long At, long Total)> Writes { get; } = [];

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _total;

        public override long Position { get => _total; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Note(count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Note(buffer.Length);
            return ValueTask.CompletedTask;
        }

        private void Note(int count)
        {
            _total += count;
            Writes.Add((Stopwatch.GetTimestamp(), _total));
        }
    }
}
