using System.Globalization;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// Server-side cost per statement from <c>sys.dm_exec_query_stats</c>: CPU (worker) time, logical
/// and physical reads per execution, matched on the statement's own text. Spike table names are
/// unique, so statements of other work on the instance never match.
/// </summary>
internal sealed record StatementCost(long Executions, long WorkerMicros, long LogicalReads, long PhysicalReads, long ElapsedMicros)
{
    public static async Task<StatementCost> TakeAsync(SpikeDatabase db, string statementPrefix, CancellationToken ct)
    {
        var rows = await db.RowsAsync(
            """
            SELECT ISNULL(SUM(qs.execution_count), 0), ISNULL(SUM(qs.total_worker_time), 0),
                   ISNULL(SUM(qs.total_logical_reads), 0), ISNULL(SUM(qs.total_physical_reads), 0),
                   ISNULL(SUM(qs.total_elapsed_time), 0)
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
            WHERE (t.dbid = DB_ID() OR t.dbid IS NULL)
              AND LTRIM(SUBSTRING(t.text, qs.statement_start_offset / 2 + 1, 400)) LIKE '%' + @prefix + '%';
            """,
            ct,
            new Microsoft.Data.SqlClient.SqlParameter("@prefix", statementPrefix));
        var r = rows[0].Select(v => Convert.ToInt64(v, CultureInfo.InvariantCulture)).ToArray();
        return new StatementCost(r[0], r[1], r[2], r[3], r[4]);
    }

    public static string Delta(StatementCost before, StatementCost after)
    {
        var n = Math.Max(1, after.Executions - before.Executions);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"server per exec: cpu={(after.WorkerMicros - before.WorkerMicros) / (double)n:F1}us elapsed={(after.ElapsedMicros - before.ElapsedMicros) / (double)n:F1}us logical={(after.LogicalReads - before.LogicalReads) / (double)n:F2} physical={(after.PhysicalReads - before.PhysicalReads) / (double)n:F3} (execs={after.Executions - before.Executions})");
    }
}
