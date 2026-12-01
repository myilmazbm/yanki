using System.Data;
using Yanki.Core.Domain;
using Yanki.Core.Operations;
using Yanki.Data.Chat;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Operations;

/// <summary>
/// The writes of m3-ops (T11, T12): minute metric rows, client error reports, loss audit batches and the retention
/// sweeper's deletes. Every write is one short statement batch on its own connection, run by a background writer off
/// every request path; none of them runs per message. Transient failures throw
/// <see cref="Core.Data.DataUnavailableException"/> (the writers keep the rows and try again). Singleton, thread-safe.
/// </summary>
public sealed class SqlOperationsStore(SqlConnectionSource connections)
{
    /// <summary>Rows of one statement (the writers cut larger sets).</summary>
    public const int MaxRowsPerStatement = 1_000;

    // Idempotent: a retry after a commit whose answer was lost inserts nothing twice. Only this node writes its
    // (bucket, node_id) rows, so no range lock is needed.
    private const string InsertMetricsSql = """
        INSERT INTO metrics_1m (bucket, node_id, name, count, sum, min, max, p50, p95, p99)
        SELECT j.bucket, @node_id, j.name, j.count, j.sum, j.min, j.max, j.p50, j.p95, j.p99
        FROM OPENJSON(@rows) WITH (
            bucket datetime2(3), name nvarchar(64), count bigint, sum float, min float, max float, p50 float, p95 float, p99 float) AS j
        WHERE NOT EXISTS (
            SELECT 1 FROM metrics_1m AS m WHERE m.bucket = j.bucket AND m.node_id = @node_id AND m.name = j.name);
        """;

    private const string InsertClientErrorsSql = """
        INSERT INTO client_errors (id, user_id, device_id, occurred_at, received_at, platform, app_version, kind, message, stack, context)
        SELECT j.id, j.user_id, NULL, j.occurred_at, j.received_at, j.platform, j.app_version, j.kind, j.message, j.stack, j.context
        FROM OPENJSON(@rows) WITH (
            id uniqueidentifier, user_id uniqueidentifier, occurred_at datetime2(3), received_at datetime2(3), platform tinyint,
            app_version nvarchar(64), kind nvarchar(64), message nvarchar(1024), stack nvarchar(max), context nvarchar(max)) AS j;
        """;

    // P17 (c), P18 (a): insert-if-absent (a row another node inserted is left as it is), then the counters of the same
    // batch. UPDLOCK + HOLDLOCK on the existence check makes two nodes inserting the same session-day wait for each other
    // instead of failing on the key. One transaction, so a failure leaves nothing half done and the batch is retried whole.
    private const string UpsertLossAuditsSql = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        INSERT INTO loss_audits (day, session_id, user_id, platform, app_version, first_seen_at, requests, audits_completed,
            last_completed_at, conversations_checked, mismatches, failed_operations)
        SELECT j.day, j.session_id, j.user_id, j.platform, j.app_version, j.first_seen_at, 0, 0, NULL, 0, 0, 0
        FROM OPENJSON(@rows) WITH (
            day date, session_id uniqueidentifier, user_id uniqueidentifier, platform tinyint, app_version nvarchar(64),
            first_seen_at datetime2(3)) AS j
        WHERE NOT EXISTS (
            SELECT 1 FROM loss_audits AS la WITH (UPDLOCK, HOLDLOCK) WHERE la.day = j.day AND la.session_id = j.session_id);
        UPDATE la SET
            requests = la.requests + j.requests,
            audits_completed = la.audits_completed + j.audits_completed,
            last_completed_at = CASE
                WHEN j.last_completed_at IS NOT NULL AND (la.last_completed_at IS NULL OR j.last_completed_at > la.last_completed_at)
                THEN j.last_completed_at ELSE la.last_completed_at END,
            conversations_checked = la.conversations_checked + j.conversations_checked,
            mismatches = la.mismatches + j.mismatches,
            failed_operations = COALESCE(j.failed_operations, la.failed_operations),
            platform = CASE WHEN j.platform <> 0 THEN j.platform ELSE la.platform END,
            app_version = COALESCE(j.app_version, la.app_version)
        FROM loss_audits AS la
        INNER JOIN OPENJSON(@rows) WITH (
            day date, session_id uniqueidentifier, platform tinyint, app_version nvarchar(64), requests int,
            audits_completed int, last_completed_at datetime2(3), conversations_checked int, mismatches int,
            failed_operations int, counts bit) AS j
            ON la.day = j.day AND la.session_id = j.session_id
        WHERE j.counts = 1;
        COMMIT TRANSACTION;
        """;

    /// <summary>
    /// Writes one node's minute rows (<see cref="MetricRow.NodeId"/> is ignored: <paramref name="nodeId"/> is used);
    /// rows already present are skipped. At most <see cref="MaxRowsPerStatement"/> rows.
    /// </summary>
    public Task<int> WriteMetricsAsync(string nodeId, IReadOnlyCollection<MetricRow> rows, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows.Count, MaxRowsPerStatement);
        if (rows.Count == 0)
        {
            return Task.FromResult(0);
        }

        // NOT EXISTS does not see duplicates inside one statement: a second row with the same (bucket, name) would fail
        // the whole insert on the primary key, so only the first of each pair is sent.
        var seen = new HashSet<(DateTime Bucket, string Name)>(rows.Count);
        List<MetricRow> unique = new(rows.Count);
        foreach (MetricRow row in rows)
        {
            if (seen.Add((row.Bucket, row.Name)))
            {
                unique.Add(row);
            }
        }

        return ChatSql.RunAsync(
            connections,
            InsertMetricsSql,
            command =>
            {
                command.Parameters.Add("@node_id", SqlDbType.NVarChar, 128).Value = nodeId;
                OperationsJson.AddRows(command, "@rows", unique, static (writer, row) =>
                {
                    OperationsJson.WriteTime(writer, "bucket", row.Bucket);
                    writer.WriteString("name", row.Name);
                    writer.WriteNumber("count", row.Count);
                    OperationsJson.WriteNumber(writer, "sum", row.Sum);
                    OperationsJson.WriteNumber(writer, "min", row.Min);
                    OperationsJson.WriteNumber(writer, "max", row.Max);
                    OperationsJson.WriteNumber(writer, "p50", row.P50);
                    OperationsJson.WriteNumber(writer, "p95", row.P95);
                    OperationsJson.WriteNumber(writer, "p99", row.P99);
                });
            },
            static (command, ct) => command.ExecuteNonQueryAsync(ct),
            cancellationToken);
    }

    /// <summary>Inserts scrubbed client error reports (ids are made here, in SQL Server's sort order). At most <see cref="MaxRowsPerStatement"/>.</summary>
    public Task<int> WriteClientErrorsAsync(IReadOnlyCollection<ClientErrorReport> reports, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(reports.Count, MaxRowsPerStatement);
        if (reports.Count == 0)
        {
            return Task.FromResult(0);
        }

        return ChatSql.RunAsync(
            connections,
            InsertClientErrorsSql,
            command => OperationsJson.AddRows(command, "@rows", reports, static (writer, report) =>
            {
                writer.WriteString("id", SequentialGuid.Next());
                writer.WriteString("user_id", report.UserId);
                OperationsJson.WriteTime(writer, "occurred_at", report.OccurredAt);
                OperationsJson.WriteTime(writer, "received_at", report.ReceivedAt);
                writer.WriteNumber("platform", (byte)report.Platform);
                OperationsJson.WriteStringOrNull(writer, "app_version", report.AppVersion);
                writer.WriteString("kind", report.Kind);
                writer.WriteString("message", report.Message);
                OperationsJson.WriteStringOrNull(writer, "stack", report.Stack);
                OperationsJson.WriteStringOrNull(writer, "context", report.Context);
            }),
            static (command, ct) => command.ExecuteNonQueryAsync(ct),
            cancellationToken);
    }

    /// <summary>
    /// Applies one batch of loss audit changes, one entry per session-day: inserts the rows that do not exist yet, then
    /// adds the counters. At most <see cref="MaxRowsPerStatement"/> entries.
    /// </summary>
    public Task WriteLossAuditsAsync(IReadOnlyCollection<LossAuditChange> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(changes.Count, MaxRowsPerStatement);
        if (changes.Count == 0)
        {
            return Task.CompletedTask;
        }

        return ChatSql.RunAsync(
            connections,
            UpsertLossAuditsSql,
            command => OperationsJson.AddRows(command, "@rows", changes, static (writer, change) =>
            {
                writer.WriteString("day", change.Day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
                writer.WriteString("session_id", change.SessionId);
                writer.WriteString("user_id", change.UserId);
                writer.WriteNumber("platform", (byte)change.Platform);
                OperationsJson.WriteStringOrNull(writer, "app_version", change.AppVersion);
                OperationsJson.WriteTime(writer, "first_seen_at", change.FirstSeenAt);
                writer.WriteNumber("requests", change.Requests);
                writer.WriteNumber("audits_completed", change.AuditsCompleted);
                if (change.LastCompletedAt is { } completed)
                {
                    OperationsJson.WriteTime(writer, "last_completed_at", completed);
                }
                else
                {
                    writer.WriteNull("last_completed_at");
                }

                writer.WriteNumber("conversations_checked", change.ConversationsChecked);
                writer.WriteNumber("mismatches", change.Mismatches);
                if (change.FailedOperations is { } failed)
                {
                    writer.WriteNumber("failed_operations", failed);
                }
                else
                {
                    writer.WriteNull("failed_operations");
                }

                writer.WriteBoolean("counts", change.HasCounts);
            }),
            static async (command, ct) =>
            {
                await command.ExecuteNonQueryAsync(ct);
                return 0;
            },
            cancellationToken);
    }

    /// <summary>
    /// Deletes at most <paramref name="batchSize"/> rows of <paramref name="table"/> older than
    /// <paramref name="cutoff"/>, along the table's time index; one short autocommit statement (no long lock, no lock
    /// escalation below 5,000 rows). <c>audit_logs</c> is not a <see cref="RetentionTable"/>: it is never swept.
    /// </summary>
    /// <returns>The rows deleted; fewer than <paramref name="batchSize"/> means the table is done.</returns>
    public Task<int> DeleteOlderAsync(RetentionTable table, DateTime cutoff, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, 4_000);
        string sql = table switch
        {
            // Clustered key starts with the time: a range at the start of the table.
            RetentionTable.Metrics => "DELETE TOP (@batch) FROM metrics_1m WHERE bucket < @cutoff;",
            RetentionTable.LossAudits => "DELETE TOP (@batch) FROM loss_audits WHERE day < CAST(@cutoff AS date);",

            // Along IX (received_at) and the filtered IX (completed_at).
            RetentionTable.ClientErrors => "DELETE TOP (@batch) FROM client_errors WHERE received_at < @cutoff;",
            // Succeeded (state 2) and, on their own longer time, dead (3) and cancelled (4): both carry completed_at.
            RetentionTable.Jobs => "DELETE TOP (@batch) FROM jobs WHERE completed_at IS NOT NULL AND completed_at < @cutoff AND state = 2;",
            RetentionTable.FailedJobs => "DELETE TOP (@batch) FROM jobs WHERE completed_at IS NOT NULL AND completed_at < @cutoff AND state IN (3, 4);",
            _ => throw new ArgumentOutOfRangeException(nameof(table), table, null),
        };

        return ChatSql.RunAsync(
            connections,
            sql,
            command =>
            {
                command.Parameters.Add("@batch", SqlDbType.Int).Value = batchSize;
                SqlTime.AddTimestamp(command, "@cutoff", cutoff);
            },
            static (command, ct) => command.ExecuteNonQueryAsync(ct),
            cancellationToken);
    }
}

/// <summary>The tables the retention sweeper deletes from (K11 c, T11). The audit log is deliberately not one of them.</summary>
public enum RetentionTable
{
    /// <summary><c>metrics_1m</c>, by <c>bucket</c>.</summary>
    Metrics,

    /// <summary><c>client_errors</c>, by <c>received_at</c>.</summary>
    ClientErrors,

    /// <summary><c>loss_audits</c>, by <c>day</c>.</summary>
    LossAudits,

    /// <summary><c>jobs</c> that succeeded, by <c>completed_at</c>.</summary>
    Jobs,

    /// <summary><c>jobs</c> that ended dead or cancelled, by <c>completed_at</c> (kept longer, for the operator).</summary>
    FailedJobs,
}

/// <summary>
/// One session-day's change of a loss audit batch (several sightings of the same session-day folded into one).
/// </summary>
/// <param name="Day">The UTC day.</param>
/// <param name="SessionId">The session.</param>
/// <param name="UserId">Its user.</param>
/// <param name="Platform">The client platform when a completion report named it; <see cref="DevicePlatform.Unknown"/> otherwise.</param>
/// <param name="AppVersion">The client version when a completion report named it.</param>
/// <param name="FirstSeenAt">The earliest server time of the folded sightings (the row's <c>first_seen_at</c> if this inserts it).</param>
/// <param name="Requests">Digest requests to add.</param>
/// <param name="AuditsCompleted">Completion reports to add.</param>
/// <param name="LastCompletedAt">The latest completion report's server time.</param>
/// <param name="ConversationsChecked">Conversations compared, to add.</param>
/// <param name="Mismatches">Mismatches, to add.</param>
/// <param name="FailedOperations">The latest report's failed operations (a state, not a sum); null when none.</param>
public sealed record LossAuditChange(
    DateOnly Day,
    Guid SessionId,
    Guid UserId,
    DevicePlatform Platform,
    string? AppVersion,
    DateTime FirstSeenAt,
    int Requests,
    int AuditsCompleted,
    DateTime? LastCompletedAt,
    int ConversationsChecked,
    int Mismatches,
    int? FailedOperations)
{
    /// <summary>Whether the change carries a counter (a pure first sighting only inserts).</summary>
    public bool HasCounts => Requests > 0 || AuditsCompleted > 0 || FailedOperations is not null || Platform != DevicePlatform.Unknown || AppVersion is not null;
}
