using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;

namespace Yanki.Data.Chat;

/// <summary>
/// Where a message append spends its time (docs/realtime.md "Ölçü aleti dökümü", finding 3 of docs/m2-measurements.md):
/// per append the time to get an open connection and the time of the batch, as two histograms; and for an append that
/// took <see cref="SlowThresholdMs"/> or more, one log line (event 1092, at most one per second) with its start time, both
/// stages and what the SQL session waited on during the batch (<c>sys.dm_exec_session_wait_stats</c> of its own session,
/// which needs no permission and which SQL resets when a pooled connection is reused, so it holds this batch's waits).
/// </summary>
/// <remarks>
/// Cost on the hot path: two timestamps and two histogram records per append (no allocation; nothing is recorded
/// without a listener). The wait read is one extra round trip on the same connection, made only for an append that is
/// already slow and only when its log line is let through (at most once per second per node); it delays that append's
/// reply by the round trip. No user, conversation, message, SQL text or provider message is logged.
/// </remarks>
internal sealed partial class AppendDiagnostics
{
    /// <summary>An append at or above this many milliseconds, connection and batch, is logged (event 1092).</summary>
    public const double SlowThresholdMs = 100;

    private const string SessionWaitsSql = """
        SELECT TOP (4) wait_type, waiting_tasks_count, wait_time_ms, max_wait_time_ms
        FROM sys.dm_exec_session_wait_stats
        WHERE session_id = @@SPID AND wait_time_ms > 0
        ORDER BY wait_time_ms DESC;
        """;

    private static readonly Meter DataMeter = new(YankiInstruments.Meters.Data);

    private static readonly Histogram<double> ConnectionWait = DataMeter.CreateHistogram<double>(
        YankiInstruments.Data.ConnectionWait, "ms", "Of one data call, the time to get an open connection, by operation.");

    private static readonly Histogram<double> StatementDuration = DataMeter.CreateHistogram<double>(
        YankiInstruments.Data.StatementDuration, "ms", "Of one data call, the batch on an open connection (reading its result included), by operation.");

    private static readonly KeyValuePair<string, object?> AppendTag = new(YankiInstruments.Tags.Operation, "append");

    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly LogRateGate _gate;
    private readonly Lock _slowestLock = new();
    private long _slowestSuppressedTicks;
    private DateTimeOffset _slowestSuppressedStartedUtc;

    public AppendDiagnostics(ILogger? logger, TimeProvider timeProvider)
    {
        _logger = logger;
        _time = timeProvider;
        _gate = new LogRateGate(TimeSpan.FromSeconds(1), timeProvider);
    }

    /// <summary>The connection is open: records its wait, returns the start of the batch.</summary>
    public static long ConnectionOpened(long started)
    {
        long opened = Stopwatch.GetTimestamp();
        ConnectionWait.Record(Stopwatch.GetElapsedTime(started, opened).TotalMilliseconds, AppendTag);
        return opened;
    }

    /// <summary>
    /// The batch returned on <paramref name="connection"/> (still open, no reader active): records its duration and, for
    /// a slow append whose line the gate lets through, reads the session's waits and writes the line.
    /// </summary>
    public Task BatchFinishedAsync(SqlConnection connection, long started, long opened, CancellationToken cancellationToken)
    {
        long finished = Stopwatch.GetTimestamp();
        double statementMs = Stopwatch.GetElapsedTime(opened, finished).TotalMilliseconds;
        StatementDuration.Record(statementMs, AppendTag);

        return Stopwatch.GetElapsedTime(started, finished).TotalMilliseconds < SlowThresholdMs || _logger is null || !_logger.IsEnabled(LogLevel.Warning)
            ? Task.CompletedTask
            : SlowAsync(_logger, connection, started, opened, finished, statementMs, cancellationToken);
    }

    private async Task SlowAsync(ILogger logger, SqlConnection connection, long started, long opened, long finished, double statementMs, CancellationToken cancellationToken)
    {
        long totalTicks = finished - started;
        double totalMs = Stopwatch.GetElapsedTime(started, finished).TotalMilliseconds;
        DateTimeOffset startedUtc = _time.GetUtcNow() - Stopwatch.GetElapsedTime(started);
        if (!_gate.TryEnter(out long suppressed))
        {
            // Slow path only (an append of 100 ms or more): the slowest one not written, for the next line.
            lock (_slowestLock)
            {
                if (totalTicks > _slowestSuppressedTicks)
                {
                    _slowestSuppressedTicks = totalTicks;
                    _slowestSuppressedStartedUtc = startedUtc;
                }
            }

            return;
        }

        double slowestSuppressedMs;
        DateTimeOffset slowestStartedUtc;
        lock (_slowestLock)
        {
            slowestSuppressedMs = _slowestSuppressedTicks * 1000.0 / Stopwatch.Frequency;
            slowestStartedUtc = _slowestSuppressedStartedUtc;
            _slowestSuppressedTicks = 0;
        }

        string waits;
        try
        {
            waits = await ReadSessionWaitsAsync(connection, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            waits = "not read (cancelled)";
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            waits = ex is SqlException sql
                ? string.Create(CultureInfo.InvariantCulture, $"not read (SQL error {sql.Number})")
                : "not read";
        }

        SlowAppend(
            logger,
            totalMs,
            Stopwatch.GetElapsedTime(started, opened).TotalMilliseconds,
            statementMs,
            Utc(startedUtc),
            waits,
            suppressed,
            slowestSuppressedMs,
            suppressed > 0 ? Utc(slowestStartedUtc) : "-");
    }

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static async Task<string> ReadSessionWaitsAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(SessionWaitsSql, connection) { CommandTimeout = 2 };
        await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken);
        var text = new StringBuilder();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (text.Length > 0)
            {
                text.Append(", ");
            }

            // wait type, total ms (tasks, longest ms): e.g. "LCK_M_X 512 ms (1, max 512)".
            text.Append(CultureInfo.InvariantCulture, $"{reader.GetString(0)} {reader.GetInt64(2)} ms ({reader.GetInt64(1)}, max {reader.GetInt64(3)})");
        }

        return text.Length == 0 ? "none" : text.ToString();
    }

    [LoggerMessage(EventId = 1092, Level = LogLevel.Warning,
        Message = "Slow message append: {TotalMs:0.0} ms (connection {ConnectionMs:0.0} ms, batch {BatchMs:0.0} ms), started {StartedUtc}; SQL session waits: {Waits}; {Suppressed} more slow appends since the last line, the slowest {SlowestSuppressedMs:0.0} ms started {SlowestStartedUtc}.")]
    private static partial void SlowAppend(
        ILogger logger, double totalMs, double connectionMs, double batchMs, string startedUtc, string waits, long suppressed, double slowestSuppressedMs, string slowestStartedUtc);
}
