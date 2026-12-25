using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Data.Operations;

/// <summary>
/// The retention sweeper of m3-ops (K11 c, T11; docs/data-model.md "Saklama"): on worker nodes, every
/// <see cref="OperationsOptions.RetentionSweepIntervalMinutes"/>, deletes the rows older than their configured days from
/// <c>metrics_1m</c>, <c>client_errors</c>, <c>loss_audits</c> and the ended rows of <c>jobs</c> (succeeded after
/// <see cref="OperationsOptions.CompletedJobRetentionDays"/>, dead or cancelled after
/// <see cref="OperationsOptions.FailedJobRetentionDays"/>), in batches of
/// <see cref="BatchSize"/> rows, each its own short statement, with a pause between batches so the sweep never holds a
/// lock for long or crowds the log. The audit log (<c>audit_logs</c>) is never swept. Idempotent: several worker nodes may
/// sweep at once.
/// </summary>
public sealed class RetentionSweeper(
    SqlOperationsStore store,
    IOptions<OperationsOptions> options,
    TimeProvider time,
    ILogger<RetentionSweeper> logger) : BackgroundService
{
    /// <summary>Rows per delete statement (below SQL Server's lock escalation threshold of 5,000).</summary>
    internal const int BatchSize = 1_000;

    /// <summary>Batches per table and sweep; what is left waits for the next sweep.</summary>
    internal const int MaxBatchesPerTable = 500;

    /// <summary>Pause between two batches.</summary>
    internal static readonly TimeSpan BatchPause = TimeSpan.FromMilliseconds(50);

    /// <summary>The first sweep after start (not at once: a starting node has other work).</summary>
    internal static readonly TimeSpan FirstSweepDelay = TimeSpan.FromMinutes(2);

    private readonly OperationsOptions _options = options.Value;

    /// <summary>One sweep of every table. Returns the rows deleted per table.</summary>
    public async Task<IReadOnlyDictionary<RetentionTable, long>> SweepOnceAsync(CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(time);
        var result = new Dictionary<RetentionTable, long>();
        foreach ((RetentionTable table, int days) in Tables())
        {
            DateTime cutoff = table == RetentionTable.LossAudits ? now.Date.AddDays(-days) : now.AddDays(-days);
            long deleted = 0;
            string name = TableName(table);
            try
            {
                for (int batch = 0; batch < MaxBatchesPerTable; batch++)
                {
                    int rows = await store.DeleteOlderAsync(table, cutoff, BatchSize, cancellationToken);
                    deleted += rows;
                    if (rows < BatchSize)
                    {
                        break;
                    }

                    await Task.Delay(BatchPause, time, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                OperationsLog.SweepFailed(logger, name, ex);
            }

            OperationsMetrics.Retention(name, deleted);
            if (deleted > 0)
            {
                OperationsLog.Swept(logger, deleted, name, cutoff);
            }

            result[table] = deleted;
        }

        return result;
    }

    /// <summary>The tag and log name of a table.</summary>
    internal static string TableName(RetentionTable table) => table switch
    {
        RetentionTable.Metrics => "metrics_1m",
        RetentionTable.ClientErrors => "client_errors",
        RetentionTable.LossAudits => "loss_audits",
        RetentionTable.Jobs => "jobs",
        RetentionTable.FailedJobs => "jobs",
        _ => throw new ArgumentOutOfRangeException(nameof(table), table, null),
    };

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstSweepDelay, time, stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_options.RetentionSweepIntervalMinutes), time);
            do
            {
                await SweepOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private (RetentionTable Table, int Days)[] Tables() =>
    [
        (RetentionTable.Metrics, _options.MetricsRetentionDays),
        (RetentionTable.ClientErrors, _options.ClientErrorRetentionDays),
        (RetentionTable.LossAudits, _options.LossAuditRetentionDays),
        (RetentionTable.Jobs, _options.CompletedJobRetentionDays),
        (RetentionTable.FailedJobs, _options.FailedJobRetentionDays),
    ];
}
