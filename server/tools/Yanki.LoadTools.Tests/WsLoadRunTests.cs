#pragma warning disable CS0436 // LoadSessionTokens is compiled into this project and into both tools on purpose.
using System.Text;
using Yanki.Seed;
using Yanki.Tools.Shared;
using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The generator end to end against <see cref="FakeChatServer"/>: the codec matches the wire contract, every
/// delivery is counted once and on its path, the ledger it writes is the one <c>yanki-seed audit</c> reads, and a
/// breached threshold turns into a non-zero exit code. Timing numbers are not asserted (the machine is shared).
/// </summary>
public sealed class WsLoadRunTests
{
    private const int Users = 12;

    [Fact]
    public async Task A_small_fanout_run_counts_every_delivery_live_and_the_audit_finds_nothing_missing()
    {
        byte[] secret = Encoding.UTF8.GetBytes(new string('k', LoadSessionTokens.MinimumSecretLength));
        var users = new Dictionary<string, Guid>();
        for (int i = 0; i < Users; i++)
        {
            users[LoadSessionTokens.DeriveToken(secret, i)] = Guid.NewGuid();
        }

        await using var server = new FakeChatServer(users, "load-1k-0");
        string[] args =
        [
            "--endpoints", $"ws://127.0.0.1:{server.Port}/ws",
            "--users", Users.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--ramp", "100",
            "--warmup", "500ms",
            "--duration", "2s",
            "--settle", "500ms",
            "--min-steady", "2s",
            "--fanout-channel", "load-1k-0",
            "--fanout-rate", "50",
            "--fanout-senders", "4",
        ];
        LoadOptions options = LoadOptions.Parse(args, TextWriter.Null)!;
        var runner = new LoadRunner(options, TextWriter.Null);

        RunSummary summary = await runner.RunAsync(secret, CancellationToken.None);

        Assert.Equal(Users, summary.Synced);
        Assert.NotNull(summary.Fanout);
        Assert.Equal(100, summary.Fanout!.Acked, tolerance: 2);
        Assert.Equal(0, summary.Duplicates.Sum());
        Assert.Equal(summary.FirstArrivals[DeliveryPaths.Live], summary.FirstArrivals.Sum());
        Assert.Equal(0, summary.IdMismatches);
        Assert.Equal(summary.Fanout.Acked * Users, summary.Fanout.LiveDelivery.Count);

        // The ledger round trip: what wsload writes, the seed's audit reads and finds complete.
        string path = Path.Combine(Path.GetTempPath(), $"wsload-ledger-{Guid.NewGuid():N}.json");
        try
        {
            await using (FileStream file = File.Create(path))
            {
                LedgerFile.Write(runner.Metrics, runner.Clients, file);
            }

            Ledger ledger = await LedgerAudit.ReadAsync(path, CancellationToken.None);
            var sql = server.Messages.Select(m => new LedgerAudit.SqlMessage(server.Channel, m.Key, m.Value, DateTime.UtcNow)).ToList();
            var members = new Dictionary<Guid, List<(Guid User, long VisibleFrom)>>
            {
                [server.Channel] = [.. users.Values.Select(u => (u, 1L))],
            };
            AuditResult audit = LedgerAudit.Compare(ledger, sql, members, new AuditOptions(TimeSpan.Zero, null, [], null, null), DateTime.MinValue);

            Assert.Equal(sql.Count * Users, audit.Expected);
            Assert.True(audit.Passed, $"missing {audit.Missing}, mismatches {audit.IdMismatches}, phantoms {audit.Phantoms}");

            // One recipient that lost one message: the audit must see it.
            LedgerClient first = ledger.Clients[0];
            LedgerConversation channel = first.Conversations.Single();
            var damaged = ledger with
            {
                Clients = [first with { Conversations = [channel with { Contig = channel.Contig - 1 }] }, .. ledger.Clients.Skip(1)],
            };
            Assert.Equal(1, LedgerAudit.Compare(damaged, sql, members, new AuditOptions(TimeSpan.Zero, null, [], null, null), DateTime.MinValue).Missing);
        }
        finally
        {
            File.Delete(path);
        }

        // The zero checks hold on a clean run (timing checks are not asserted on a shared machine).
        Verdict verdict = LoadReport.Evaluate(summary, options);
        Assert.All(
            verdict.Checks.Where(c => c.Name.StartsWith("duplicates.", StringComparison.Ordinal) || c.Name is "delivery.unknownPath" or "recovery.syncFailures" or "fanout.timeouts" or "delivery.steadyOffLiveShare"),
            c => Assert.True(c.Passed, c.Name));

        // An impossible threshold fails the run with a non-zero exit code.
        Verdict strict = LoadReport.Evaluate(summary, options with { Thresholds = options.Thresholds with { FanoutP99Ms = 0.000_001 } });
        Assert.NotEqual(0, strict.ExitCode);
        Assert.Contains(strict.Checks, c => c.Name == "fanout.liveDelivery.p99Ms" && !c.Passed);
    }

    [Fact]
    public void Port_exhaustion_or_a_missed_rate_invalidates_the_run()
    {
        LoadOptions options = LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws", "--min-steady", "1s"], TextWriter.Null)!;
        var fine = new RunSummary
        {
            Users = 1,
            Synced = 1,
            ConnectionsMinSteady = 1,
            SteadySeconds = 60,
            CpuPercentOfAllotted = 1,
            AllottedCores = 1,
            Fanout = new StreamSummary { Name = "fanout", TargetRate = 200, AchievedRate = 199 },
        };

        Assert.True(LoadReport.Evaluate(fine, options).Valid);
        Assert.Equal(3, LoadReport.Evaluate(fine with { PortExhaustionErrors = 1 }, options).ExitCode);
        Assert.Equal(3, LoadReport.Evaluate(fine with { Fanout = fine.Fanout with { AchievedRate = 190 } }, options).ExitCode);

        // Plan §1.3 item 3: one off-live first arrival in ten thousand passes, two fail.
        long[] Arrivals(long offLive) => [10_000 - offLive, 0, 0, offLive, 0, 0, 0, 0];
        Assert.True(OffLiveCheck(fine with { SteadyFirstArrivals = Arrivals(1) }).Passed);
        Assert.False(OffLiveCheck(fine with { SteadyFirstArrivals = Arrivals(2) }).Passed);

        // The report prints a failed share as it is, not rounded to 0.
        RunSummary failing = fine with { SteadyFirstArrivals = Arrivals(2) };
        using var report = new MemoryStream();
        LoadReport.Write(failing, options, LoadReport.Evaluate(failing, options), report);
        using var document = System.Text.Json.JsonDocument.Parse(report.ToArray());
        System.Text.Json.JsonElement written = document.RootElement.GetProperty("checks").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "delivery.steadyOffLiveShare");
        Assert.Equal(0.0002, written.GetProperty("value").GetDouble(), 10);

        Check OffLiveCheck(RunSummary summary) =>
            LoadReport.Evaluate(summary, options).Checks.Single(c => c.Name == "delivery.steadyOffLiveShare");
    }
}
