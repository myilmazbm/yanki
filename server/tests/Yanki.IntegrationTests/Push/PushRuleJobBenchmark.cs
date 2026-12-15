using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;
using Yanki.Core.Data;
using Yanki.Data;
using Yanki.Data.Jobs;
using Yanki.IntegrationTests.Data;
using Yanki.Push.Rule;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (P47 a) diagnostic numbers: the push rule's own job statements in one minute of an idle cluster of two api nodes,
/// with the roll of before P47 a (complete the row, enqueue a successor, claim it) and the roll of now (put the row back,
/// claim it). One minute is what the worker does in it: the owner reads its clock offset and rolls twice and renews ten
/// times; the other node offers thirty times (release a stale claim of the type, enqueue with the single-flight key,
/// claim). The rule's passes (every 250 ms) are the same code before and after and are not part of it. Runs only with
/// <c>YANKI_BENCH=1</c>; prints its numbers. Server cost is read from <c>sys.dm_exec_query_stats</c> for the plans of this
/// class's own database only, as deltas around each minute; nothing else runs in it.
/// </summary>
public sealed class PushRuleJobBenchmark(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task Push_rule_job_idle_minute()
    {
        if (!Enabled)
        {
            return;
        }

        output.WriteLine($"database {fixture.DatabaseName}, {Environment.ProcessorCount} logical processors");

        // Warm both shapes once (plans compiled), then before, now, before, now.
        await MinuteAsync(putBack: false, report: false);
        await MinuteAsync(putBack: true, report: false);
        for (int round = 0; round < 2; round++)
        {
            await MinuteAsync(putBack: false, report: true);
            await MinuteAsync(putBack: true, report: true);
        }
    }

    private async Task MinuteAsync(bool putBack, bool report)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = new SqlJobQueue(fixture.Resolve<SqlConnectionSource>(), clock);
        var source = new SqlPushRuleSource(fixture.Resolve<SqlConnectionSource>());
        string type = "push-rule-bench-" + Guid.NewGuid().ToString("N")[..8];
        string[] types = [type];
        Guid cursor = Guid.CreateVersion7();

        // The owner holds the job, as after an offer.
        await queue.EnqueueAsync(type, "{}", dedupeKey: type, maxAttempts: 1_000, cancellationToken: Ct);
        ClaimedJob claim = Assert.Single(await queue.ClaimAsync("bench-owner", types, 1, Ct));

        (long reads, long cpu, long execs) before = await TotalsAsync();
        long started = Stopwatch.GetTimestamp();
        for (int second = 1; second <= 60; second++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (second % 30 == 0)
            {
                TimeSpan offset = await PushRuleEngine.ReadClockOffsetAsync(source, clock, Ct);
                string payload = PushRuleWorker.WriteState(cursor, [], clock.GetUtcNow(), offset);
                claim = putBack
                    ? Assert.IsType<ClaimedJob>(await PushRuleWorker.RollJobAsync(queue, claim, payload, clock.GetUtcNow(), "bench-owner", Ct))
                    : await OldRollAsync(queue, claim, payload, types);
            }
            else if (second % 5 == 0)
            {
                Assert.True(await queue.RenewAsync(claim, "bench-owner", Ct));
            }

            if (second % 2 == 0)
            {
                await queue.RequeueStaleAsync(type, PushRuleWorker.StaleClaim, Ct);
                await queue.EnqueueAsync(type, "{}", dedupeKey: type, maxAttempts: 1_000, cancellationToken: Ct);
                Assert.Empty(await queue.ClaimAsync("bench-other", types, 1, Ct));
            }
        }

        double wall = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        (long reads, long cpu, long execs) after = await TotalsAsync();
        int rows = await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.jobs WHERE type = @type;", Ct, new SqlParameter("@type", type));
        if (report)
        {
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"push rule job, {(putBack ? "now (put back)" : "before (complete + enqueue)")}, two api nodes, one simulated minute: {after.execs - before.execs} statements, {after.reads - before.reads} logical reads, {(after.cpu - before.cpu) / 1000.0:F1} ms server CPU, {wall:F0} ms wall (sequential); rows of the type after it: {rows}"));
        }

        await fixture.ScalarAsync<int>("DELETE FROM dbo.jobs WHERE type = @type; SELECT @@ROWCOUNT;", Ct, new SqlParameter("@type", type));
    }

    /// <summary>The roll before P47 a, as PushRuleWorker.RollAsync wrote it.</summary>
    private static async Task<ClaimedJob> OldRollAsync(SqlJobQueue queue, ClaimedJob claim, string payload, string[] types)
    {
        Assert.True(await queue.CompleteAsync(claim, Ct));
        await queue.EnqueueAsync(claim.JobType, payload, dedupeKey: claim.JobType, maxAttempts: 1_000, cancellationToken: Ct);
        return Assert.Single(await queue.ClaimAsync("bench-owner", types, 1, Ct));
    }

    /// <summary>The cumulative cost of every cached statement of this database (and only of it).</summary>
    private async Task<(long Reads, long Cpu, long Execs)> TotalsAsync()
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT ISNULL(SUM(qs.total_logical_reads), 0), ISNULL(SUM(qs.total_worker_time), 0), ISNULL(SUM(qs.execution_count), 0)
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = 'dbid' AND CONVERT(int, pa.value) = DB_ID()
              AND qs.sql_handle NOT IN (SELECT r.sql_handle FROM sys.dm_exec_requests AS r WHERE r.session_id = @@SPID);
            """,
            connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        return (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
    }
}
