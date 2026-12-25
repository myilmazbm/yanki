using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Operations;
using Yanki.Data.Operations;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>
/// Runs on every node, whatever its roles (T11: the listener is always on): starts <see cref="MinuteMetricsCollector"/>,
/// closes each UTC minute on its boundary and writes the closed minutes to <c>metrics_1m</c> every
/// <see cref="OperationsOptions.MetricsFlushIntervalSeconds"/> (a row is always one minute of one node). While SQL is
/// unavailable the rows wait, up to <see cref="MaxPendingRows"/>; older ones are given up first. On stop the minute in
/// progress is closed and written once more within a short limit.
/// </summary>
public sealed partial class MinuteMetricsService(
    MinuteMetricsCollector collector,
    SqlOperationsStore store,
    INodeInfo node,
    IOptions<OperationsOptions> options,
    TimeProvider time,
    ILogger<MinuteMetricsService> logger) : BackgroundService
{
    /// <summary>Rows kept while SQL fails (about half an hour of the catalog).</summary>
    public const int MaxPendingRows = 1_200;

    private static readonly TimeSpan FinalWriteLimit = TimeSpan.FromSeconds(5);

    private readonly List<MetricRow> _pending = [];
    private readonly TimeSpan _flushInterval = TimeSpan.FromSeconds(options.Value.MetricsFlushIntervalSeconds);
    private readonly LogRateGate _failureGate = new(TimeSpan.FromMinutes(5), time);
    private DateTime _lastWrite = DateTime.MinValue;
    private DateTime _lastClosed = DateTime.MinValue;

    /// <summary>
    /// Closes the minute that started at <paramref name="bucket"/> and queues its rows. A bucket at or before the last
    /// closed one is skipped (a delay that wakes a little early or a wall clock that steps back would otherwise close the
    /// same minute twice and queue rows with the key of rows already queued or written). Returns whether it closed.
    /// </summary>
    internal bool CloseMinute(DateTime bucket)
    {
        if (bucket <= _lastClosed)
        {
            return false;
        }

        _lastClosed = bucket;
        _pending.AddRange(collector.Rotate(bucket, node.NodeId));
        return true;
    }

    /// <summary>Writes what is queued. Returns the rows written.</summary>
    internal async Task<int> WritePendingAsync(CancellationToken cancellationToken)
    {
        int written = 0;
        try
        {
            while (_pending.Count > 0)
            {
                int take = Math.Min(_pending.Count, SqlOperationsStore.MaxRowsPerStatement);
                List<MetricRow> chunk = _pending.GetRange(0, take);
                await store.WriteMetricsAsync(node.NodeId, chunk, cancellationToken);
                _pending.RemoveRange(0, take);
                written += take;
                OperationsMetrics.MetricRowsWritten(take, OperationsMetrics.RowResults.Ok);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Failed(ex);

            if (ex is Microsoft.Data.SqlClient.SqlException || _pending.Count > MaxPendingRows)
            {
                // A statement error would fail again; a long outage gives up the oldest rows.
                int drop = ex is Microsoft.Data.SqlClient.SqlException ? _pending.Count : _pending.Count - MaxPendingRows;
                _pending.RemoveRange(0, drop);
                OperationsMetrics.MetricRowsWritten(drop, OperationsMetrics.RowResults.Failed);
            }
        }

        return written;
    }

    private void Failed(Exception exception)
    {
        if (_failureGate.TryEnter(out _))
        {
            int waiting = _pending.Count;
            string kind = exception switch
            {
                DataUnavailableException unavailable => unavailable.Failure.Kind,
                Microsoft.Data.SqlClient.SqlException => "sql_error",
                _ => exception.GetType().Name,
            };
            LogWriteFailed(logger, waiting, kind);
        }
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A minute that fails is logged and the next one runs; the metrics must not cost the node.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        collector.Start();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                DateTime now = time.GetUtcNow().UtcDateTime;
                // Never aim at a minute already closed: after an early wake-up "now" is still in that minute.
                DateTime current = MinuteOf(now);
                DateTime next = (current > _lastClosed ? current : _lastClosed.AddMinutes(1)).AddMinutes(1);
                await Task.Delay(next - now, time, stoppingToken);

                try
                {
                    _ = CloseMinute(next.AddMinutes(-1));
                    if (next - _lastWrite >= _flushInterval)
                    {
                        _lastWrite = next;
                        await WritePendingAsync(stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // The next turn waits for the next minute's end, whatever this one met.
                    Failed(ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: close the minute in progress and write once more below.
        }

        _ = CloseMinute(MinuteOf(time.GetUtcNow().UtcDateTime));
        using var last = new CancellationTokenSource(FinalWriteLimit, time);
        try
        {
            await WritePendingAsync(last.Token);
        }
        catch (OperationCanceledException)
        {
            // The rows of the last minutes are lost with the process.
        }
    }

    /// <summary>The start of the UTC minute of <paramref name="value"/>.</summary>
    internal static DateTime MinuteOf(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Utc);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.OperationsFirst + 50, Level = LogLevel.Warning,
        Message = "Writing the minute metrics failed ({Kind}); {Pending} rows wait for the next attempt (at most one line per 5 minutes).")]
    private static partial void LogWriteFailed(ILogger logger, int pending, string kind);
}
