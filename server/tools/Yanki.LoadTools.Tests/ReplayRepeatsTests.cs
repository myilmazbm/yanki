using System.Text.Json;
using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// docs/protocol.md "Kapı ve tampon": a live event at or below a conversation's replay bound may arrive once more after its
/// gate opened. The generator counts that repeat apart and fails no run for it; every other server duplicate still fails.
/// </summary>
public sealed class ReplayRepeatsTests
{
    private static readonly Guid C = Guid.Parse("0190f5b4-0000-7000-8000-0000000000c1");
    private static readonly Guid D = Guid.Parse("0190f5b4-0000-7000-8000-0000000000d1");

    [Fact]
    public void A_live_repeat_at_or_below_the_connections_own_bound_is_expected_before_or_after_its_ReplayComplete()
    {
        var repeats = new ReplayRepeats();
        repeats.Welcome(resumed: true);

        // C's gate opened while D still replays: the repeat comes before the ReplayComplete and waits for it.
        Assert.Equal(RepeatVerdict.Pending, repeats.Repeat(C, 11, DeliveryPaths.LiveDuringReplay, 1, replaying: true));
        Assert.Equal(RepeatVerdict.Pending, repeats.Repeat(C, 13, DeliveryPaths.GapFill, 2, replaying: true));
        var decided = new List<DecidedRepeat>();
        repeats.ReplayComplete([(C, 12L)], _ => true, decided);
        Assert.Equal(
            [new DecidedRepeat(DeliveryPaths.LiveDuringReplay, 1, RepeatVerdict.Expected), new DecidedRepeat(DeliveryPaths.GapFill, 2, RepeatVerdict.Failure)],
            decided);

        // After it: at the bound expected, above it a failure.
        Assert.Equal(RepeatVerdict.Expected, repeats.Repeat(C, 12, DeliveryPaths.Live, 3, replaying: false));
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 14, DeliveryPaths.Live, 4, replaying: false));

        // The next connection has its own bounds: the old one allows nothing there.
        decided.Clear();
        repeats.End(decided);
        Assert.Empty(decided);
        repeats.Welcome(resumed: false);
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 10, DeliveryPaths.Live, 5, replaying: false));
    }

    [Fact]
    public void An_early_repeat_at_or_below_what_the_replay_sent_is_decided_on_arrival()
    {
        var repeats = new ReplayRepeats();
        var decided = new List<DecidedRepeat>();

        // The connection ends without a ReplayComplete: the repeat of a replayed seq was allowed when it came.
        repeats.Welcome(resumed: true);
        repeats.Replayed(C, 11);
        repeats.Replayed(C, 12);
        Assert.Equal(RepeatVerdict.Expected, repeats.Repeat(C, 11, DeliveryPaths.LiveDuringReplay, 1, replaying: true));
        Assert.Equal(RepeatVerdict.Pending, repeats.Repeat(C, 13, DeliveryPaths.LiveDuringReplay, 2, replaying: true));
        repeats.End(decided);
        Assert.Equal([new DecidedRepeat(DeliveryPaths.LiveDuringReplay, 2, RepeatVerdict.Failure)], decided);

        // A ResyncRequired{full} follows and the ReplayComplete applies no cursor: what was decided stays decided.
        repeats.Welcome(resumed: true);
        repeats.Replayed(C, 12);
        Assert.Equal(RepeatVerdict.Expected, repeats.Repeat(C, 12, DeliveryPaths.GapFill, 3, replaying: true));
        decided.Clear();
        repeats.ReplayComplete([(C, 12L)], _ => false, decided);
        Assert.Empty(decided);

        // Once C left the replay (a ResyncRequired named it), a replayed seq no longer proves a bound.
        repeats.Welcome(resumed: true);
        repeats.Replayed(C, 12);
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 12, DeliveryPaths.Live, 4, replaying: false));
    }

    [Fact]
    public void The_one_repeat_is_per_connection()
    {
        var repeats = new ReplayRepeats();
        var decided = new List<DecidedRepeat>();
        repeats.Welcome(resumed: true);
        repeats.ReplayComplete([(C, 12L)], _ => true, decided);
        Assert.Equal(RepeatVerdict.Expected, repeats.Repeat(C, 11, DeliveryPaths.Live, 1, replaying: false));
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 11, DeliveryPaths.Live, 2, replaying: false));

        // A back-to-back reconnect: the next connection's gate may let seq 11 through once more.
        repeats.End(decided);
        repeats.Welcome(resumed: true);
        repeats.ReplayComplete([(C, 12L)], _ => true, decided);
        Assert.Equal(RepeatVerdict.Expected, repeats.Repeat(C, 11, DeliveryPaths.Live, 3, replaying: false));
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 11, DeliveryPaths.GapFill, 4, replaying: false));
        Assert.Empty(decided);
    }

    [Fact]
    public void Every_other_repeat_stays_a_failure()
    {
        var repeats = new ReplayRepeats();
        repeats.Welcome(resumed: true);
        var decided = new List<DecidedRepeat>();

        // A conversation this connection did not replay (outside the resume set, or named by a ResyncRequired first).
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(D, 5, DeliveryPaths.Live, 1, replaying: false));
        Assert.Equal(RepeatVerdict.Pending, repeats.Repeat(C, 5, DeliveryPaths.Live, 2, replaying: true));
        repeats.ReplayComplete([(C, 12L), (D, 12L)], _ => false, decided);
        Assert.Equal([new DecidedRepeat(DeliveryPaths.Live, 2, RepeatVerdict.Failure)], decided);
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 6, DeliveryPaths.Live, 3, replaying: false));

        // Below the bound, but not a live-path copy: a second replay or a rebroadcast is what it was.
        repeats.Welcome(resumed: true);
        decided.Clear();
        repeats.ReplayComplete([(C, 12L)], _ => true, decided);
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 7, DeliveryPaths.Replay, 4, replaying: false));
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 8, DeliveryPaths.Rebroadcast, 5, replaying: false));

        // A third delivery: the seq had its one repeat already (here the rebroadcast).
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 8, DeliveryPaths.Live, 6, replaying: false));
        Assert.Equal(RepeatVerdict.Expected, repeats.Repeat(C, 9, DeliveryPaths.Live, 7, replaying: false));
        Assert.Equal(RepeatVerdict.Failure, repeats.Repeat(C, 9, DeliveryPaths.GapFill, 8, replaying: false));

        // A connection that ends before its ReplayComplete allowed nothing.
        repeats.Welcome(resumed: true);
        Assert.Equal(RepeatVerdict.Pending, repeats.Repeat(C, 10, DeliveryPaths.CatchUp, 9, replaying: true));
        decided.Clear();
        repeats.End(decided);
        Assert.Equal([new DecidedRepeat(DeliveryPaths.CatchUp, 9, RepeatVerdict.Failure)], decided);
        Assert.Equal(0, repeats.PendingCount);
    }

    [Fact]
    public void The_report_prints_both_numbers_and_only_the_failing_one_fails_the_run()
    {
        LoadOptions options = LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws", "--min-steady", "1s"], TextWriter.Null)!;
        var metrics = new RunMetrics("run-1");
        metrics.Repeat(DeliveryPaths.Live, metrics.StartedTicks, RepeatVerdict.Expected);
        metrics.Repeat(DeliveryPaths.GapFill, metrics.StartedTicks, RepeatVerdict.Expected);
        Assert.Equal(0, metrics.WsDuplicates.Sum());
        Assert.Equal(0, metrics.WireDuplicates.Counts.Sum(static p => p.Sum()));
        Assert.Equal(2, metrics.ReplayBoundRepeatTimeline.Counts.Sum(static p => p.Sum()));

        var allowed = new RunSummary { Users = 1, ReplayBoundRepeats = [.. metrics.ReplayBoundRepeats] };
        Assert.All(DuplicateChecks(allowed), c => Assert.True(c.Passed, c.Name));

        metrics.Repeat(DeliveryPaths.Live, metrics.StartedTicks, RepeatVerdict.Failure);
        RunSummary failing = allowed with { WsDuplicates = [.. metrics.WsDuplicates] };
        Assert.Contains(DuplicateChecks(failing), c => c.Name == "duplicates.live" && !c.Passed);

        using var report = new MemoryStream();
        LoadReport.Write(failing, options, LoadReport.Evaluate(failing, options), report);
        using JsonDocument document = JsonDocument.Parse(report.ToArray());
        JsonElement delivery = document.RootElement.GetProperty("delivery");
        Assert.Equal(1, delivery.GetProperty("replayBoundRepeats").GetProperty("live").GetInt64());
        Assert.Equal(1, delivery.GetProperty("replayBoundRepeats").GetProperty("gapFill").GetInt64());
        Assert.Equal(1, delivery.GetProperty("serverDuplicates").GetProperty("live").GetInt64());

        IEnumerable<Check> DuplicateChecks(RunSummary summary) =>
            LoadReport.Evaluate(summary, options).Checks.Where(static c => c.Name.StartsWith("duplicates.", StringComparison.Ordinal));
    }
}
