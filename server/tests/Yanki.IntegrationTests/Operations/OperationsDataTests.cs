using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Operations;
using Yanki.Data;
using Yanki.Data.Operations;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Endpoints.Admin;

namespace Yanki.IntegrationTests.Operations;

/// <summary>
/// m3-ops' SQL on a real database: the loss audit's row of a session-day (P17 c, P18 a), the retention sweeper's
/// tables (K11 c) and the round trip of minute rows and client errors through the admin reads.
/// </summary>
public sealed class OperationsDataTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public void With_the_option_off_the_registered_recorder_queues_nothing()
    {
        var recorder = (LossAuditRecorder)fixture.Resolve<ILossAuditRecorder>();
        var sighting = new LossAuditSighting(Guid.CreateVersion7(), Guid.CreateVersion7(), Now());

        recorder.Synced(sighting);
        recorder.DigestRequested(sighting);

        Assert.False(recorder.Enabled);
        Assert.Equal(0, recorder.QueuedEvents);
    }

    [RequiresSqlServerFact]
    public async Task A_session_day_gets_one_row_born_from_its_first_sync_and_updated_in_place()
    {
        LossAuditRecorder recorder = EnabledRecorder();
        LossAuditWriter writer = Writer(recorder);
        // Mid-day of the clock's UTC day: the sightings below span 11 minutes and must not cross midnight.
        DateTime first = DateTime.SpecifyKind(Now().Date.AddHours(12), DateTimeKind.Utc);
        DateOnly day = DateOnly.FromDateTime(first);
        Guid user = Guid.CreateVersion7();
        Guid session = Guid.CreateVersion7();
        Guid silent = Guid.CreateVersion7();

        // A reconnect wave of one session: one queued insert. A second session that never audits gets its row too.
        for (int i = 0; i < 5; i++)
        {
            recorder.Synced(new LossAuditSighting(session, user, first.AddSeconds(i)));
        }

        recorder.Synced(new LossAuditSighting(silent, user, first));
        Assert.Equal(2, recorder.QueuedEvents);

        recorder.DigestRequested(new LossAuditSighting(session, user, first.AddMinutes(1)));
        recorder.DigestRequested(new LossAuditSighting(session, user, first.AddMinutes(2)));
        DateTime completedAt = first.AddMinutes(3);
        recorder.Completed(new LossAuditCompletion(
            new LossAuditSighting(session, user, completedAt), DevicePlatform.Web, "1.0.0", ConversationsChecked: 7, Mismatches: 0, FailedOperations: 1));

        Assert.Equal(2, await writer.FlushOnceAsync(CancellationToken.None));

        // Another node sees the same session later the same day: insert-if-absent leaves the row, the counters add.
        LossAuditRecorder otherNode = EnabledRecorder();
        otherNode.Synced(new LossAuditSighting(session, user, first.AddMinutes(10)));
        otherNode.DigestRequested(new LossAuditSighting(session, user, first.AddMinutes(11)));
        Assert.Equal(1, await Writer(otherNode).FlushOnceAsync(CancellationToken.None));

        // Paged by session id (P20 a): one row per page, the cursor carries on; the day is read whole by following it.
        IOperationsReader reader = fixture.Resolve<IOperationsReader>();
        var rows = new List<LossAuditDayRow>();
        LossAuditPosition? after = null;
        do
        {
            LossAuditPage page = await reader.ReadLossAuditAsync(day, after, 1, CancellationToken.None);
            Assert.True(page.Rows.Count <= 1);
            rows.AddRange(page.Rows);
            after = page.Next;
        }
        while (after is not null);

        Assert.Equal(rows.Count, rows.Select(r => r.SessionId).Distinct().Count());
        LossAuditDayRow row = Assert.Single(rows, r => r.SessionId == session);
        Assert.Equal((user, DevicePlatform.Web, "1.0.0"), (row.UserId, row.Platform, row.AppVersion));
        Assert.Equal(Millis(first), row.FirstSeenAt);
        Assert.Equal(Millis(completedAt), row.LastCompletedAt);
        Assert.Equal(Millis(completedAt), row.LastSeenAtLeast);
        Assert.Equal((3, 1, 7, 0, 1), (row.Requests, row.AuditsCompleted, row.ConversationsChecked, row.Mismatches, row.FailedOperations));
        Assert.True(row.Complete);

        LossAuditDayRow quiet = Assert.Single(rows, r => r.SessionId == silent);
        Assert.Equal((0, 0, false), (quiet.Requests, quiet.AuditsCompleted, quiet.Complete));
    }

    [RequiresSqlServerFact]
    public async Task The_sweeper_deletes_old_rows_of_its_tables_and_never_the_audit_log()
    {
        DateTime now = Now();
        DateTime old = now.AddDays(-40);
        string metric = "test.sweep." + Guid.NewGuid().ToString("N")[..8];
        Guid oldSession = Guid.CreateVersion7();
        Guid auditRow;

        await using (AsyncServiceScope scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
            db.Set<Metric1m>().AddRange(MetricRow(metric, old), MetricRow(metric, now));
            db.Set<ClientError>().AddRange(Error(old, "old"), Error(now, "new"));
            db.Set<LossAudit>().AddRange(Audit(DateOnly.FromDateTime(old), oldSession, old), Audit(DateOnly.FromDateTime(now), Guid.CreateVersion7(), now));
            db.Set<Job>().AddRange(
                Job(old, JobState.Succeeded), Job(old, JobState.Pending), Job(old, JobState.Dead), Job(now.AddDays(-20), JobState.Cancelled),
                Job(now, JobState.Succeeded));
            var audit = new AuditLog { At = old, Action = "message.moderator_delete", TargetType = "message", TargetId = "x" };
            db.Set<AuditLog>().Add(audit);
            await db.SaveChangesAsync(CancellationToken.None);
            auditRow = audit.Id;
        }

        var sweeper = new RetentionSweeper(
            fixture.Resolve<SqlOperationsStore>(), Options.Create(new OperationsOptions()), fixture.Clock, NullLogger<RetentionSweeper>.Instance);
        IReadOnlyDictionary<RetentionTable, long> deleted = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.True(deleted[RetentionTable.Metrics] >= 1);
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM metrics_1m WHERE name = @p", metric));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM client_errors WHERE kind = 'unhandled' AND message = 'old'"));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM client_errors WHERE kind = 'unhandled' AND message = 'new'"));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM loss_audits WHERE session_id = @p", oldSession));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM jobs WHERE type = 'sweep-test' AND state = 2 AND completed_at < DATEADD(day, -30, SYSUTCDATETIME())"));
        // Dead and cancelled jobs stay 30 days (P20): the 40-day-old dead job goes, the 20-day-old cancelled one stays.
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM jobs WHERE type = 'sweep-test' AND state = 3"));
        Assert.Equal(3, await Count("SELECT COUNT(*) FROM jobs WHERE type = 'sweep-test'"));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM audit_logs WHERE id = @p", auditRow));
    }

    [RequiresSqlServerFact]
    public async Task Minute_rows_and_client_errors_round_trip_through_the_admin_reads()
    {
        var store = fixture.Resolve<SqlOperationsStore>();
        var reader = fixture.Resolve<IOperationsReader>();
        DateTime bucket = Millis(Now()).AddMinutes(-5);
        string name = "test.rows." + Guid.NewGuid().ToString("N")[..8];
        MetricRow[] rows =
        [
            new(bucket, "n", name, 3, 30, 5, 15, 10, 15, 15),
            new(bucket.AddMinutes(1), "n", name, 1, 7, 7, 7, null, null, null),
        ];

        Assert.Equal(2, await store.WriteMetricsAsync("node-a", rows, CancellationToken.None));
        Assert.Equal(0, await store.WriteMetricsAsync("node-a", rows, CancellationToken.None)); // a retry writes nothing twice

        // A minute closed twice puts the same (bucket, name) twice into one statement: one row, no key violation.
        MetricRow again = new(bucket.AddMinutes(3), "n", name, 1, 1, 1, 1, null, null, null);
        Assert.Equal(1, await store.WriteMetricsAsync("node-a", [again, again with { Sum = 2 }], CancellationToken.None));

        Assert.Contains(name, await reader.ReadMetricNamesAsync(bucket, bucket.AddMinutes(2), CancellationToken.None));
        IReadOnlyList<MetricRow> read = await reader.ReadMetricsAsync([name], bucket, bucket.AddMinutes(2), 10, CancellationToken.None);
        Assert.Equal([rows[0] with { NodeId = "node-a" }, rows[1] with { NodeId = "node-a" }], read);

        // Client errors: queued, written in one batch, read back newest first in pages.
        var sink = new ClientErrorSink();
        var writer = new ClientErrorWriter(sink, store, fixture.Clock, NullLogger<ClientErrorWriter>.Instance);
        DateTime received = Millis(Now());
        string kind = ClientErrorKinds.ChunkLoad;
        Assert.True(sink.TryAccept(Report(kind, received, "first")));
        Assert.True(sink.TryAccept(Report(kind, received.AddSeconds(1), "second")));
        Assert.Equal(2, await writer.FlushOnceAsync(CancellationToken.None));

        ClientErrorPage page = await reader.ReadClientErrorsAsync(new ClientErrorFilter(kind, received, null, null), 1, CancellationToken.None);
        Assert.Equal("second", Assert.Single(page.Errors).Message);
        Assert.NotNull(page.Next);
        ClientErrorPage next = await reader.ReadClientErrorsAsync(new ClientErrorFilter(kind, received, null, page.Next), 1, CancellationToken.None);
        Assert.Equal("first", Assert.Single(next.Errors).Message);
        Assert.Null(next.Next);
    }

    /// <summary>
    /// The desktop application names itself <c>windows</c>: its session-day's row and its error reports keep that and the
    /// administrator reads it back (the pilot tells the desktop's sessions from the browser's by it).
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_desktop_session_is_stored_and_shown_as_windows()
    {
        LossAuditRecorder recorder = EnabledRecorder();
        DateTime at = Millis(Now());
        var sighting = new LossAuditSighting(Guid.CreateVersion7(), Guid.CreateVersion7(), at);
        recorder.Synced(sighting);
        recorder.Completed(new LossAuditCompletion(
            sighting, DevicePlatform.Windows, "1.0.0", ConversationsChecked: 1, Mismatches: 0, FailedOperations: 0));
        await Writer(recorder).FlushOnceAsync(CancellationToken.None);

        IOperationsReader reader = fixture.Resolve<IOperationsReader>();
        LossAuditPage audits = await reader.ReadLossAuditAsync(DateOnly.FromDateTime(at), null, 500, CancellationToken.None);
        LossAuditDayRow row = Assert.Single(audits.Rows, r => r.SessionId == sighting.SessionId);
        Assert.Equal("windows", ShownPlatform(AdminM3Http.ToDto(row)));

        var sink = new ClientErrorSink();
        var writer = new ClientErrorWriter(sink, fixture.Resolve<SqlOperationsStore>(), fixture.Clock, NullLogger<ClientErrorWriter>.Instance);
        Assert.True(sink.TryAccept(Report(ClientErrorKinds.Unhandled, at, "desktop") with { UserId = sighting.UserId, Platform = DevicePlatform.Windows }));
        Assert.Equal(1, await writer.FlushOnceAsync(CancellationToken.None));
        ClientErrorPage errors = await reader.ReadClientErrorsAsync(
            new ClientErrorFilter(ClientErrorKinds.Unhandled, at, null, null), 100, CancellationToken.None);
        Assert.Equal("windows", ShownPlatform(AdminM3Http.ToDto(Assert.Single(errors.Errors, e => e.UserId == sighting.UserId))));
    }

    private static string? ShownPlatform<T>(T dto) =>
        JsonSerializer.SerializeToElement(dto, JsonSerializerOptions.Web).GetProperty("platform").GetString();

    private DateTime Now() => fixture.Clock.GetUtcNow().UtcDateTime;

    private LossAuditWriter Writer(LossAuditRecorder recorder) =>
        new(recorder, fixture.Resolve<SqlOperationsStore>(), fixture.Clock, NullLogger<LossAuditWriter>.Instance);

    private static LossAuditRecorder EnabledRecorder() => new(Options.Create(new OperationsOptions { LossAuditEnabled = true }));

    private static DateTime Millis(DateTime value) => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);

    private async Task<int> Count(string sql, object? parameter = null)
    {
        var parameters = parameter is null ? [] : new[] { new Microsoft.Data.SqlClient.SqlParameter("@p", parameter) };
        return await fixture.ScalarAsync<int>(sql, CancellationToken.None, parameters);
    }

    private static Metric1m MetricRow(string name, DateTime bucket) =>
        new() { Bucket = Millis(bucket), NodeId = "node-a", Name = name, Count = 1, Sum = 1, Min = 1, Max = 1 };

    private static ClientError Error(DateTime received, string message) => new()
    {
        OccurredAt = received, ReceivedAt = received, Platform = DevicePlatform.Web, Kind = "unhandled", ErrorMessage = message,
    };

    private static LossAudit Audit(DateOnly day, Guid session, DateTime seen) => new()
    {
        Day = day, SessionId = session, UserId = Guid.CreateVersion7(), FirstSeenAt = seen,
    };

    private static Job Job(DateTime at, JobState state) => new()
    {
        JobType = "sweep-test", Payload = "{}", State = state, MaxAttempts = 1,
        RunAt = at, CreatedAt = at, UpdatedAt = at, CompletedAt = state is JobState.Pending ? null : at,
    };

    private static ClientErrorReport Report(string kind, DateTime received, string message) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), received, received, DevicePlatform.Web, "1.0", kind, message, null, null);
}
