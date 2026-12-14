using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Data;
using Yanki.Data;
using Yanki.Data.Jobs;
using Yanki.IntegrationTests.Data;
using Yanki.Push.Rule;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (P33 b, P39 a): how long the push rule's job was without an owner is read in SQL Server's time from the previous
/// owner's last renewal, in the statement that claims the job, and corrected by the clock offset the previous owner wrote
/// into it. Each node here is the real job queue with a clock of its own; the time that passes while a node is dead is
/// the row's stamps moved back (SQL Server's clock does not wait for a test).
/// </summary>
public sealed class PushRuleHandOverTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task An_owner_that_dies_just_before_a_roll_is_followed_from_its_cursor_by_the_node_that_releases_it()
    {
        // The owner wrote the job 55 s ago and last renewed it 25 s ago, then died just before its roll. Measured from the
        // write (before P39 a) this was 55 s of the 60; from the last renewal it is 25 s.
        Rule rule = await RuleAsync(TimeSpan.Zero);
        await rule.DieAsync(lastRenewalAgo: TimeSpan.FromSeconds(25));

        PushRuleWorker.RuleStart start = await TakeAsync(rule.Type, TimeSpan.Zero, released: true);

        Assert.False(start.StartedFromNow);
        Assert.Equal(rule.Cursor, start.After);
        Assert.Equal(new[] { (rule.Call, rule.User) }, start.Ringing);
        AssertAbout(TimeSpan.FromSeconds(25), start.Unowned);
    }

    [RequiresSqlServerFact]
    public async Task A_job_nobody_owned_for_two_minutes_starts_from_now_and_drops_the_handed_over_rings()
    {
        // An owner died and no api node ran for two minutes: the release keeps the last renewal.
        Rule died = await RuleAsync(TimeSpan.Zero);
        await died.DieAsync(lastRenewalAgo: TimeSpan.FromMinutes(2));
        PushRuleWorker.RuleStart start = await TakeAsync(died.Type, TimeSpan.Zero, released: true);
        Assert.True(start.StartedFromNow);
        Assert.Null(start.After);
        Assert.Empty(start.Ringing);

        // An owner handed the job over and push was off for two minutes: the hand-over's write is the measure.
        Rule handed = await RuleAsync(TimeSpan.Zero);
        await handed.HandOverAsync(ago: TimeSpan.FromMinutes(2));
        start = await TakeAsync(handed.Type, TimeSpan.Zero, released: false);
        Assert.True(start.StartedFromNow);
        Assert.Empty(start.Ringing);
    }

    [RequiresSqlServerFact]
    public async Task A_node_clock_a_minute_off_changes_nothing()
    {
        // The dying owner's clock is a minute behind SQL Server's (its stamps read 85 s old), the node that takes over a
        // minute ahead: the job was without an owner for 25 s, as above, and the rule continues.
        Rule rule = await RuleAsync(TimeSpan.FromMinutes(-1));
        await rule.DieAsync(lastRenewalAgo: TimeSpan.FromSeconds(25));

        PushRuleWorker.RuleStart start = await TakeAsync(rule.Type, TimeSpan.FromMinutes(1), released: true);

        Assert.False(start.StartedFromNow);
        Assert.Equal(rule.Cursor, start.After);
        Assert.Equal(new[] { (rule.Call, rule.User) }, start.Ringing);
        AssertAbout(TimeSpan.FromSeconds(25), start.Unowned);
    }

    /// <summary>A node: the real queue on a clock <paramref name="offset"/> from this machine's (SQL Server's) clock.</summary>
    private (SqlJobQueue Queue, FakeTimeProvider Clock) Node(TimeSpan offset)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow + offset);
        return (new SqlJobQueue(fixture.Resolve<SqlConnectionSource>(), clock), clock);
    }

    /// <summary>An owner that claimed the rule's job (a type of this test's own) with a cursor and a handed-over ring.</summary>
    private async Task<Rule> RuleAsync(TimeSpan offset)
    {
        (SqlJobQueue queue, FakeTimeProvider clock) = Node(offset);
        var source = new SqlPushRuleSource(fixture.Resolve<SqlConnectionSource>());
        string type = "push-rule-test-" + Guid.NewGuid().ToString("N")[..8];
        var rule = new Rule(fixture, queue, type, Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid());

        // The offset as the owner reads it before it writes the job (the roll), then the roll's claim and a renewal.
        TimeSpan measured = await PushRuleEngine.ReadClockOffsetAsync(source, clock, Ct);
        AssertAbout(offset, measured);
        string payload = PushRuleWorker.WriteState(rule.Cursor, [(rule.Call, rule.User)], clock.GetUtcNow(), measured);
        await queue.EnqueueAsync(type, payload, dedupeKey: type, maxAttempts: 1_000, cancellationToken: Ct);
        rule.Claim = Assert.Single(await queue.ClaimAsync("node-a", [type], 1, Ct));
        Assert.True(await queue.RenewAsync(rule.Claim, "node-a", Ct));
        return rule;
    }

    /// <summary>What a node does when it offers (PushRuleWorker.TryTakeAsync): release a stale claim, claim, start.</summary>
    private async Task<PushRuleWorker.RuleStart> TakeAsync(string type, TimeSpan offset, bool released)
    {
        (SqlJobQueue queue, _) = Node(offset);
        Assert.Equal(released ? 1 : 0, await queue.RequeueStaleAsync(type, PushRuleWorker.StaleClaim, Ct));
        ClaimedJob claim = Assert.Single(await queue.ClaimAsync("node-b", [type], 1, Ct));
        return PushRuleWorker.StartOf(claim);
    }

    /// <summary>Within the time a test's few statements take.</summary>
    private static void AssertAbout(TimeSpan expected, TimeSpan? actual)
    {
        Assert.NotNull(actual);
        Assert.InRange(actual.Value, expected - TimeSpan.FromSeconds(1), expected + TimeSpan.FromSeconds(3));
    }

    private sealed class Rule(YankiDatabaseFixture fixture, SqlJobQueue queue, string type, Guid cursor, Guid call, Guid user)
    {
        public string Type => type;

        public Guid Cursor => cursor;

        public Guid Call => call;

        public Guid User => user;

        public ClaimedJob? Claim { get; set; }

        /// <summary>The owner died right after a renewal <paramref name="lastRenewalAgo"/> ago, 30 s after it wrote the job.</summary>
        public Task DieAsync(TimeSpan lastRenewalAgo) =>
            ShiftAsync(
                "UPDATE dbo.jobs SET locked_at = DATEADD(millisecond, -@renewed, locked_at), updated_at = DATEADD(millisecond, -@renewed, updated_at), created_at = DATEADD(millisecond, -@written, created_at), run_at = DATEADD(millisecond, -@written, run_at) WHERE id = @id;",
                lastRenewalAgo);

        /// <summary>The owner handed the job over <paramref name="ago"/> ago (completed its claim, wrote a new job).</summary>
        public async Task HandOverAsync(TimeSpan ago)
        {
            Assert.True(await queue.CompleteAsync(Claim!, Ct));
            await queue.EnqueueAsync(type, PushRuleWorker.WriteState(cursor, [(call, user)], DateTimeOffset.UtcNow, TimeSpan.Zero), dedupeKey: type, maxAttempts: 1_000, cancellationToken: Ct);
            await ShiftAsync(
                "UPDATE dbo.jobs SET updated_at = DATEADD(millisecond, -@renewed, updated_at), created_at = DATEADD(millisecond, -@written, created_at), run_at = DATEADD(millisecond, -@written, run_at) WHERE type = @type AND state = 0;",
                ago);
        }

        private async Task ShiftAsync(string sql, TimeSpan ago)
        {
            await using SqlConnection connection = await fixture.OpenAsync(Ct);
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@renewed", (int)ago.TotalMilliseconds);
            command.Parameters.AddWithValue("@written", (int)(ago + TimeSpan.FromSeconds(30)).TotalMilliseconds);
            command.Parameters.AddWithValue("@id", Claim?.Id ?? Guid.Empty);
            command.Parameters.AddWithValue("@type", type);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
        }
    }
}
