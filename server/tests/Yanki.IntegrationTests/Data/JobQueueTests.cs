using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Domain;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// Claim exclusivity, backoff and dead-lettering of the SQL job queue.
/// </summary>
public sealed class JobQueueTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    /// <summary>
    /// The property that lets every worker node poll the same table: 16 claimers draining 200 jobs
    /// hand out each job exactly once, and none of them blocks on another (READPAST).
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Sixteen_concurrent_claimers_take_every_job_exactly_once()
    {
        const int Jobs = 200;
        const int Claimers = 16;

        var queue = fixture.Resolve<IJobQueue>();
        var jobType = NewType("exclusive");

        var enqueued = new HashSet<Guid>();
        for (var i = 0; i < Jobs; i++)
        {
            enqueued.Add(await queue.EnqueueAsync(
                jobType,
                string.Create(CultureInfo.InvariantCulture, $"{{\"i\":{i}}}"),
                cancellationToken: CancellationToken.None));
        }

        Assert.Equal(Jobs, enqueued.Count);

        var claimed = new ConcurrentBag<Guid>();
        var claimedCount = 0;

        await Task.WhenAll(Enumerable.Range(0, Claimers).Select(worker => Task.Run(async () =>
        {
            var emptyRounds = 0;
            while (Volatile.Read(ref claimedCount) < Jobs && emptyRounds < 50)
            {
                var batch = await queue.ClaimAsync(
                    string.Create(CultureInfo.InvariantCulture, $"worker-{worker}"),
                    [jobType],
                    7,
                    CancellationToken.None);

                if (batch.Count == 0)
                {
                    emptyRounds++;
                    continue;
                }

                emptyRounds = 0;
                foreach (var job in batch)
                {
                    Assert.Equal(1, job.Attempts);
                    claimed.Add(job.Id);
                }

                Interlocked.Add(ref claimedCount, batch.Count);
            }
        })));

        var claimedIds = claimed.ToArray();
        Assert.Equal(Jobs, claimedIds.Length);
        Assert.Equal(Jobs, claimedIds.Distinct().Count());
        Assert.True(enqueued.SetEquals(claimedIds));

        var stillPending = await CountAsync(jobType, JobState.Pending);
        Assert.Equal(0, stillPending);
    }

    [RequiresSqlServerFact]
    public async Task Completing_a_job_marks_it_succeeded_and_only_works_once()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var jobType = NewType("complete");

        var id = await queue.EnqueueAsync(jobType, "{}", cancellationToken: CancellationToken.None);
        var claimed = Assert.Single(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));
        Assert.Equal(id, claimed.Id);

        Assert.True(await queue.CompleteAsync(claimed, CancellationToken.None));
        Assert.False(await queue.CompleteAsync(claimed, CancellationToken.None));

        Assert.Equal(1, await CountAsync(jobType, JobState.Succeeded));
        Assert.Empty(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task Failing_backs_off_exponentially_and_then_dead_letters()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var jobType = NewType("backoff");

        var id = await queue.EnqueueAsync(
            jobType, "{}", maxAttempts: 3, cancellationToken: CancellationToken.None);

        // Attempt 1 fails: back to pending, but not before now + 5 s.
        var attempt = Assert.Single(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));
        Assert.Equal(JobState.Pending, await queue.FailAsync(attempt, "boom 1", CancellationToken.None));
        Assert.Empty(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));

        fixture.Clock.Advance(TimeSpan.FromSeconds(6));

        // Attempt 2 fails: pending again, this time behind a 10 s delay.
        attempt = Assert.Single(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));
        Assert.Equal(JobState.Pending, await queue.FailAsync(attempt, "boom 2", CancellationToken.None));
        Assert.Empty(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));

        fixture.Clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Empty(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));

        fixture.Clock.Advance(TimeSpan.FromSeconds(6));

        // Attempt 3 is the last one: the job is dead-lettered instead of rescheduled.
        attempt = Assert.Single(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));
        Assert.Equal(JobState.Dead, await queue.FailAsync(attempt, "boom 3", CancellationToken.None));
        Assert.Empty(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));

        Assert.Equal(1, await CountAsync(jobType, JobState.Dead));

        var lastError = await fixture.ScalarAsync<string>(
            "SELECT j.last_error FROM dbo.jobs AS j WHERE j.id = @id;",
            CancellationToken.None,
            new SqlParameter("@id", id));
        Assert.Equal("boom 3", lastError);
    }

    [RequiresSqlServerFact]
    public async Task A_dedupe_key_collapses_repeated_enqueues_while_the_job_is_alive()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var jobType = NewType("dedupe");
        var key = "ad-sync:" + Guid.NewGuid().ToString("N");

        var first = await queue.EnqueueAsync(jobType, "{}", dedupeKey: key, cancellationToken: CancellationToken.None);
        var second = await queue.EnqueueAsync(jobType, "{}", dedupeKey: key, cancellationToken: CancellationToken.None);
        Assert.Equal(first, second);

        // Concurrent enqueues collapse too: the unique filtered index is the arbiter.
        var racing = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            queue.EnqueueAsync(jobType, "{}", dedupeKey: key, cancellationToken: CancellationToken.None))));
        Assert.Single(racing.Distinct());
        Assert.Equal(first, racing[0]);

        // Once the job is finished the key is free again.
        var claim = Assert.Single(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));
        Assert.True(await queue.CompleteAsync(claim, CancellationToken.None));

        var third = await queue.EnqueueAsync(jobType, "{}", dedupeKey: key, cancellationToken: CancellationToken.None);
        Assert.NotEqual(first, third);
    }

    /// <summary>
    /// Completing by key takes only a pending job: one a worker holds stays its own (its claim completes it), and the
    /// completed one is never handed out.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Completing_by_key_takes_a_pending_job_and_leaves_a_claimed_one()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var jobType = NewType("by-key");
        var pendingKey = "by-key:" + Guid.NewGuid().ToString("N");
        var claimedKey = "by-key:" + Guid.NewGuid().ToString("N");

        var pending = await queue.EnqueueAsync(jobType, "{}", dedupeKey: pendingKey, cancellationToken: CancellationToken.None);
        Assert.True(await queue.CompletePendingAsync(pendingKey, CancellationToken.None));
        Assert.Equal(JobState.Succeeded, await StateAsync(pending));
        Assert.False(await queue.CompletePendingAsync(pendingKey, CancellationToken.None));
        Assert.Empty(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));

        await queue.EnqueueAsync(jobType, "{}", dedupeKey: claimedKey, cancellationToken: CancellationToken.None);
        var claim = Assert.Single(await queue.ClaimAsync("w", [jobType], 10, CancellationToken.None));
        Assert.False(await queue.CompletePendingAsync(claimedKey, CancellationToken.None));
        Assert.Equal(JobState.Running, await StateAsync(claim.Id));
        Assert.True(await queue.CompleteAsync(claim, CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task Claims_of_a_dead_worker_are_requeued_once_they_go_stale()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var jobType = NewType("stale");

        var id = await queue.EnqueueAsync(jobType, "{}", maxAttempts: 2, cancellationToken: CancellationToken.None);
        var dying = Assert.Single(await queue.ClaimAsync("dying-worker", [jobType], 10, CancellationToken.None));

        // The claim is fresh, so the sweep leaves it alone. (The count is deliberately not asserted:
        // the sweep is table-wide and other tests in this class share the database.)
        await queue.RequeueStaleAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(JobState.Running, await StateAsync(id));

        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await queue.RequeueStaleAsync(TimeSpan.FromMinutes(1), CancellationToken.None) >= 1);
        Assert.Equal(JobState.Pending, await StateAsync(id));

        var reclaimed = Assert.Single(await queue.ClaimAsync("healthy-worker", [jobType], 10, CancellationToken.None));
        Assert.Equal(id, reclaimed.Id);

        // Requeue does not reset attempts, so a poison job still reaches its dead-letter.
        Assert.Equal(2, reclaimed.Attempts);

        // The dying worker's claim is fenced off: its late Complete does not touch the new attempt.
        Assert.False(await queue.CompleteAsync(dying, CancellationToken.None));
        Assert.Equal(JobState.Running, await StateAsync(id));

        // The healthy worker dies too, on the last allowed attempt: the sweep dead-letters the job.
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await queue.RequeueStaleAsync(TimeSpan.FromMinutes(1), CancellationToken.None) >= 1);
        Assert.Equal(JobState.Dead, await StateAsync(id));
    }

    /// <summary>
    /// M4 T13: a type's own staleness window releases that type's stale claims and no other type's, however old.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_typed_sweep_releases_only_its_own_type()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var scan = NewType("scan");
        var other = NewType("other");

        var scanId = await queue.EnqueueAsync(scan, "{}", cancellationToken: CancellationToken.None);
        var otherId = await queue.EnqueueAsync(other, "{}", cancellationToken: CancellationToken.None);
        Assert.Equal(2, (await queue.ClaimAsync("worker", [scan, other], 10, CancellationToken.None)).Count);

        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await queue.RequeueStaleAsync(scan, TimeSpan.FromMinutes(5), CancellationToken.None));

        Assert.Equal(JobState.Pending, await StateAsync(scanId));
        Assert.Equal(JobState.Running, await StateAsync(otherId));
    }

    /// <summary>
    /// A live worker renews its claims (M4, the scan job): a renewed claim is released by neither sweep, the renewal is
    /// fenced like Complete (attempts) and on the worker, and a lost claim's renewal returns false and changes nothing.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_renewed_claim_is_not_released_and_a_lost_one_is_not_renewed()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var jobType = NewType("renew");

        var id = await queue.EnqueueAsync(jobType, "{}", cancellationToken: CancellationToken.None);
        var claim = Assert.Single(await queue.ClaimAsync("w1", [jobType], 10, CancellationToken.None));

        fixture.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(await queue.RenewAsync(claim, "w1", CancellationToken.None));
        fixture.Clock.Advance(TimeSpan.FromMinutes(2)); // six minutes after the claim, two after its renewal
        Assert.Equal(0, await queue.RequeueStaleAsync(jobType, TimeSpan.FromMinutes(5), CancellationToken.None));
        await queue.RequeueStaleAsync(TimeSpan.FromMinutes(5), CancellationToken.None); // table-wide: the count is shared
        Assert.Equal(JobState.Running, await StateAsync(id));

        // Fenced on the worker and on the attempt: neither another worker nor another attempt renews it.
        var row = await RowAsync(id);
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(await queue.RenewAsync(claim, "w2", CancellationToken.None));
        Assert.False(await queue.RenewAsync(claim with { Attempts = claim.Attempts + 1 }, "w1", CancellationToken.None));
        Assert.Equal(row, await RowAsync(id));

        // Not renewed any more: the sweep releases it, another worker takes it, and the lost claim changes nothing.
        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await queue.RequeueStaleAsync(jobType, TimeSpan.FromMinutes(5), CancellationToken.None));
        row = await RowAsync(id);
        Assert.False(await queue.RenewAsync(claim, "w1", CancellationToken.None));
        Assert.Equal(row, await RowAsync(id));
        var taken = Assert.Single(await queue.ClaimAsync("w2", [jobType], 10, CancellationToken.None));
        Assert.Equal(2, taken.Attempts);
        row = await RowAsync(id);
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(await queue.RenewAsync(claim, "w1", CancellationToken.None));
        Assert.Equal(row, await RowAsync(id));
        Assert.True(await queue.RenewAsync(taken, "w2", CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task Claiming_respects_the_type_filter_and_the_scheduled_time()
    {
        var queue = fixture.Resolve<IJobQueue>();
        var wanted = NewType("wanted");
        var other = NewType("other");
        var now = fixture.Clock.GetUtcNow();

        await queue.EnqueueAsync(other, "{}", cancellationToken: CancellationToken.None);
        var later = await queue.EnqueueAsync(
            wanted, "{}", runAt: now.AddMinutes(10), cancellationToken: CancellationToken.None);
        var due = await queue.EnqueueAsync(wanted, "{}", cancellationToken: CancellationToken.None);

        var claimed = Assert.Single(await queue.ClaimAsync("w", [wanted], 10, CancellationToken.None));
        Assert.Equal(due, claimed.Id);

        fixture.Clock.Advance(TimeSpan.FromMinutes(11));
        var claimedLater = Assert.Single(await queue.ClaimAsync("w", [wanted], 10, CancellationToken.None));
        Assert.Equal(later, claimedLater.Id);
    }

    private async Task<JobState> StateAsync(Guid id) =>
        (JobState)await fixture.ScalarAsync<byte>(
            "SELECT j.state FROM dbo.jobs AS j WHERE j.id = @id;",
            CancellationToken.None,
            new SqlParameter("@id", id));

    /// <summary>What a renewal could change on the row: state, attempts, worker, claim time, update time.</summary>
    private async Task<string?> RowAsync(Guid id) =>
        await fixture.ScalarAsync<string>(
            "SELECT CONCAT(j.state, N'|', j.attempts, N'|', j.locked_by, N'|', CONVERT(nvarchar(30), j.locked_at, 126), N'|', CONVERT(nvarchar(30), j.updated_at, 126)) FROM dbo.jobs AS j WHERE j.id = @id;",
            CancellationToken.None,
            new SqlParameter("@id", id));

    private static string NewType(string prefix) =>
        prefix + "-" + Guid.NewGuid().ToString("N")[..8];

    private Task<int> CountAsync(string jobType, JobState state) =>
        fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.jobs AS j WHERE j.type = @type AND j.state = @state;",
            CancellationToken.None,
            new SqlParameter("@type", jobType),
            new SqlParameter("@state", (byte)state));
}
