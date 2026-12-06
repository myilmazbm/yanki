using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Server.FileMessages;

/// <summary>
/// M4 (T10 "Yayın"): the handler of <see cref="FileJobs.VerdictPublishJobType"/> on <c>api</c> nodes. The verdict's
/// write (<see cref="IAttachmentVerdictWriter.WriteAsync"/>) commits this job with every revision it takes, so no
/// publication is lost to a node that stops or a publish that fails once; an <c>api</c> node claims it and publishes
/// through <see cref="IAttachmentVerdictPublisher"/>. Every <c>api</c> node runs one; the queue hands each job to one of
/// them. When the scan published directly on an <c>api</c> node it completes the job by its key, so this handler never
/// sees it; only a job claimed here before that completion publishes the same rev a second time, which is harmless to
/// clients (docs/protocol.md "<c>rev</c> kuralı").
/// </summary>
/// <remarks>
/// The loop claims a batch, publishes each, completes it, and polls again after <see cref="IdleDelay"/> when the queue
/// was empty. A claim of this type goes stale after <see cref="StaleClaim"/> (a node died in the middle) and is released
/// by this loop, independent of the table-wide window other workers use. Failures are recorded on the job (retried with
/// backoff by the queue) and logged without ids beyond the job's.
/// </remarks>
internal sealed partial class VerdictPublishWorker(
    IJobQueue jobs,
    IAttachmentVerdictPublisher publisher,
    INodeInfo node,
    TimeProvider time,
    ILogger<VerdictPublishWorker> logger) : BackgroundService
{
    /// <summary>The wait before the next claim after one that found nothing.</summary>
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);

    /// <summary>The age after which a claim of this job type is released again.</summary>
    internal static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(1);

    private const int BatchSize = 32;

    private static readonly string[] JobTypes = [FileJobs.VerdictPublishJobType];

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A background loop must log and continue; an escaping exception would stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset nextRequeue = time.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            int handled = 0;
            try
            {
                if (time.GetUtcNow() >= nextRequeue)
                {
                    nextRequeue = time.GetUtcNow() + StaleClaim;
                    await jobs.RequeueStaleAsync(FileJobs.VerdictPublishJobType, StaleClaim, stoppingToken);
                }

                handled = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogLoopFailed(logger, ex);
            }

            if (handled == 0)
            {
                try
                {
                    await Task.Delay(IdleDelay, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Claims and publishes one batch; returns how many jobs were claimed.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed publication is recorded on its job, which the queue retries with backoff.")]
    internal async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ClaimedJob> claimed = await jobs.ClaimAsync(node.NodeId, JobTypes, BatchSize, cancellationToken);
        foreach (ClaimedJob job in claimed)
        {
            if (FileJobs.TryReadVerdictPublishPayload(job.Payload) is not { } publication)
            {
                // Not a payload this package wrote: nothing to publish, ever.
                await jobs.CompleteAsync(job, cancellationToken);
                continue;
            }

            try
            {
                await publisher.PublishAsync(publication, cancellationToken);
                await jobs.CompleteAsync(job, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await jobs.FailAsync(job, "Interrupted by node shutdown.", CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                LogPublishFailed(logger, ex, job.Id, job.Attempts);
                await jobs.FailAsync(job, ex.GetType().Name, CancellationToken.None);
            }
        }

        return claimed.Count;
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileMessagesFirst + 1, Level = LogLevel.Warning, Message = "The file verdict publication loop failed; retrying on the next tick.")]
    private static partial void LogLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileMessagesFirst + 2, Level = LogLevel.Warning, Message = "File verdict publication job {JobId} failed on attempt {Attempt}; the queue retries it.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception, Guid jobId, int attempt);
}
