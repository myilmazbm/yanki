using System.Globalization;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>One judged number: what was measured, the limit, and whether it held.</summary>
internal sealed record Check(string Name, double Value, double Limit, bool Passed);

/// <summary>The judgement of a run: validity first (docs/load-tools.md "Geçerlilik"), then the checks.</summary>
internal sealed record Verdict(IReadOnlyList<string> InvalidReasons, IReadOnlyList<Check> Checks)
{
    public bool Valid => InvalidReasons.Count == 0;

    public bool Passed => Valid && Checks.All(c => c.Passed);

    /// <summary>0 valid and passed, 1 a check failed, 3 invalid.</summary>
    public int ExitCode => !Valid ? 3 : Passed ? 0 : 1;
}

/// <summary>
/// How the upload phase's load was decided (<see cref="LoadReport.DecideUploadLoad"/>): the rule that decided, what the
/// generator's own lateness was, and the invalid reasons or checks it gives.
/// </summary>
internal sealed record UploadLoadDecision(string Rule, string Generator, IReadOnlyList<string> Invalid, IReadOnlyList<Check> Checks);

/// <summary>Judges a <see cref="RunSummary"/> and writes the JSON report.</summary>
internal static class LoadReport
{
    public static Verdict Evaluate(RunSummary s, LoadOptions options)
    {
        Thresholds t = options.Thresholds;
        var invalid = new List<string>();
        var checks = new List<Check>();

        // Validity: a number from an invalid run is not recorded at all.
        if (s.PortExhaustionErrors > 0)
        {
            invalid.Add($"port exhaustion errors: {s.PortExhaustionErrors.ToString(CultureInfo.InvariantCulture)}");
        }

        if (s.SchedulerLag.Count > 0 && s.SchedulerLag.P99 > t.MaxSchedulerLagP99Ms)
        {
            invalid.Add(Text($"generator saturated: scheduler lag p99 {s.SchedulerLag.P99:F2} ms > {t.MaxSchedulerLagP99Ms} ms"));
        }

        if (!double.IsNaN(s.CpuPercentOfAllotted) && s.CpuPercentOfAllotted > t.MaxCpuPercent)
        {
            invalid.Add(Text($"generator saturated: CPU {s.CpuPercentOfAllotted:F1} % of {s.AllottedCores} allotted cores > {t.MaxCpuPercent} %"));
        }

        if (s.SteadySeconds < t.MinSteady.TotalSeconds)
        {
            invalid.Add(Text($"steady state {s.SteadySeconds:F0} s < {t.MinSteady.TotalSeconds:F0} s"));
        }

        foreach (StreamSummary stream in new[] { s.Fanout, s.Chat, s.FileFanout, s.FileChat }.OfType<StreamSummary>().Where(static x => x.TargetRate > 0))
        {
            if (Math.Abs(stream.AchievedRate - stream.TargetRate) > t.RateTolerance * stream.TargetRate)
            {
                invalid.Add(Text($"{stream.Name}: achieved {stream.AchievedRate:F2}/s is not within {t.RateTolerance:P0} of {stream.TargetRate:F2}/s"));
            }
        }

        if (s.HasHttp && Math.Abs(s.HttpAchievedRate - s.HttpTargetRate) > t.RateTolerance * s.HttpTargetRate)
        {
            invalid.Add(Text($"http: achieved {s.HttpAchievedRate:F2}/s is not within {t.RateTolerance:P0} of {s.HttpTargetRate:F2}/s"));
        }

        // Checks: the targets of plan §1.3 and the zero conditions of a valid load run.
        checks.Add(new Check("connections.minSteady", s.ConnectionsMinSteady, s.Users, s.ConnectionsMinSteady >= s.Users || s.HasWave));
        checks.Add(new Check("connections.synced", s.Synced, s.Users, s.Synced >= s.Users));
        if (s.Fanout is { } fanout)
        {
            checks.Add(new Check("fanout.liveDelivery.p99Ms", fanout.LiveDelivery.P99, t.FanoutP99Ms, fanout.LiveDelivery.Count > 0 && fanout.LiveDelivery.P99 < t.FanoutP99Ms));
            checks.Add(new Check("fanout.ack.p99Ms", fanout.Ack.P99, t.AckP99Ms, fanout.Ack.Count > 0 && fanout.Ack.P99 < t.AckP99Ms));
            AddStreamZeros(checks, fanout, s.HasWave);
        }

        if (s.Chat is { } chat)
        {
            checks.Add(new Check("chat.ack.p99Ms", chat.Ack.P99, t.AckP99Ms, chat.Ack.Count > 0 && chat.Ack.P99 < t.AckP99Ms));
            AddStreamZeros(checks, chat, s.HasWave);
        }

        if (s.HasHttp)
        {
            checks.Add(new Check("http.history.p99Ms", s.HttpHistory.P99, t.HistoryP99Ms, s.HttpHistory.Count == 0 || s.HttpHistory.P99 < t.HistoryP99Ms));
            checks.Add(new Check("http.sync.p99Ms", s.HttpSync.P99, t.SyncP99Ms, s.HttpSync.Count == 0 || s.HttpSync.P99 < t.SyncP99Ms));
            checks.Add(new Check("http.errors", s.HttpErrors, 0, s.HttpErrors == 0));
        }

        if (s.HasWave)
        {
            checks.Add(new Check("reconnect.welcome.maxMs", s.ReconnectWelcome.Max, t.ReconnectWelcomeMaxMs, s.ReconnectEvents > 0 && s.ReconnectWelcome.Max <= t.ReconnectWelcomeMaxMs));
            checks.Add(new Check("reconnect.sync.maxMs", s.ReconnectSync.Max, t.ReconnectSyncMaxMs, s.ReconnectSync.Count > 0 && s.ReconnectSync.Max <= t.ReconnectSyncMaxMs));

            // Every reconnect owes one /sync; one without a sample failed or never ran.
            long syncMissing = s.ReconnectEvents - s.ReconnectSync.Count;
            checks.Add(new Check("reconnect.sync.missing", syncMissing, 0, syncMissing == 0));

            // §1.3 item 4: with since/sinceRev in the Hello the 5 s reconnect ends at ReplayComplete, not at Welcome.
            if (s.ReconnectsWithResume > 0)
            {
                checks.Add(new Check("reconnect.replayComplete.maxMs", s.ReconnectReplay.Max, t.ReconnectWelcomeMaxMs, s.ReconnectReplay.Count > 0 && s.ReconnectReplay.Max <= t.ReconnectWelcomeMaxMs));
            }

            long replayMissing = s.ReconnectsWithResume - s.ReconnectReplay.Count;
            checks.Add(new Check("reconnect.replayComplete.missing", replayMissing, 0, replayMissing == 0));
            checks.Add(new Check("reconnect.pendingAtEnd", s.ReconnectPendingAtEnd, 0, s.ReconnectPendingAtEnd == 0));
        }

        checks.Add(new Check("recovery.syncFailures", s.RecoverySyncFailures, 0, s.RecoverySyncFailures == 0));

        // Rev scenario (docs/m3-plan.md §6): every phase on its own holds the send and fan-out limits; the changes'
        // own streams count their errors (their latencies are reported, not judged).
        if (s.Rev is { } rev)
        {
            for (int phase = 0; phase < RevPhase.Count; phase++)
            {
                string name = "rev." + RevPhase.Names[phase];
                Histogram fanoutAck = rev.Ack[phase][(int)StreamKind.Fanout];
                Histogram chatAck = rev.Ack[phase][(int)StreamKind.Chat];
                Histogram live = rev.FanoutLive[phase];
                if (fanoutAck.Count > 0)
                {
                    checks.Add(new Check(name + ".fanout.ack.p99Ms", fanoutAck.PercentileMs(99), t.AckP99Ms, fanoutAck.PercentileMs(99) < t.AckP99Ms));
                }

                if (chatAck.Count > 0)
                {
                    checks.Add(new Check(name + ".chat.ack.p99Ms", chatAck.PercentileMs(99), t.AckP99Ms, chatAck.PercentileMs(99) < t.AckP99Ms));
                }

                if (live.Count > 0)
                {
                    checks.Add(new Check(name + ".fanout.liveDelivery.p99Ms", live.PercentileMs(99), t.FanoutP99Ms, live.PercentileMs(99) < t.FanoutP99Ms));
                }
            }

            foreach (StreamSummary change in new[] { s.Reaction, s.Edit }.OfType<StreamSummary>())
            {
                AddStreamZeros(checks, change, s.HasWave);
            }

            checks.Add(new Check("rev.changes.errors", rev.ChangesErrors, 0, rev.ChangesErrors == 0));
        }

        s.Calls?.Evaluate(s.SteadySeconds, t, invalid, checks);
        if (s.Files is { } files)
        {
            EvaluateFiles(s, files, t, invalid, checks);
        }

        // Loss criterion: duplicates count apart from missing deliveries and must be 0 (WebSocket copies the server sent twice).
        // The repeat the protocol allows (at or below the connection's own replay bound, once) is not among them: it is
        // reported as delivery.replayBoundRepeats and fails nothing.
        for (int p = 0; p < DeliveryPaths.Count; p++)
        {
            if (p != DeliveryPaths.Http)
            {
                // Rev scenario with a wave: duplicates inside the wave phase are counted (report), outside they fail.
                long outside = s.WsDuplicates[p] - (s.WsDuplicatesInWave?[p] ?? 0);
                checks.Add(new Check("duplicates." + DeliveryPaths.Names[p] + (s.WsDuplicatesInWave is null ? string.Empty : ".outsideWave"), outside, 0, outside == 0));
            }
        }

        long unknownPath = s.FirstArrivals[DeliveryPaths.Unknown] + s.Duplicates[DeliveryPaths.Unknown];
        checks.Add(new Check("delivery.unknownPath", unknownPath, 0, unknownPath == 0));

        if (!s.HasWave && !options.AllowResync)
        {
            checks.Add(new Check("resyncRequired", s.ResyncFull + s.ResyncScoped, 0, s.ResyncFull + s.ResyncScoped == 0));

            // Plan §1.3 item 3: latency is measured on the live path only, so a lossy live path would otherwise pass with a
            // good p99. In a steady run at most one in ten thousand first arrivals may come another way.
            double share = OffLiveShare(s.SteadyFirstArrivals);
            checks.Add(new Check("delivery.steadyOffLiveShare", share, t.MaxOffLiveShare, share <= t.MaxOffLiveShare));
        }

        // P20 (hi) decision 1: with a burst configured, a WS RATE_LIMITED whose request was intended in the burst phase
        // is counted by kind (report), not judged; every other one and every HTTP 429 fails the run. The node's
        // request_queue refusals (its own delay) are a check of the run's engineer on the dump (docs/load-tools.md).
        long rateLimited = s.WsRateLimited - (s.WsRateLimitedInBurst?.Sum() ?? 0) + s.HttpRateLimited;
        checks.Add(new Check(s.WsRateLimitedInBurst is null ? "rateLimited" : "rateLimited.outsideBurst", rateLimited, 0, rateLimited == 0));
        checks.Add(new Check("idMismatches", s.IdMismatches, 0, s.IdMismatches == 0));
        return new Verdict(invalid, checks);
    }

    /// <summary>
    /// M4 line 8 (docs/load-tools.md "M4 eklemeleri"; the lead's decisions of 2026-12-06 on the review's F4). A run is
    /// invalid only when the load was not applied for a reason of the generator or the machine; when the node did not take
    /// the load, the run failed. The upload phase's load symptoms (fewer uploads in flight than slots, the slots' pace on
    /// the wire outside the rate tolerance, an upload bound after the phase's window) are therefore decided by
    /// <see cref="DecideUploadLoad"/>: invalid when the generator itself was late, a failed check named for the symptom
    /// otherwise; the bytes a slot's clock gave up are reported, not judged. Checks (the product): no upload and no file message failed or was left unfinished (a
    /// failed or lost file message is a failed check, never an invalid run), the file streams have no error, timeout or
    /// skipped send, and the base streams' limits hold in the upload phase and outside it, each its own check (a phase
    /// without a sample fails).
    /// </summary>
    internal static void EvaluateFiles(RunSummary s, FileSummary files, Thresholds t, List<string> invalid, List<Check> checks)
    {
        if (files.HasPhase)
        {
            UploadLoadDecision decision = DecideUploadLoad(s, files, t);
            invalid.AddRange(decision.Invalid);
            checks.AddRange(decision.Checks);

            long unfinished = files.UploadsStarted - files.UploadsBound - files.UploadsFailed;
            checks.Add(new Check("files.uploads.failed", files.UploadsFailed, 0, files.UploadsFailed == 0));
            checks.Add(new Check("files.uploads.unfinished", unfinished, 0, unfinished == 0));
            (string Name, int Phase)[] phases = [("inUploadPhase", FileMetrics.InPhase), ("outsideUploadPhase", FileMetrics.Outside)];
            foreach ((string name, int phase) in phases)
            {
                if (s.Fanout is not null)
                {
                    Dist ack = files.FanoutAck[phase];
                    Dist live = files.FanoutLive[phase];
                    checks.Add(new Check($"files.{name}.fanout.ack.p99Ms", ack.P99, t.AckP99Ms, ack.Count > 0 && ack.P99 < t.AckP99Ms));
                    checks.Add(new Check($"files.{name}.fanout.liveDelivery.p99Ms", live.P99, t.FanoutP99Ms, live.Count > 0 && live.P99 < t.FanoutP99Ms));
                }

                if (s.Chat is not null)
                {
                    Dist ack = files.ChatAck[phase];
                    checks.Add(new Check($"files.{name}.chat.ack.p99Ms", ack.P99, t.AckP99Ms, ack.Count > 0 && ack.P99 < t.AckP99Ms));
                }
            }
        }

        if (s.FileFanout is not null || s.FileChat is not null)
        {
            checks.Add(new Check("files.fileMessages.failed", files.FileMessageFailures, 0, files.FileMessageFailures == 0));
            checks.Add(new Check("files.fileMessages.unfinished", files.FileMessagesUnfinished, 0, files.FileMessagesUnfinished == 0));
        }

        foreach (StreamSummary stream in new[] { s.FileFanout, s.FileChat, s.Upload }.OfType<StreamSummary>())
        {
            AddStreamZeros(checks, stream, s.HasWave);
        }
    }

    /// <summary>
    /// The share of the nominal window the generator's stalls may cover before it counts as late (0.5 %: 1.5 s of five
    /// minutes; the lead's second decisions of 2026-12-06).
    /// </summary>
    public const double GeneratorStallShare = 0.005;

    /// <summary>The invalid reason when the thread-pool probe measured nothing in the upload phase.</summary>
    public const string ThreadPoolNoSample =
        "the thread-pool probe took no sample in the upload phase: whether the generator's thread pool stalled is not known";

    /// <summary>
    /// The lead's rule for the upload phase's load (decisions of 2026-12-06, the first round's 2 and the second round's
    /// 1 and 2). The generator was late when M3's saturation rule trips (scheduler lag p99 or CPU, as in
    /// <see cref="Evaluate"/>), when the release clock's own lateness (each clock tick against the due time of the blocks
    /// it released, in the phase) has a p99 above <see cref="Thresholds.MaxReleaseClockLatenessP99Ms"/>, or when its own
    /// stalls could explain a missed pace: the release clock's lateness above 100 ms summed over the phase's window, the
    /// same of M3's scheduler-lag probe, or the same of the thread-pool probe (<see cref="ThreadPoolProbe"/>: the upload
    /// slots run on the thread pool, which neither other sum sees), exceeds <see cref="GeneratorStallShare"/> of the
    /// nominal window. A late
    /// generator makes the run invalid, with or without a symptom; so does a thread-pool probe that took no sample in the
    /// phase (<see cref="ThreadPoolNoSample"/>: whether the generator stalled is not known). Otherwise each symptom of a load the node did not take
    /// is a failed check named for it: <c>files.upload.inFlight</c>, <c>files.upload.pace</c>,
    /// <c>files.upload.boundInWindow</c>. The bytes a slot's clock gave up are no check: they are reported (a short stall
    /// of the generator gives some up and the pace still holds). Failed uploads (their pauses lower the pace) are failed
    /// checks of their own and do not turn the run invalid. The rule that decided is written into the report.
    /// </summary>
    internal static UploadLoadDecision DecideUploadLoad(RunSummary s, FileSummary f, Thresholds t)
    {
        var late = new List<string>();
        var own = new List<string>();
        if (s.SchedulerLag.Count > 0 && s.SchedulerLag.P99 > t.MaxSchedulerLagP99Ms)
        {
            late.Add(Text($"scheduler lag p99 {s.SchedulerLag.P99:F2} ms > {t.MaxSchedulerLagP99Ms} ms"));
        }

        if (!double.IsNaN(s.CpuPercentOfAllotted) && s.CpuPercentOfAllotted > t.MaxCpuPercent)
        {
            late.Add(Text($"CPU {s.CpuPercentOfAllotted:F1} % of {s.AllottedCores} allotted cores > {t.MaxCpuPercent} %"));
        }

        if (f.ClockTickLateness.Count > 0 && f.ClockTickLateness.P99 > t.MaxReleaseClockLatenessP99Ms)
        {
            own.Add(Text($"release clock lateness p99 {f.ClockTickLateness.P99:F2} ms in the phase > {t.MaxReleaseClockLatenessP99Ms} ms"));
        }

        if (f.ClockStallMs > f.StallBoundMs)
        {
            own.Add(Text($"release clock stalls above 100 ms sum to {f.ClockStallMs:F0} ms in the phase > {f.StallBoundMs:F0} ms (0.5 % of the nominal window)"));
        }

        if (!double.IsNaN(f.SchedulerStallMs) && f.SchedulerStallMs > f.StallBoundMs)
        {
            own.Add(Text($"scheduler lag above 100 ms sums to {f.SchedulerStallMs:F0} ms in the phase > {f.StallBoundMs:F0} ms (0.5 % of the nominal window)"));
        }

        if (f.ThreadPoolStallMs > f.StallBoundMs)
        {
            own.Add(Text($"thread pool lateness above 100 ms sums to {f.ThreadPoolStallMs:F0} ms in the phase > {f.StallBoundMs:F0} ms (0.5 % of the nominal window; the upload slots run on the thread pool)"));
        }

        late.AddRange(own);
        double target = f.Concurrency * f.SlotBytesPerSecond;
        Check[] symptoms =
        [
            new("files.upload.inFlight", f.MinInFlight, f.Concurrency, f.UploadsStarted > 0 && f.MinInFlight >= f.Concurrency),
            new("files.upload.pace", f.AchievedBytesPerSecond, target, Math.Abs(f.AchievedBytesPerSecond - target) <= t.RateTolerance * target),
            new("files.upload.boundInWindow", f.UploadsBoundAfterWindow, 0, f.UploadsBoundAfterWindow == 0),
        ];
        Check[] seen = [.. symptoms.Where(static c => !c.Passed)];
        string generator = late.Count == 0 ? "on time" : string.Join("; ", late);
        if (late.Count > 0)
        {
            // The load was not applied for a reason of the generator: no verdict on the product. M3's saturation reasons are
            // already invalid reasons of their own (Evaluate); the release clock's and the stall sums are added here, and
            // every symptom with them.
            var invalid = new List<string>(own.Select(reason => Text($"generator late in the upload phase: {reason}")));
            invalid.AddRange(seen.Select(c => Text($"upload phase not applied (the generator was late: {generator}): {Describe(c)}")));
            return new UploadLoadDecision("invalid: generator late", generator, invalid, []);
        }

        if (f.HasPhase && double.IsNaN(f.ThreadPoolStallMs))
        {
            // A run that could not tell whether its generator stalled is not a measurement: no verdict on the product.
            return new UploadLoadDecision("invalid: generator not measured", ThreadPoolNoSample, [ThreadPoolNoSample], []);
        }

        string rule = seen.Length == 0
            ? "held"
            : f.UploadsFailed > 0
                ? Text($"failed: {f.UploadsFailed} upload(s) failed (their pauses count against the pace; the generator was on time)")
                : f.SenderIdleEpisodes > 0 && seen.Any(static c => c.Name == "files.upload.inFlight")
                    ? Text($"failed: the node did not take the load (the generator was on time; a slot found no welcomed free chat sender {f.SenderIdleEpisodes} time(s), {f.SenderIdleSeconds:F1} s in all)")
                    : "failed: the node did not take the load (the generator was on time)";
        return new UploadLoadDecision(rule, generator, [], symptoms);
    }

    private static string Describe(Check c) => c.Name switch
    {
        "files.upload.inFlight" => Text($"{c.Value} uploads in flight at the least in the nominal window, not {c.Limit}"),
        "files.upload.pace" => Text($"{c.Value / 1e6:F2} MB/s on the wire in the nominal window, not within the tolerance of {c.Limit / 1e6:F2} MB/s"),
        _ => Text($"{c.Value} upload(s) bound after the phase's window ended"),
    };

    /// <summary>The share of first arrivals that came neither live nor live during a replay window (0 when none arrived).</summary>
    internal static double OffLiveShare(long[] firstArrivals)
    {
        long total = firstArrivals.Sum();
        long live = firstArrivals[DeliveryPaths.Live] + firstArrivals[DeliveryPaths.LiveDuringReplay];
        return total == 0 ? 0 : (total - live) / (double)total;
    }

    private static void AddStreamZeros(List<Check> checks, StreamSummary stream, bool wave)
    {
        checks.Add(new Check($"{stream.Name}.errors", stream.Errors, 0, stream.Errors == 0));
        checks.Add(new Check($"{stream.Name}.timeouts", stream.Timeouts, 0, stream.Timeouts == 0 || wave));
        checks.Add(new Check($"{stream.Name}.skippedDisconnected", stream.SkippedDisconnected, 0, stream.SkippedDisconnected == 0 || wave));
    }

    public static void Write(RunSummary s, LoadOptions options, Verdict verdict, Stream destination)
    {
        using var json = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("tool", "yanki-wsload");
        json.WriteString("format", "yanki-wsload-report/1");
        json.WriteString("runId", s.RunId);
        json.WriteString("startedUtc", s.StartedUtc);
        json.WriteString("trafficStartUtc", s.TrafficStartUtc);
        json.WriteNumber("steadySeconds", Math.Round(s.SteadySeconds, 1));

        json.WriteStartObject("config");
        json.WriteNumber("endpoints", options.Endpoints.Count);
        json.WriteString("scheme", options.Endpoints[0].Scheme);
        json.WriteNumber("users", options.Users);
        json.WriteNumber("userOffset", options.UserOffset);
        json.WriteNumber("rampPerSecond", options.RampPerSecond);
        json.WriteNumber("warmupSeconds", options.Warmup.TotalSeconds);
        json.WriteNumber("durationSeconds", options.Duration.TotalSeconds);
        json.WriteNumber("fanoutRate", options.FanoutRate);
        json.WriteNumber("fanoutSenders", options.FanoutSenders);
        json.WriteNumber("chatRate", options.ChatRate);
        json.WriteNumber("httpRate", options.HttpRate);
        json.WriteBoolean("httpDistinct", options.HttpDistinct);
        json.WriteNumber("sourceAddresses", options.SourceAddresses.Count);
        if (options.ReconnectAt is { } at)
        {
            json.WriteNumber("reconnectAtSeconds", at.TotalSeconds);
            json.WriteNumber("reconnectFraction", options.ReconnectFraction);
            json.WriteNumber("reconnectDelayMaxMs", options.ReconnectDelayMax.TotalMilliseconds);
            json.WriteString("callsRead", options.CallsRead);
        }

        // M5 (m5-measure-load).
        json.WriteNumber("devices", options.Devices);
        json.WriteNumber("callRate", options.CallRate);
        json.WriteEndObject();

        json.WriteStartObject("generator");
        WriteDist(json, "schedulerLagMs", s.SchedulerLag);
        WriteNumber(json, "cpuPercentOfAllotted", s.CpuPercentOfAllotted);
        json.WriteNumber("allottedCores", s.AllottedCores);
        json.WriteNumber("logicalProcessors", Environment.ProcessorCount);
        json.WriteBoolean("highResolutionTimer", s.HighResolutionTimer);

        // The largest lag of each steady second (lead decision 2 of 2026-11-30: in chaos the generator's stop is judged,
        // a second whose largest lag is 1 s or more; the full per-100 ms series is in the events file).
        json.WriteStartObject("schedulerLagPerSecond");
        json.WriteNumber("seconds", s.SchedulerLagPerSecond.Length);
        json.WriteNumber("secondsAtOrOver1000Ms", s.SchedulerLagPerSecond.Count(static v => v >= 1000));
        json.WriteNumber("secondsAtOrOver100Ms", s.SchedulerLagPerSecond.Count(static v => v >= 100));
        json.WriteStartArray("largest");
        foreach ((double ms, int second) in s.SchedulerLagPerSecond.Select(static (v, i) => (v, i)).OrderByDescending(static p => p.v).Take(10))
        {
            json.WriteStartObject();
            json.WriteNumber("steadySecond", second);
            json.WriteNumber("maxMs", Math.Round(ms, 3));
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndObject();

        if (s.Runtime is { } runtime)
        {
            json.WriteStartObject("runtime");
            runtime.WriteTo(json);
            json.WriteEndObject();
        }

        json.WriteStartObject("connections");
        json.WriteNumber("target", s.Users);
        json.WriteNumber("everWelcomed", s.EverWelcomed);
        json.WriteNumber("synced", s.Synced);
        json.WriteNumber("minSteady", s.ConnectionsMinSteady);
        json.WriteNumber("maxSteady", s.ConnectionsMaxSteady);
        json.WriteNumber("avgSteady", Math.Round(s.ConnectionsAvgSteady, 1));
        json.WriteNumber("connectFailures", s.ConnectFailures);
        json.WriteNumber("helloFailures", s.HelloFailures);
        json.WriteNumber("authFailures", s.AuthFailures);
        json.WriteStartObject("neverWelcomedBy");
        foreach ((string cause, long count) in s.NeverWelcomedBy.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            json.WriteNumber(cause, count);
        }

        json.WriteEndObject();
        json.WriteNumber("evicted", s.Evicted);
        json.WriteNumber("uncontrolledCloses", s.UncontrolledCloses);
        json.WriteNumber("serverReconnects", s.ServerReconnects);
        WriteDist(json, "initialSyncMs", s.InitialSync);
        json.WriteEndObject();

        s.Ports?.Write(json);

        json.WriteStartObject("streams");
        foreach (StreamSummary stream in new[] { s.Fanout, s.Chat, s.Reaction, s.Edit, s.FileFanout, s.FileChat, s.Upload }.OfType<StreamSummary>())
        {
            json.WriteStartObject(stream.Name);
            json.WriteNumber("targetRate", stream.TargetRate);
            json.WriteNumber("achievedRate", Math.Round(stream.AchievedRate, 3));
            json.WriteNumber("scheduled", stream.Scheduled);
            json.WriteNumber("sent", stream.Sent);
            json.WriteNumber("acked", stream.Acked);
            json.WriteNumber("rateLimited", stream.RateLimited);
            json.WriteNumber("errors", stream.Errors);
            json.WriteNumber("timeouts", stream.Timeouts);
            json.WriteNumber("skippedDisconnected", stream.SkippedDisconnected);
            WriteDist(json, "ackMs", stream.Ack);
            WriteDist(json, "liveDeliveryMs", stream.LiveDelivery);
            if (stream.SlowestRecipient.Count > 0)
            {
                WriteDist(json, "slowestRecipientMs", stream.SlowestRecipient);
            }

            // When acks were slow (warm-up included), by intended time in UTC: [time, ms].
            json.WriteStartObject("slowAcks");
            json.WriteNumber("limitMs", SlowAcks.LimitMs);
            json.WriteNumber("count", stream.SlowAckCount);
            json.WriteNumber("kept", stream.SlowAcks.Count);
            json.WriteStartArray("entries");
            foreach ((DateTime intendedUtc, double ms) in stream.SlowAcks)
            {
                json.WriteStartArray();
                json.WriteStringValue(intendedUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                json.WriteNumberValue(Math.Round(ms, 1));
                json.WriteEndArray();
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteEndObject();

        json.WriteStartObject("delivery");
        WritePaths(json, "firstArrivals", s.FirstArrivals);
        WritePaths(json, "steadyFirstArrivals", s.SteadyFirstArrivals);
        WritePaths(json, "duplicates", s.Duplicates);
        WritePaths(json, "serverDuplicates", s.WsDuplicates);
        WritePaths(json, "replayBoundRepeats", s.ReplayBoundRepeats);
        json.WriteStartObject("latencyByPathMs");
        for (int p = 0; p < DeliveryPaths.Count; p++)
        {
            if (s.DeliveryByPath[p].Count > 0)
            {
                WriteDist(json, DeliveryPaths.Names[p], s.DeliveryByPath[p]);
            }
        }

        json.WriteEndObject();
        json.WriteNumber("idMismatches", s.IdMismatches);
        json.WriteNumber("httpFillRequests", s.HttpFillRequests);
        json.WriteNumber("httpFillErrors", s.HttpFillErrors);
        json.WriteNumber("httpFillTruncated", s.HttpFillTruncated);
        json.WriteNumber("recoverySyncFailures", s.RecoverySyncFailures);
        json.WriteNumber("catchUpRetried", s.CatchUpRetried);
        json.WriteEndObject();

        if (s.Rev is { } rev)
        {
            WriteRev(json, s, options, rev);
        }

        s.Calls?.Write(json, s.SteadySeconds);
        if (s.Files is { } files)
        {
            WriteFiles(json, s, files, options.Thresholds);
        }

        if (s.WaveSplit is { } split)
        {
            json.WriteStartObject("waveSplit");
            json.WriteString("window", "intended send in [wave, wave + 60 s); aborted = senders the wave aborted");
            foreach ((string name, int k) in new[] { ("fanout", 0), ("chat", 1) })
            {
                json.WriteStartObject(name);
                WriteDist(json, "othersAckMs", Dist.Of(split[k][0]));
                WriteDist(json, "abortedAckMs", Dist.Of(split[k][1]));
                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        json.WriteStartObject("resyncRequired");
        json.WriteNumber("full", s.ResyncFull);
        json.WriteNumber("scoped", s.ResyncScoped);
        json.WriteNumber("conversations", s.ResyncConversations);
        json.WriteEndObject();

        json.WriteStartObject("errors");
        json.WriteNumber("wsRateLimited", s.WsRateLimited);
        json.WriteNumber("httpRateLimited", s.HttpRateLimited);
        if (s.WsRateLimitedInBurst is { } inBurst)
        {
            // Counted, not judged (P20 (hi) decision 1); part of wsRateLimited.
            json.WriteStartObject("wsRateLimitedInBurst");
            json.WriteNumber("total", inBurst.Sum());
            foreach ((string kind, int k) in new[] { ("fanout", 0), ("chat", 1), ("reaction", 2), ("edit", 3) })
            {
                json.WriteNumber(kind, inBurst[k]);
            }

            json.WriteEndObject();
        }

        foreach ((string code, long count) in s.ErrorCodes.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            json.WriteNumber(code, count);
        }

        json.WriteEndObject();

        if (s.HasHttp)
        {
            json.WriteStartObject("http");
            json.WriteNumber("targetRate", s.HttpTargetRate);
            json.WriteNumber("achievedRate", Math.Round(s.HttpAchievedRate, 3));
            json.WriteNumber("scheduled", s.HttpScheduled);
            json.WriteNumber("ok", s.HttpOk);
            json.WriteNumber("errors", s.HttpErrors);
            WriteDist(json, "historyMs", s.HttpHistory);
            WriteDist(json, "syncMs", s.HttpSync);
            WriteDist(json, "syncTopDecileMs", s.HttpSyncTopDecile);
            json.WriteNumber("syncTopDecileMembershipsFrom", s.HttpSyncTopDecileFrom);
            json.WriteStartObject("statuses");
            foreach ((int status, long count) in s.HttpStatuses.OrderBy(p => p.Key))
            {
                json.WriteNumber(status == 0 ? "exception" : status.ToString(CultureInfo.InvariantCulture), count);
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        if (s.HasWave)
        {
            json.WriteStartObject("reconnect");
            json.WriteNumber("events", s.ReconnectEvents);
            json.WriteNumber("pendingAtEnd", s.ReconnectPendingAtEnd);
            json.WriteNumber("withResume", s.ReconnectsWithResume);
            WriteDist(json, "welcomeMs", s.ReconnectWelcome);
            WriteDist(json, "replayCompleteMs", s.ReconnectReplay);
            WriteDist(json, "syncMs", s.ReconnectSync);
            if (s.ReconnectCalls.Count > 0 || s.CallsReadFailures > 0)
            {
                // M5 (--calls): reported, not judged.
                WriteDist(json, "callsMs", s.ReconnectCalls);
                json.WriteNumber("callsReadFailures", s.CallsReadFailures);
            }

            json.WriteEndObject();
        }

        // m5-measure-load: each steady send that timed out, findable in SQL by its metadata sequence ("n").
        json.WriteStartArray("timedOutSends");
        foreach ((string stream, DateTime intended, long sequence, bool gone) in s.TimedOutSends.Take(100))
        {
            json.WriteStartObject();
            json.WriteString("stream", stream);
            json.WriteString("intendedUtc", intended);
            json.WriteNumber("sequence", sequence);
            json.WriteBoolean("connectionGone", gone);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteString("serverQueueOverflow", "not measured by the generator; see the server dump (docs/load-tools.md)");

        json.WriteStartArray("checks");
        foreach (Check check in verdict.Checks)
        {
            json.WriteStartObject();
            json.WriteString("name", check.Name);

            // Unrounded: a share such as delivery.steadyOffLiveShare (limit 0.0001) would round to 0 on a failed check.
            WriteNumber(json, "value", check.Value, round: false);
            json.WriteNumber("limit", check.Limit);
            json.WriteBoolean("passed", check.Passed);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteStartArray("invalidReasons");
        foreach (string reason in verdict.InvalidReasons)
        {
            json.WriteStringValue(reason);
        }

        json.WriteEndArray();
        json.WriteBoolean("valid", verdict.Valid);
        json.WriteBoolean("passed", verdict.Passed);
        json.WriteEndObject();
    }

    public static void WriteConsole(RunSummary s, Verdict verdict, Thresholds thresholds, TextWriter output)
    {
        output.WriteLine();
        output.WriteLine("=== yanki-wsload ===");
        output.WriteLine(Text($"connections: target {s.Users}, min in steady state {s.ConnectionsMinSteady}, ports exhausted {s.PortExhaustionErrors}"));
        output.WriteLine(Text($"generator: scheduler lag p99 {s.SchedulerLag.P99:F3} ms, CPU {s.CpuPercentOfAllotted:F1} % of {s.AllottedCores} cores"));
        foreach (StreamSummary stream in new[] { s.Fanout, s.Chat }.OfType<StreamSummary>())
        {
            output.WriteLine(Text(
                $"{stream.Name}: {stream.AchievedRate:F2}/s of {stream.TargetRate}/s, ack p99 {stream.Ack.P99:F2} ms, live delivery p99 {stream.LiveDelivery.P99:F2} ms ({stream.LiveDelivery.Count} deliveries)"));
        }

        if (s.Files is { HasPhase: true } files)
        {
            output.WriteLine(Text(
                $"upload phase: {files.UploadsBound}/{files.UploadsStarted} bound, {files.UploadsFailed} failed, {files.AchievedBytesPerSecond / 1e6:F2} MB/s of {files.Concurrency * files.SlotBytesPerSecond / 1e6:F2}, in flight at least {files.MinInFlight}; fanout ack p99 in {files.FanoutAck[1].P99:F2} / outside {files.FanoutAck[0].P99:F2} ms, live p99 in {files.FanoutLive[1].P99:F2} / outside {files.FanoutLive[0].P99:F2} ms"));
            UploadLoadDecision load = DecideUploadLoad(s, files, thresholds);
            output.WriteLine(Text($"upload phase load: {load.Rule} (generator: {load.Generator}); release clock lateness p99 {files.ClockTickLateness.P99:F2} ms; thread pool lateness p99 {files.ThreadPoolLateness.P99:F2} ms, max {files.ThreadPoolLateness.Max:F2} ms; stalls above 100 ms: clock {files.ClockStallMs:F0} ms, scheduler {(double.IsNaN(files.SchedulerStallMs) ? "no samples" : Text($"{files.SchedulerStallMs:F0} ms"))}, thread pool {(double.IsNaN(files.ThreadPoolStallMs) ? "no samples" : Text($"{files.ThreadPoolStallMs:F0} ms"))} (bound {files.StallBoundMs:F0} ms); clock skips {files.ClockSkips}, {files.ClockShortfallBytes} bytes (largest {files.MaxClockSkipBytes})"));
            if (files.SenderIdleEpisodes > 0)
            {
                output.WriteLine(Text($"upload phase: a slot found no welcomed free chat sender {files.SenderIdleEpisodes} time(s), {files.SenderIdleSeconds:F1} s in all (longest {files.MaxSenderIdleMs:F0} ms)"));
            }
        }

        if (s.Files is { } f && f.Unavailable.Values.Sum() is > 0 and long unavailable)
        {
            output.WriteLine(Text($"files: {unavailable} unavailable answer(s) ({string.Join(", ", f.Unavailable.Where(static p => p.Value > 0).OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => Text($"{p.Key} {p.Value}")))})"));
        }

        if (s.Calls is { } calls)
        {
            output.WriteLine(calls.Line(s.SteadySeconds));
        }

        output.WriteLine(Text($"first arrivals: live {s.FirstArrivals[DeliveryPaths.Live]}, other paths {s.FirstArrivals.Sum() - s.FirstArrivals[DeliveryPaths.Live]}, duplicates {s.Duplicates.Sum()}"));
        output.WriteLine(Text($"server duplicates: {s.WsDuplicates.Sum()} failing, {s.ReplayBoundRepeats.Sum()} at or below the connection's replay bound (allowed)"));
        if (s.Rev is { } rev)
        {
            for (int phase = 0; phase < RevPhase.Count; phase++)
            {
                Histogram lag = rev.SchedulerLag[phase];
                if (lag.Count > 0)
                {
                    output.WriteLine(Text(
                        $"rev {RevPhase.Names[phase]}: ack p99 fanout {rev.Ack[phase][(int)StreamKind.Fanout].PercentileMs(99):F2} ms, chat {rev.Ack[phase][(int)StreamKind.Chat].PercentileMs(99):F2} ms; generator lag p99 {lag.PercentileMs(99):F2} ms, max {lag.MaxMs:F2} ms; from the write fanout {rev.AckFromWrite[phase][(int)StreamKind.Fanout].PercentileMs(99):F2} ms, chat {rev.AckFromWrite[phase][(int)StreamKind.Chat].PercentileMs(99):F2} ms"));
                }
            }
        }

        if (s.WsRateLimitedInBurst is { } inBurst)
        {
            output.WriteLine(Text(
                $"rate limited: in the burst phase {inBurst.Sum()} (fanout {inBurst[0]}, chat {inBurst[1]}, reaction {inBurst[2]}, edit {inBurst[3]}; counted, not judged), outside it {s.WsRateLimited - inBurst.Sum()} WS + {s.HttpRateLimited} HTTP"));
        }
        foreach (string reason in verdict.InvalidReasons)
        {
            output.WriteLine("INVALID: " + reason);
        }

        foreach (Check check in verdict.Checks.Where(c => !c.Passed))
        {
            output.WriteLine(Text($"FAILED: {check.Name} = {check.Value} (limit {check.Limit})"));
        }

        output.WriteLine(verdict.Passed ? "PASSED" : verdict.Valid ? "FAILED" : "INVALID");
    }

    /// <summary>The M4 file traffic: the upload phase (its windows, uploads, bytes, pace, in flight) and the cut base streams.</summary>
    private static void WriteFiles(Utf8JsonWriter json, RunSummary s, FileSummary f, Thresholds t)
    {
        json.WriteStartObject("files");

        // Every 503 (HTTP) or UNAVAILABLE (the bind's SendMessage) the generator received, by step, both flows together.
        json.WriteStartObject("unavailableAnswers");
        json.WriteNumber("total", f.Unavailable.Values.Sum());
        foreach (string step in FileMetrics.UnavailableSteps)
        {
            json.WriteNumber(step, f.Unavailable.GetValueOrDefault(step));
        }

        json.WriteEndObject();
        json.WriteStartObject("fileMessages");
        json.WriteNumber("failed", f.FileMessageFailures);
        json.WriteNumber("unfinished", f.FileMessagesUnfinished);
        json.WriteNumber("bodyBytes", f.FileBodyBytes);
        WriteDist(json, "uploadTimeMs", f.FileUploadTime);
        json.WriteString("note", "a file message's ack and live delivery are its stream's (streams.fileFanout, streams.fileChat), timed from the moment its uploads were done");
        json.WriteEndObject();
        json.WriteStartObject("uploadPhase");
        json.WriteBoolean("configured", f.HasPhase);
        if (f.HasPhase)
        {
            json.WriteString("nominalFromUtc", f.NominalFromUtc);
            json.WriteString("nominalToUtc", f.NominalToUtc);
            json.WriteString("phaseToUtc", f.PhaseToUtc);
            json.WriteNumber("nominalSeconds", Math.Round(f.NominalSeconds, 1));
            json.WriteNumber("phaseSeconds", Math.Round(f.PhaseSeconds, 1));
            json.WriteString("window", "latencies are cut by intended time: [nominalFrom, phaseTo) is the upload phase, the rest of the steady window is outside it");
            json.WriteNumber("concurrency", f.Concurrency);
            json.WriteNumber("uploadBytes", f.UploadBytes);
            json.WriteNumber("slotBytesPerSecond", f.SlotBytesPerSecond);
            json.WriteNumber("started", f.UploadsStarted);
            json.WriteNumber("bound", f.UploadsBound);
            json.WriteNumber("failed", f.UploadsFailed);
            json.WriteNumber("boundAfterWindow", f.UploadsBoundAfterWindow);
            json.WriteNumber("bodyBytes", f.UploadBodyBytes);
            json.WriteNumber("bytesInNominalWindow", f.UploadBytesInWindow);
            json.WriteNumber("achievedBytesPerSecond", Math.Round(f.AchievedBytesPerSecond));
            json.WriteNumber("targetBytesPerSecond", f.Concurrency * f.SlotBytesPerSecond);
            json.WriteNumber("partsSent", f.PartsSent);
            json.WriteNumber("partsResent", f.PartsResent);
            json.WriteNumber("minInFlight", f.MinInFlight);
            json.WriteStartArray("inFlightMinPerSecond");
            foreach (int value in f.InFlightMinPerSecond)
            {
                json.WriteNumberValue(value == int.MaxValue ? 0 : value);
            }

            json.WriteEndArray();
            WriteNumber(json, "maxReplaceGapMs", f.MaxReplaceGapMs);
            json.WriteNumber("clockSkips", f.ClockSkips);
            json.WriteNumber("clockShortfallBytes", f.ClockShortfallBytes);
            json.WriteNumber("maxClockSkipBytes", f.MaxClockSkipBytes);
            json.WriteStartObject("noFreeSender");
            json.WriteNumber("times", f.SenderIdleEpisodes);
            WriteNumber(json, "seconds", f.SenderIdleSeconds);
            WriteNumber(json, "longestMs", f.MaxSenderIdleMs);
            json.WriteString("note", "a slot that found no welcomed, free chat sender (one time lasts until it found one); the run refuses to start with fewer than twice as many welcomed chat senders as slots");
            json.WriteEndObject();
            WriteDist(json, "uploadDurationMs", f.UploadDuration);
            WriteDist(json, "pacerLatenessMs", f.PacerLateness);
            WriteDist(json, "releaseClockLatenessMs", f.ClockTickLateness);
            UploadLoadDecision decision = DecideUploadLoad(s, f, t);
            json.WriteStartObject("loadDecision");
            json.WriteString("rule", decision.Rule);
            json.WriteString("generator", decision.Generator);
            json.WriteNumber("releaseClockLatenessP99LimitMs", t.MaxReleaseClockLatenessP99Ms);
            WriteNumber(json, "releaseClockLatenessP99Ms", f.ClockTickLateness.P99);
            WriteNumber(json, "releaseClockStallMs", f.ClockStallMs);
            WriteNumber(json, "schedulerLagStallMs", f.SchedulerStallMs);
            WriteNumber(json, "threadPoolStallMs", f.ThreadPoolStallMs);
            WriteNumber(json, "threadPoolLatenessP99Ms", f.ThreadPoolLateness.P99);
            WriteNumber(json, "threadPoolLatenessMaxMs", f.ThreadPoolLateness.Max);
            WriteNumber(json, "stallBoundMs", f.StallBoundMs);
            json.WriteString("stallWindow", "[nominalFrom, phaseTo); a stall is the part of a lateness above 100 ms, each moment counted once; the bound is 0.5 % of the nominal window; the thread pool has its own sum because the upload slots run there");
            json.WriteString("note", "invalid only when the generator was late (M3's saturation rule, the release clock's lateness p99 in the phase over its limit, or any of the three stall sums over its bound) or not measured (the thread-pool probe took no sample in the phase: threadPoolStallMs null); otherwise a symptom of the load (in flight, pace, bound in window) is a failed check named for it; the clock shortfall is reported, not judged");
            json.WriteEndObject();
            json.WriteStartObject("uploadPaceMBps");
            json.WriteNumber("count", f.UploadPaceMBps.Length);
            WriteNumber(json, "min", f.UploadPaceMBps.Length > 0 ? f.UploadPaceMBps[0] : double.NaN);
            WriteNumber(json, "p50", f.UploadPaceMBps.Length > 0 ? f.UploadPaceMBps[f.UploadPaceMBps.Length / 2] : double.NaN);
            WriteNumber(json, "max", f.UploadPaceMBps.Length > 0 ? f.UploadPaceMBps[^1] : double.NaN);
            json.WriteEndObject();
            foreach ((string name, int phase) in new[] { ("inUploadPhase", FileMetrics.InPhase), ("outsideUploadPhase", FileMetrics.Outside) })
            {
                json.WriteStartObject(name);
                WriteDist(json, "fanoutAckMs", f.FanoutAck[phase]);
                WriteDist(json, "fanoutLiveDeliveryMs", f.FanoutLive[phase]);
                WriteDist(json, "chatAckMs", f.ChatAck[phase]);
                WriteDist(json, "chatLiveDeliveryMs", f.ChatLive[phase]);
                json.WriteEndObject();
            }
        }

        json.WriteEndObject();
        json.WriteStartObject("failures");
        foreach ((string reason, long count) in f.Failures.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            json.WriteNumber(reason, count);
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WritePaths(Utf8JsonWriter json, string name, long[] values)
    {
        json.WriteStartObject(name);
        for (int p = 0; p < DeliveryPaths.Count; p++)
        {
            json.WriteNumber(DeliveryPaths.Names[p], values[p]);
        }

        json.WriteEndObject();
    }

    /// <summary>The rev scenario: its configuration, per phase the judged and reported numbers, the changes and /changes.</summary>
    private static void WriteRev(Utf8JsonWriter json, RunSummary s, LoadOptions options, RevMetrics rev)
    {
        json.WriteStartObject("rev");
        json.WriteNumber("reactionRate", options.ReactionRate);
        json.WriteNumber("editRate", options.EditRate);
        if (options.ReactBurstAt is { } at)
        {
            json.WriteNumber("burstAtSeconds", at.TotalSeconds);
            json.WriteNumber("burstWindowSeconds", options.ReactBurstWindow.TotalSeconds);
            json.WriteNumber("burstScheduled", Interlocked.Read(ref rev.BurstScheduled));
        }

        json.WriteStartObject("phases");
        double steady = Math.Max(1, s.SteadySeconds);
        double burstSeconds = rev.BurstToTicks == long.MaxValue ? 0 : (rev.BurstToTicks - rev.BurstFromTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
        double waveSeconds = rev.WaveToTicks == long.MaxValue ? 0 : (rev.WaveToTicks - rev.WaveFromTicks) / (double)System.Diagnostics.Stopwatch.Frequency;
        double[] seconds = [steady - burstSeconds - waveSeconds, burstSeconds, waveSeconds];
        for (int phase = 0; phase < RevPhase.Count; phase++)
        {
            if (seconds[phase] <= 0)
            {
                continue;
            }

            json.WriteStartObject(RevPhase.Names[phase]);
            json.WriteNumber("seconds", Math.Round(seconds[phase], 1));
            json.WriteNumber("sendsAckedPerSecond", Math.Round(Interlocked.Read(ref rev.SendsAcked[phase]) / seconds[phase], 2));
            json.WriteNumber("changesAckedPerSecond", Math.Round(Interlocked.Read(ref rev.ChangesAcked[phase]) / seconds[phase], 2));
            WriteDist(json, "fanoutAckMs", Dist.Of(rev.Ack[phase][(int)StreamKind.Fanout]));
            WriteDist(json, "chatAckMs", Dist.Of(rev.Ack[phase][(int)StreamKind.Chat]));
            WriteDist(json, "fanoutLiveDeliveryMs", Dist.Of(rev.FanoutLive[phase]));
            WriteDist(json, "chatLiveDeliveryMs", Dist.Of(rev.ChatLive[phase]));
            WriteDist(json, "reactionAckMs", Dist.Of(rev.Ack[phase][(int)StreamKind.Reaction]));
            WriteDist(json, "editAckMs", Dist.Of(rev.Ack[phase][(int)StreamKind.Edit]));
            WriteDist(json, "changeLiveDeliveryMs", Dist.Of(rev.ChangeDelivery[phase]));
            WriteDist(json, "generatorLagMs", Dist.Of(rev.SchedulerLag[phase]));
            WriteDist(json, "fanoutAckFromWriteMs", Dist.Of(rev.AckFromWrite[phase][(int)StreamKind.Fanout]));
            WriteDist(json, "chatAckFromWriteMs", Dist.Of(rev.AckFromWrite[phase][(int)StreamKind.Chat]));
            json.WriteNumber("resyncRequired", Interlocked.Read(ref rev.Resyncs[phase]));
            json.WriteEndObject();
        }

        json.WriteEndObject();
        long withArrivals = rev.Changes.Values.Count(static c => Interlocked.Read(ref c.Arrivals) > 0);
        if (s.WsDuplicatesInWave is { } inWave)
        {
            json.WriteStartObject("wireDuplicatesInWave");
            for (int p = 0; p < DeliveryPaths.Count; p++)
            {
                json.WriteNumber(DeliveryPaths.Names[p], inWave[p]);
            }

            json.WriteEndObject();
        }

        json.WriteNumber("changes", rev.Changes.Count);
        json.WriteNumber("changesWithLiveArrivals", withArrivals);
        json.WriteNumber("repeatAcks", Interlocked.Read(ref rev.RepeatAcks));
        json.WriteNumber("changeFrames", Interlocked.Read(ref rev.ChangeFrames));
        json.WriteStartObject("changesReads");
        json.WriteNumber("requests", Interlocked.Read(ref rev.ChangesRequests));
        json.WriteNumber("errors", Interlocked.Read(ref rev.ChangesErrors));
        json.WriteNumber("messages", Interlocked.Read(ref rev.ChangesMessages));
        WriteDist(json, "latencyMs", Dist.Of(rev.ChangesHttp));
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteDist(Utf8JsonWriter json, string name, Dist dist)
    {
        json.WriteStartObject(name);
        json.WriteNumber("count", dist.Count);
        WriteNumber(json, "p50", dist.P50);
        WriteNumber(json, "p99", dist.P99);
        WriteNumber(json, "p999", dist.P999);
        WriteNumber(json, "max", dist.Max);
        json.WriteEndObject();
    }

    private static void WriteNumber(Utf8JsonWriter json, string name, double value, bool round = true)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            json.WriteNull(name);
        }
        else
        {
            json.WriteNumber(name, round ? Math.Round(value, 3) : value);
        }
    }

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
