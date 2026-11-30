using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Data.Search;

namespace Yanki.Search.Hosting;

/// <summary>
/// Sweeps <c>message_changes</c> (T9; docs/data-model.md "Saklama"): rows older than <c>ChangeRetentionHours</c>, never
/// past what the slowest search node that still counts has read. Runs on <c>worker</c> nodes, so the table is swept in a
/// cluster without search nodes too. Idempotent small batches with a pause between them: any number of workers may run
/// it, and edits writing at the other end of the key never wait on it.
/// </summary>
public sealed class ChangeSweepService(
    ISearchNodeSql sql,
    IOptions<SearchOptions> options,
    TimeProvider time,
    SearchNodeMetrics metrics,
    ILogger<ChangeSweepService> logger) : BackgroundService
{
    /// <summary>How often a sweep runs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>Rows one statement deletes at most (below SQL Server's lock escalation threshold of 5,000).</summary>
    public const int BatchSize = 1_000;

    /// <summary>Most batches one sweep runs; the rest waits for the next sweep.</summary>
    public const int MaxBatchesPerSweep = 500;

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    /// <summary>One sweep: batches until one deletes less than a full batch.</summary>
    /// <returns>Rows deleted.</returns>
    public async Task<int> SweepOnceAsync(CancellationToken cancellationToken)
    {
        TimeSpan retention = TimeSpan.FromHours(options.Value.ChangeRetentionHours);
        int total = 0;
        for (int i = 0; i < MaxBatchesPerSweep; i++)
        {
            int deleted = await sql.SweepChangesAsync(retention, BatchSize, cancellationToken);
            total += deleted;
            metrics.Swept(deleted);
            if (deleted < BatchSize)
            {
                break;
            }

            await Task.Delay(Pause, time, cancellationToken);
        }

        if (total > 0)
        {
            SearchNodeLog.Swept(logger, total);
        }

        return total;
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed sweep runs again at the next interval; it must not stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await SweepOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    SearchNodeLog.SweepFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is stopping.
        }
    }
}
