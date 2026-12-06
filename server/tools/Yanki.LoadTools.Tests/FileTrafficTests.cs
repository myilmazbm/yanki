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
            (Held() with { ClockShortfallBytes = 2_000_000 }, "files.upload.clockShortfallBytes"),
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
