using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Data;
using Yanki.Core.Hosting;

namespace Yanki.Identity.Directory;

/// <summary>
/// Runs on every worker node (role gated since M2): the scheduler enqueues the sync job of each enabled
/// Active Directory source whose interval has passed since its last report, and the worker claims and runs
/// <c>ad-sync</c> jobs.
/// The job queue's dedupe key keeps one live job per source; the syncer's leader lock keeps one run.
/// </summary>
/// <remarks>Every failure is logged and retried on the next tick; the loop never stops the host.</remarks>
internal sealed partial class DirectorySyncWorker(
    DirectoryStore store,
    DirectorySyncer syncer,
    IJobQueue jobs,
    IServiceProvider services,
    TimeProvider timeProvider,
    IOptions<DirectoryOptions> options,
    ILogger<DirectorySyncWorker> logger) : BackgroundService
{
    private readonly DirectoryOptions _options = options.Value;

    private string WorkerId =>
        services.GetService<INodeInfo>()?.NodeId ?? Environment.MachineName + "-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A background loop must log and continue; an escaping exception would stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.SyncEnabled)
        {
            return;
        }

        if (!await DelayAsync(_options.StartDelay, stoppingToken))
        {
            return;
        }

        DateTimeOffset nextSchedule = timeProvider.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (timeProvider.GetUtcNow() >= nextSchedule)
                {
                    nextSchedule = timeProvider.GetUtcNow() + _options.SchedulerInterval;
                    await ScheduleDueAsync(stoppingToken);
                    await jobs.RequeueStaleAsync(_options.StaleJobTimeout, stoppingToken);
                }

                await RunClaimedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogLoopFailed(logger, ex);
            }

            if (!await DelayAsync(_options.WorkerPollInterval, stoppingToken))
            {
                return;
            }
        }
    }

    /// <summary>Enqueues the sync of every enabled source that is due. Returns how many were enqueued (or found pending).</summary>
    internal async Task<int> ScheduleDueAsync(CancellationToken cancellationToken)
    {
        int due = 0;
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        foreach (DirectorySource source in await store.ListActiveDirectorySourcesAsync(enabledOnly: true, cancellationToken))
        {
            TimeSpan interval = _options.DefaultSyncInterval;
            try
            {
                if (ActiveDirectorySourceConfig.Parse(source.Config).SyncIntervalMinutes is { } minutes)
                {
                    interval = TimeSpan.FromMinutes(minutes);
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                // The run reports the invalid configuration; schedule it at the default interval.
            }

            if (await store.LatestReportAsync(source.Id, cancellationToken) is { } last && now - last.At < interval)
            {
                continue;
            }

            await DirectorySyncTrigger.EnqueueAsync(jobs, source.Id, cancellationToken);
            due++;
        }

        return due;
    }

    /// <summary>Claims and runs at most one sync job. Returns true when one was run.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any failure of a run is recorded on its job, which is then retried with backoff.")]
    internal async Task<bool> RunClaimedAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ClaimedJob> claimed = await jobs.ClaimAsync(WorkerId, [DirectorySyncTrigger.JobType], 1, cancellationToken);
        if (claimed.Count == 0)
        {
            return false;
        }

        ClaimedJob job = claimed[0];
        if (DirectorySyncTrigger.ParsePayload(job.Payload) is not { } sourceId)
        {
            await jobs.CompleteAsync(job, cancellationToken);
            return true;
        }

        try
        {
            SyncRunOutcome outcome = await syncer.RunAsync(sourceId, cancellationToken);
            LogRunFinished(logger, sourceId, outcome);
            await jobs.CompleteAsync(job, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await jobs.FailAsync(job, "Interrupted by node shutdown.", CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            LogRunFailed(logger, ex, sourceId);
            string message = ex.GetType().Name + ": " + ex.Message;
            await jobs.FailAsync(job, message.Length <= 1000 ? message : message[..1000], CancellationToken.None);
        }

        return true;
    }

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, timeProvider, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(EventId = 4121, Level = LogLevel.Warning, Message = "Directory sync loop failed; retrying on the next tick.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4122, Level = LogLevel.Debug, Message = "Directory sync job of source {SourceId} finished: {Outcome}.")]
    private static partial void LogRunFinished(ILogger logger, Guid sourceId, SyncRunOutcome outcome);

    [LoggerMessage(EventId = 4123, Level = LogLevel.Warning, Message = "Directory sync job of source {SourceId} failed; it is retried with backoff.")]
    private static partial void LogRunFailed(ILogger logger, Exception exception, Guid sourceId);
}
