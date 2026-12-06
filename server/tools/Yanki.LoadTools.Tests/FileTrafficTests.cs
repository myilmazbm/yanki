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

        // The load was not applied: invalid (the run says nothing about the product).
        Assert.Contains(Judge(Held() with { MinInFlight = 9 }).Invalid, static r => r.Contains("in flight", StringComparison.Ordinal));
        Assert.Contains(Judge(Held() with { AchievedBytesPerSecond = 120e6 }).Invalid, static r => r.Contains("MB/s", StringComparison.Ordinal));
        Assert.Contains(Judge(Held() with { UploadsBoundAfterWindow = 1 }).Invalid, static r => r.Contains("window", StringComparison.Ordinal));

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
