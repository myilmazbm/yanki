using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Operations;
using Yanki.Data.Chat;

namespace Yanki.Data.Operations;

/// <summary>
/// The admin panel's operational reads (<see cref="IOperationsReader"/>, K10). Every read is one statement, bounded by
/// its limit, and keyset-paged where the interface pages; the filters are optional, so each statement is recompiled
/// for its arguments (the admin panel's rate is low; a cached plan for "no filter" would scan for "one kind").
/// Transient failures throw <see cref="Core.Data.DataUnavailableException"/>. Never reads a job's payload.
/// </summary>
public sealed class SqlOperationsReader(SqlConnectionSource connections) : IOperationsReader
{
    /// <summary>The largest page any read returns.</summary>
    public const int MaxLimit = 10_000;

    /// <summary>The most series names <see cref="ReadMetricNamesAsync"/> returns.</summary>
    public const int MaxNames = 512;

    /// <summary>
    /// The most rows of one loss audit day. The frozen interface has neither paging nor a truncation flag, so a day with
    /// more rows fails the read (<see cref="InvalidOperationException"/>) instead of returning a cut list that would read
    /// as the whole day (docs/operations.md 12.3).
    /// </summary>
    public const int MaxLossAuditRows = 100_000;

    /// <inheritdoc />
    public Task<IReadOnlyList<MetricRow>> ReadMetricsAsync(
        IReadOnlyCollection<string> names, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        int top = Clamp(limit);
        if (names.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<MetricRow>>([]);
        }

        const string Sql = """
            SELECT TOP (@limit) m.bucket, m.node_id, m.name, m.count, m.sum, m.min, m.max, m.p50, m.p95, m.p99
            FROM metrics_1m AS m
            WHERE m.name IN (SELECT n.value FROM OPENJSON(@names) WITH (value nvarchar(64) '$') AS n)
              AND m.bucket >= @from AND m.bucket < @to
            ORDER BY m.bucket, m.node_id, m.name
            OPTION (RECOMPILE);
            """;
        return ChatSql.RunAsync<IReadOnlyList<MetricRow>>(
            connections,
            Sql,
            command =>
            {
                command.Parameters.Add("@limit", SqlDbType.Int).Value = top;
                command.Parameters.Add("@names", SqlDbType.NVarChar, -1).Value = JsonArray(names);
                SqlTime.AddTimestamp(command, "@from", fromUtc);
                SqlTime.AddTimestamp(command, "@to", toUtc);
            },
            static async (command, ct) =>
            {
                var rows = new List<MetricRow>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new MetricRow(
                        ChatSql.ReadUtc(reader, 0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt64(3),
                        reader.GetDouble(4),
                        reader.GetDouble(5),
                        reader.GetDouble(6),
                        DoubleOrNull(reader, 7),
                        DoubleOrNull(reader, 8),
                        DoubleOrNull(reader, 9)));
                }

                return rows;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ReadMetricNamesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken)
    {
        // A skip scan over IX (name, bucket): one seek per distinct name, never a scan of the window's rows.
        const string Sql = """
            DECLARE @name nvarchar(64) = N'';
            DECLARE @found int = 0;
            WHILE @found < @max
            BEGIN
                SET @name = (SELECT MIN(m.name) FROM metrics_1m AS m WHERE m.name > @name);
                IF @name IS NULL BREAK;
                IF EXISTS (SELECT 1 FROM metrics_1m AS m WHERE m.name = @name AND m.bucket >= @from AND m.bucket < @to)
                BEGIN
                    SELECT @name;
                    SET @found += 1;
                END;
            END;
            """;
        return ChatSql.RunAsync<IReadOnlyList<string>>(
            connections,
            Sql,
            command =>
            {
                command.Parameters.Add("@max", SqlDbType.Int).Value = MaxNames;
                SqlTime.AddTimestamp(command, "@from", fromUtc);
                SqlTime.AddTimestamp(command, "@to", toUtc);
            },
            static async (command, ct) =>
            {
                var names = new List<string>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                do
                {
                    while (await reader.ReadAsync(ct))
                    {
                        names.Add(reader.GetString(0));
                    }
                }
                while (await reader.NextResultAsync(ct));

                return names;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ClientErrorPage> ReadClientErrorsAsync(ClientErrorFilter filter, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        int top = Clamp(limit);
        const string Sql = """
            SELECT TOP (@limit) e.id, e.user_id, e.occurred_at, e.received_at, e.platform, e.app_version, e.kind, e.message, e.stack, e.context
            FROM client_errors AS e
            WHERE (@kind IS NULL OR e.kind = @kind)
              AND (@from IS NULL OR e.received_at >= @from)
              AND (@to IS NULL OR e.received_at < @to)
              AND (@before_at IS NULL OR e.received_at < @before_at OR (e.received_at = @before_at AND e.id < @before_id))
            ORDER BY e.received_at DESC, e.id DESC
            OPTION (RECOMPILE);
            """;
        return ChatSql.RunAsync(
            connections,
            Sql,
            command =>
            {
                command.Parameters.Add("@limit", SqlDbType.Int).Value = top + 1;
                command.Parameters.Add("@kind", SqlDbType.NVarChar, 64).Value = (object?)filter.Kind ?? DBNull.Value;
                AddTimestampOrNull(command, "@from", filter.From);
                AddTimestampOrNull(command, "@to", filter.To);
                AddTimestampOrNull(command, "@before_at", filter.Before?.ReceivedAt);
                command.Parameters.Add("@before_id", SqlDbType.UniqueIdentifier).Value = filter.Before is { } before ? before.Id : DBNull.Value;
            },
            async (command, ct) =>
            {
                var rows = new List<ClientErrorRecord>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new ClientErrorRecord(
                        reader.GetGuid(0),
                        ChatSql.GetGuidOrNull(reader, 1),
                        ChatSql.ReadUtc(reader, 2),
                        ChatSql.ReadUtc(reader, 3),
                        (DevicePlatform)reader.GetByte(4),
                        StringOrNull(reader, 5),
                        reader.GetString(6),
                        reader.GetString(7),
                        StringOrNull(reader, 8),
                        StringOrNull(reader, 9)));
                }

                ClientErrorPosition? next = null;
                if (rows.Count > top)
                {
                    rows.RemoveAt(rows.Count - 1);
                    ClientErrorRecord last = rows[^1];
                    next = new ClientErrorPosition(last.ReceivedAt, last.Id);
                }

                return new ClientErrorPage(rows, next);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LossAuditDayRow>> ReadLossAuditDayAsync(DateOnly day, CancellationToken cancellationToken)
    {
        // The day is the first column of the clustered key: one range.
        const string Sql = """
            SELECT TOP (@max) la.day, la.session_id, la.user_id, la.platform, la.app_version, la.first_seen_at, la.requests,
                la.audits_completed, la.last_completed_at, la.conversations_checked, la.mismatches, la.failed_operations
            FROM loss_audits AS la
            WHERE la.day = @day
            ORDER BY la.user_id, la.session_id;
            """;
        return ChatSql.RunAsync<IReadOnlyList<LossAuditDayRow>>(
            connections,
            Sql,
            command =>
            {
                command.Parameters.Add("@max", SqlDbType.Int).Value = MaxLossAuditRows + 1;
                command.Parameters.Add("@day", SqlDbType.Date).Value = day.ToDateTime(TimeOnly.MinValue);
            },
            static async (command, ct) =>
            {
                var rows = new List<LossAuditDayRow>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    DateTime firstSeen = ChatSql.ReadUtc(reader, 5);
                    DateTime? lastCompleted = ChatSql.ReadUtcOrNull(reader, 8);
                    rows.Add(new LossAuditDayRow(
                        DateOnly.FromDateTime(reader.GetDateTime(0)),
                        reader.GetGuid(1),
                        reader.GetGuid(2),
                        (DevicePlatform)reader.GetByte(3),
                        StringOrNull(reader, 4),
                        firstSeen,
                        lastCompleted is { } completed && completed > firstSeen ? completed : firstSeen,
                        reader.GetInt32(6),
                        reader.GetInt32(7),
                        lastCompleted,
                        reader.GetInt32(9),
                        reader.GetInt32(10),
                        reader.GetInt32(11)));
                }

                if (rows.Count > MaxLossAuditRows)
                {
                    throw new InvalidOperationException(
                        $"The loss audit day has more than {MaxLossAuditRows} rows; a cut list would read as the whole day, so none is returned.");
                }

                return rows;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<AuditLogPage> ReadAuditLogAsync(AuditLogFilter filter, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        int top = Clamp(limit);
        const string Sql = """
            SELECT TOP (@limit) a.id, a.at, a.actor_id, a.actor_name, a.action, a.target_type, a.target_id, a.data
            FROM audit_logs AS a
            WHERE (@prefix IS NULL OR a.action LIKE @prefix ESCAPE N'\')
              AND (@target_type IS NULL OR a.target_type = @target_type)
              AND (@target_id IS NULL OR a.target_id = @target_id)
              AND (@before_at IS NULL OR a.at < @before_at OR (a.at = @before_at AND a.id < @before_id))
            ORDER BY a.at DESC, a.id DESC
            OPTION (RECOMPILE);
            """;
        return ChatSql.RunAsync(
            connections,
            Sql,
            command =>
            {
                command.Parameters.Add("@limit", SqlDbType.Int).Value = top + 1;
                command.Parameters.Add("@prefix", SqlDbType.NVarChar, 130).Value =
                    filter.ActionPrefix is { } prefix ? EscapeLike(prefix) + "%" : DBNull.Value;
                command.Parameters.Add("@target_type", SqlDbType.NVarChar, 64).Value = (object?)filter.TargetType ?? DBNull.Value;
                command.Parameters.Add("@target_id", SqlDbType.NVarChar, 128).Value = (object?)filter.TargetId ?? DBNull.Value;
                AddTimestampOrNull(command, "@before_at", filter.Before?.At);
                command.Parameters.Add("@before_id", SqlDbType.UniqueIdentifier).Value = filter.Before is { } before ? before.Id : DBNull.Value;
            },
            async (command, ct) =>
            {
                var rows = new List<AuditLogRecord>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new AuditLogRecord(
                        reader.GetGuid(0),
                        ChatSql.ReadUtc(reader, 1),
                        ChatSql.GetGuidOrNull(reader, 2),
                        StringOrNull(reader, 3),
                        reader.GetString(4),
                        StringOrNull(reader, 5),
                        StringOrNull(reader, 6),
                        StringOrNull(reader, 7)));
                }

                AuditLogPosition? next = null;
                if (rows.Count > top)
                {
                    rows.RemoveAt(rows.Count - 1);
                    AuditLogRecord last = rows[^1];
                    next = new AuditLogPosition(last.At, last.Id);
                }

                return new AuditLogPage(rows, next);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<JobPage> ReadJobsAsync(JobState? state, Guid? beforeId, int limit, CancellationToken cancellationToken)
    {
        int top = Clamp(limit);

        // Ids are sequential in SQL Server's order, so "newest first" is the clustered key backwards.
        const string Sql = """
            SELECT TOP (@limit) j.id, j.type, j.state, j.attempts, j.max_attempts, j.run_at, j.created_at, j.completed_at, j.last_error
            FROM jobs AS j
            WHERE (@state IS NULL OR j.state = @state)
              AND (@before_id IS NULL OR j.id < @before_id)
            ORDER BY j.id DESC
            OPTION (RECOMPILE);
            """;
        return ChatSql.RunAsync(
            connections,
            Sql,
            command =>
            {
                command.Parameters.Add("@limit", SqlDbType.Int).Value = top + 1;
                command.Parameters.Add("@state", SqlDbType.TinyInt).Value = state is { } s ? (byte)s : DBNull.Value;
                command.Parameters.Add("@before_id", SqlDbType.UniqueIdentifier).Value = beforeId is { } id ? id : DBNull.Value;
            },
            async (command, ct) =>
            {
                var jobs = new List<JobRecord>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    jobs.Add(new JobRecord(
                        reader.GetGuid(0),
                        reader.GetString(1),
                        (JobState)reader.GetByte(2),
                        reader.GetInt32(3),
                        reader.GetInt32(4),
                        ChatSql.ReadUtc(reader, 5),
                        ChatSql.ReadUtc(reader, 6),
                        ChatSql.ReadUtcOrNull(reader, 7),
                        StringOrNull(reader, 8)));
                }

                Guid? next = null;
                if (jobs.Count > top)
                {
                    jobs.RemoveAt(jobs.Count - 1);
                    next = jobs[^1].Id;
                }

                return new JobPage(jobs, next);
            },
            cancellationToken);
    }

    private static int Clamp(int limit) => Math.Clamp(limit, 1, MaxLimit);

    // Rows are read one at a time with ReadAsync over a non-sequential reader: the row is buffered, IsDBNull does not block.
    private static string? StringOrNull(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static double? DoubleOrNull(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private static void AddTimestampOrNull(SqlCommand command, string name, DateTime? value)
    {
        if (value is { } v)
        {
            SqlTime.AddTimestamp(command, name, v);
        }
        else
        {
            SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
            parameter.Scale = 3;
            parameter.Value = DBNull.Value;
        }
    }

    private static string EscapeLike(string text) =>
        text.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal)
            .Replace("[", @"\[", StringComparison.Ordinal);

    private static string JsonArray(IEnumerable<string> values)
    {
        var json = new StringBuilder("[");
        foreach (string value in values)
        {
            if (json.Length > 1)
            {
                json.Append(',');
            }

            json.Append('"').Append(System.Text.Json.JsonEncodedText.Encode(value).ToString()).Append('"');
        }

        return json.Append(']').ToString();
    }
}
