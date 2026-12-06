using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Yanki.Cluster;

/// <summary>
/// <c>yanki-cluster migration</c> (M4, docs/m4-measurements.md "Göçün süresi"): applies the pending migration of this
/// build to the cluster's database with the product's own <c>yanki migrate</c> and records how long it took and what it
/// wrote. The nodes are stopped first (a large-table migration is not applied by a starting node anyway). While
/// <c>yanki migrate</c> runs, a connection to <c>master</c> (none to the database itself) polls
/// <c>sys.dm_exec_requests</c> every <c>--poll-ms</c>: each statement the migrating session runs is a step, with the
/// moments it was first and last seen, its largest CPU, reads and writes and the log its transaction had used; a step
/// shorter than the poll may be missed (the total is exact). Before and after: the log and data files' bytes written
/// (<c>sys.dm_io_virtual_file_stats</c>), the log's size and use, the files' sizes, the rows of the tables the migration
/// rewrites. Only the pending migrations named by <c>--expect</c> (default: M4's one) are applied; anything else refuses.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class MigrationCommand
{
    /// <summary>M4's one migration (docs/m4-plan.md, wave 0; the member index is rebuilt in it).</summary>
    public const string M4Migration = "20261205190737_M4Files";

    public static async Task<int> RunAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        string? reportPath = arguments.String("--report");
        int pollMs = Math.Max(50, arguments.Int("--poll-ms", 250));
        List<string> expected = [.. arguments.All("--expect")];
        ClusterCommands.Unused(arguments);
        if (expected.Count == 0)
        {
            expected.Add(M4Migration);
        }

        string runId = RunSupport.NewRunId("migration");
        string folder = RunSupport.RunFolder(cluster, runId);
        reportPath ??= Path.Combine(folder, "migration-report.json");
        string connection = SqlSide.ConnectionString(cluster.Database);
        string database = cluster.Database.Name;

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        List<string> applied = await AppliedAsync(connection, cancellationToken);
        List<string> pending = [.. BuildMigrations().Where(m => !applied.Contains(m, StringComparer.Ordinal))];
        if (!pending.SequenceEqual(expected, StringComparer.Ordinal))
        {
            throw new UsageException($"Pending migrations of this build on {database}: [{string.Join(", ", pending)}]; expected exactly [{string.Join(", ", expected)}]. Nothing was applied.");
        }

        Console.WriteLine($"Migration run {runId}: applying {string.Join(", ", pending)} to {database} with 'yanki migrate'; files in {folder}");
        Snapshot before = await SnapshotAsync(connection, cancellationToken);
        var steps = new Dictionary<string, Step>(StringComparer.Ordinal);
        using var stopPolling = new CancellationTokenSource();
        long started = Stopwatch.GetTimestamp();
        Task polling = PollAsync(SqlSide.Master(connection), database, pollMs, started, steps, stopPolling.Token);
        var environment = new Dictionary<string, string> { ["YANKI_Database__ConnectionString"] = connection };
        int exit = await ToolProcess.RunAsync(
            "yanki",
            ["migrate", "--set", "Yanki:Logging:EventLog=false", "--set", "Yanki:Logging:Console=true", "--set", "Yanki:Logging:MinimumLevel=Information"],
            Path.Combine(folder, "migrate.log"),
            null,
            environment,
            cancellationToken);
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        await stopPolling.CancelAsync();
        await polling;
        Snapshot after = await SnapshotAsync(connection, cancellationToken);
        List<string> appliedAfter = await AppliedAsync(connection, cancellationToken);
        bool done = exit == 0 && pending.All(m => appliedAfter.Contains(m, StringComparer.Ordinal));

        await using (FileStream file = File.Create(reportPath))
        await using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("tool", "yanki-cluster migration");
            json.WriteString("format", "yanki-e2e-migration/1");
            json.WriteString("runId", runId);
            json.WriteString("generatedUtc", DateTime.UtcNow);
            json.WriteBoolean("applied", done);
            json.WriteNumber("yankiMigrateExit", exit);
            RunSupport.WriteStrings(json, "migrations", pending);
            json.WriteNumber("seconds", Math.Round(seconds, 3));
            json.WriteNumber("pollMs", pollMs);
            json.WriteString("sqlInstance", cluster.Database.LocalDbInstance is null ? "from YANKILOAD_CONNECTION" : "LocalDB (own instance)");
            before.Write(json, "before");
            after.Write(json, "after");
            json.WriteStartObject("written");
            json.WriteNumber("logBytes", after.LogBytesWritten - before.LogBytesWritten);
            json.WriteNumber("dataBytes", after.DataBytesWritten - before.DataBytesWritten);
            json.WriteNumber("logGrowthBytes", after.LogFileBytes - before.LogFileBytes);
            json.WriteNumber("dataGrowthBytes", after.DataFileBytes - before.DataFileBytes);
            json.WriteEndObject();
            json.WriteStartArray("steps");
            foreach (Step step in steps.Values.OrderBy(static s => s.FirstSeen))
            {
                step.Write(json, pollMs);
            }

            json.WriteEndArray();
            json.WriteString("note", "a step is a statement the migrating session was seen running; seconds = last seen - first seen + one poll (an upper bound by the poll); a statement shorter than the poll may be missing; logUsedBytes = the most the session's transaction had used in the database while the step ran");
            json.WriteEndObject();
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Migration run {runId}: {(done ? "applied" : "NOT applied")} in {seconds:F1} s; log written {(after.LogBytesWritten - before.LogBytesWritten) / 1e6:F1} MB."));
        Console.WriteLine($"Report: {reportPath}");
        return done ? 0 : 4;
    }

    /// <summary>The migrations of this build, in order (the ids EF Core applies).</summary>
    internal static List<string> BuildMigrations() =>
    [
        .. typeof(Yanki.Data.YankiDbContext).Assembly.GetTypes()
            .Select(static t => t.GetCustomAttribute<MigrationAttribute>()?.Id)
            .OfType<string>()
            .Order(StringComparer.Ordinal),
    ];

    private static async Task<List<string>> AppliedAsync(string connection, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT MigrationId FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;", sql);
        var list = new List<string>();
        await using SqlDataReader row = await command.ExecuteReaderAsync(cancellationToken);
        while (await row.ReadAsync(cancellationToken))
        {
            list.Add(row.GetString(0));
        }

        return list;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A poll that fails is skipped; the next one reads again.")]
    private static async Task PollAsync(string master, string database, int pollMs, long origin, Dictionary<string, Step> steps, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(master);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT r.session_id, r.statement_start_offset, CONVERT(varchar(130), r.sql_handle, 1), r.cpu_time, r.reads, r.writes,
                   r.logical_reads, ISNULL(r.wait_type, N''),
                   ISNULL(SUBSTRING(t.text, r.statement_start_offset / 2 + 1,
                             CASE WHEN r.statement_end_offset = -1 THEN 400 ELSE (r.statement_end_offset - r.statement_start_offset) / 2 + 1 END), N''),
                   ISNULL((SELECT SUM(d.database_transaction_log_bytes_used) FROM sys.dm_tran_session_transactions AS st
                      JOIN sys.dm_tran_database_transactions AS d ON d.transaction_id = st.transaction_id
                     WHERE st.session_id = r.session_id AND d.database_id = r.database_id), 0)
            FROM sys.dm_exec_requests AS r
            CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) AS t
            WHERE r.database_id = DB_ID(@database) AND r.session_id <> @@SPID;
            """,
            sql);
        command.Parameters.AddWithValue("@database", database);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(pollMs));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    double at = Stopwatch.GetElapsedTime(origin).TotalSeconds;
                    await using SqlDataReader row = await command.ExecuteReaderAsync(cancellationToken);
                    while (await row.ReadAsync(cancellationToken))
                    {
                        string key = string.Create(CultureInfo.InvariantCulture, $"{row.GetInt16(0)}:{row.GetString(2)}:{row.GetInt32(1)}");
                        if (!steps.TryGetValue(key, out Step? step))
                        {
                            step = new Step(Normalize(row.GetString(8)), at);
                            steps[key] = step;
                        }

                        step.Seen(at, row.GetInt32(3), row.GetInt64(4), row.GetInt64(5), row.GetInt64(6), row.GetString(7) is { Length: > 0 } wait ? wait : null, row.GetInt64(9));
                    }
                }
                catch (SqlException)
                {
                    // Skipped.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    private static string Normalize(string text)
    {
        string flat = Whitespace().Replace(text, " ").Trim();
        return flat.Length <= 200 ? flat : flat[..200];
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static async Task<Snapshot> SnapshotAsync(string connection, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        var snapshot = new Snapshot { ReadUtc = DateTime.UtcNow };
        await using (var files = new SqlCommand(
            """
            SELECT f.type_desc, CONVERT(bigint, f.size) * 8192, s.num_of_bytes_written, s.num_of_writes, s.io_stall_write_ms
            FROM sys.database_files AS f
            JOIN sys.dm_io_virtual_file_stats(DB_ID(), NULL) AS s ON s.file_id = f.file_id;
            """,
            sql))
        await using (SqlDataReader row = await files.ExecuteReaderAsync(cancellationToken))
        {
            while (await row.ReadAsync(cancellationToken))
            {
                bool log = row.GetString(0) == "LOG";
                if (log)
                {
                    snapshot.LogFileBytes += row.GetInt64(1);
                    snapshot.LogBytesWritten += row.GetInt64(2);
                }
                else
                {
                    snapshot.DataFileBytes += row.GetInt64(1);
                    snapshot.DataBytesWritten += row.GetInt64(2);
                }
            }
        }

        await using (var log = new SqlCommand(
            "SELECT total_log_size_in_bytes, used_log_space_in_bytes, (SELECT recovery_model_desc FROM sys.databases WHERE database_id = DB_ID()) FROM sys.dm_db_log_space_usage;",
            sql))
        await using (SqlDataReader row = await log.ExecuteReaderAsync(cancellationToken))
        {
            await row.ReadAsync(cancellationToken);
            snapshot.LogUsedBytes = row.GetInt64(1);
            snapshot.RecoveryModel = row.GetString(2);
        }

        await using (var rows = new SqlCommand(
            """
            SELECT o.name, SUM(p.rows) FROM sys.partitions AS p JOIN sys.objects AS o ON o.object_id = p.object_id
            WHERE p.index_id IN (0, 1) AND o.name IN (N'conversation_members', N'messages', N'conversations', N'attachments')
            GROUP BY o.name;
            """,
            sql))
        await using (SqlDataReader row = await rows.ExecuteReaderAsync(cancellationToken))
        {
            while (await row.ReadAsync(cancellationToken))
            {
                snapshot.Rows[row.GetString(0)] = row.GetInt64(1);
            }
        }

        return snapshot;
    }

    private sealed class Snapshot
    {
        public DateTime ReadUtc { get; init; }

        public long LogFileBytes { get; set; }

        public long DataFileBytes { get; set; }

        public long LogBytesWritten { get; set; }

        public long DataBytesWritten { get; set; }

        public long LogUsedBytes { get; set; }

        public string RecoveryModel { get; set; } = string.Empty;

        public Dictionary<string, long> Rows { get; } = new(StringComparer.Ordinal);

        public void Write(Utf8JsonWriter json, string name)
        {
            json.WriteStartObject(name);
            json.WriteString("readUtc", ReadUtc);
            json.WriteString("recoveryModel", RecoveryModel);
            json.WriteNumber("logFileBytes", LogFileBytes);
            json.WriteNumber("logUsedBytes", LogUsedBytes);
            json.WriteNumber("dataFileBytes", DataFileBytes);
            json.WriteStartObject("rows");
            foreach ((string table, long count) in Rows.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                json.WriteNumber(table, count);
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }
    }

    private sealed class Step(string statement, double firstSeen)
    {
        private readonly HashSet<string> _waits = new(StringComparer.Ordinal);

        public double FirstSeen { get; } = firstSeen;

        public double LastSeen { get; private set; } = firstSeen;

        public int Polls { get; private set; }

        public int CpuMs { get; private set; }

        public long Reads { get; private set; }

        public long Writes { get; private set; }

        public long LogicalReads { get; private set; }

        public long LogUsedBytes { get; private set; }

        public void Seen(double at, int cpu, long reads, long writes, long logical, string? wait, long logUsed)
        {
            LastSeen = at;
            Polls++;
            CpuMs = Math.Max(CpuMs, cpu);
            Reads = Math.Max(Reads, reads);
            Writes = Math.Max(Writes, writes);
            LogicalReads = Math.Max(LogicalReads, logical);
            LogUsedBytes = Math.Max(LogUsedBytes, logUsed);
            if (wait is not null)
            {
                _waits.Add(wait);
            }
        }

        public void Write(Utf8JsonWriter json, int pollMs)
        {
            json.WriteStartObject();
            json.WriteString("statement", statement);
            json.WriteNumber("firstSeenSeconds", Math.Round(FirstSeen, 3));
            json.WriteNumber("seconds", Math.Round(LastSeen - FirstSeen + (pollMs / 1000.0), 3));
            json.WriteNumber("polls", Polls);
            json.WriteNumber("cpuMs", CpuMs);
            json.WriteNumber("physicalReads", Reads);
            json.WriteNumber("writes", Writes);
            json.WriteNumber("logicalReads", LogicalReads);
            json.WriteNumber("logUsedBytes", LogUsedBytes);
            RunSupport.WriteStrings(json, "waits", _waits.Order(StringComparer.Ordinal));
            json.WriteEndObject();
        }
    }
}
