using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>Timings of <see cref="FileCheckWorker"/> (constants of the design; tests shorten them).</summary>
/// <param name="PollInterval">Wait before the next claim when the queue was empty.</param>
/// <param name="MaintenanceInterval">How often the stale claims are released and pending files without a job are found.</param>
/// <param name="OrphanGrace">A pending file younger than this is not an orphan yet (its complete may still be enqueueing).</param>
/// <param name="OrphanBatch">Orphans handled per maintenance.</param>
public sealed record FileCheckTimings(TimeSpan PollInterval, TimeSpan MaintenanceInterval, TimeSpan OrphanGrace, int OrphanBatch)
{
    /// <summary>The product's values.</summary>
    public static FileCheckTimings Default { get; } =
        new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), 100);
}

/// <summary>
/// Runs <see cref="FileJobs.CheckJobType"/> jobs on <c>worker</c> nodes (M4 plan T13): at most
/// <see cref="MaxConcurrentChecks"/> files at once, each through <see cref="FileCheckProcessor"/>. Its maintenance
/// releases the job type's stale claims after <c>Yanki:Files:ScanJobStaleSeconds</c> and finds pending files that have no
/// live job: such a file past its deadline ends "could not be scanned" (timed out), one whose last job ended in the dead
/// letters ends "could not be scanned" (dead-lettered), any other gets a job. Every pending file past its deadline ends
/// "could not be scanned" (timed out), also one whose job is queued or running.
/// </summary>
/// <remarks>
/// A job whose run fails is failed in the queue (backoff); when that failure dead-letters it, the worker writes the
/// dead-letter verdict at once. A claim lost to a crash on its last attempt is dead-lettered by the stale sweep instead,
/// and the next maintenance writes that verdict. A run that met an unreadable share, a file not stored yet, or a node
/// shutdown spends no attempt: its job is ended and the maintenance gives the still-pending file a new one, so only the
/// scan deadline bounds those retries and the dead letters keep the repeated failures of the provider or of the check
/// itself. Several workers may run the maintenance at once: enqueueing dedupes,
/// and the maintenance writes its verdicts only for a file still pending.
/// <para><b>The node's own proof.</b> Each maintenance pass starts one look at the proof (m4-files-av (b)): the automatic
/// renewal (<see cref="ScannerProofRenewal"/>), then the review of the proof's signals. The look runs beside the
/// maintenance, never inside it, because the renewal calls the provider: a proof call that hangs must not stop the claims'
/// renewal, the deadline or the stuck-call report. A pass skips the look while the previous one still runs (one at a time);
/// a proof call that hangs is watched like a file's (<see cref="ScanCallWatch.BeginProof"/>, event 4323).</para>
/// <para><b>A provider call that hangs</b> (closing audit, line 3). The maintenance runs in its own loop, on its own
/// schedule, never behind the scan slots: two provider calls that never return hold both slots and stop the claims, but
/// not the deadline. A file whose call is still running at its deadline, and every file queued behind it, ends "could
/// not be scanned" (timed out) at its own deadline. The call's later answer follows the verdict writer's rule: a late
/// "harmful" is written over "could not be scanned" (with its content removal and audit line), every other late answer is
/// discarded with event 4317 (<c>FileCheckProcessor.SettleLateAnswerAsync</c>).
/// The maintenance writes event 4316 once for each call that became stuck (<see cref="ScanCallWatch"/>). No thread is
/// abandoned and no slot is added: a native call cannot be cancelled, and more stuck calls help nobody. A stop waits for
/// the running calls only as long as the host's shutdown time allows.</para>
/// <para><b>A live worker keeps its claims.</b> The stale window (<c>ScanJobStaleSeconds</c>) is for a worker that died,
/// not for one that is alive and busy: first thing in every maintenance pass, before the stale sweep, the worker renews
/// the claim of every job it is running at that moment (inside the provider call or not: a long read from a slow share is
/// the same case). It renews the claims it holds in memory, one by one, never "every running job with my worker id": the
/// worker id is the node's id and survives a restart, and the claims of the process that ran before must go stale, not be
/// kept alive by its successor. A renewal that finds its claim lost changes nothing else (the verdict's write is fenced on
/// the claim). When the renewals cannot reach SQL the claim of a blocked call can still go stale and its job come back:
/// on this node that job is ended without a second call and the file gets no new job while the call runs.</para>
/// </remarks>
public sealed class FileCheckWorker(
    FileCheckProcessor processor,
    FileCheckStore store,
    IJobQueue jobs,
    IOptions<FilesOptions> options,
    INodeInfo node,
    TimeProvider time,
    FileCheckTimings timings,
    ScanCallWatch calls,
    ILogger<FileCheckWorker> logger,
    ScannerProofRenewal? renewal = null) : BackgroundService
{
    /// <summary>Files checked at once on one node (T13: two 100 MiB scans run in parallel in ~150 ms).</summary>
    public const int MaxConcurrentChecks = 2;

    private readonly SemaphoreSlim _slots = new(MaxConcurrentChecks, MaxConcurrentChecks);
    private readonly ConcurrentDictionary<Guid, Task> _running = new();

    // The claims of the jobs this process is running now (a claim is a value: id and attempts tell two claims of one job
    // apart). Added right after the claim, removed when its run ends.
    private readonly ConcurrentDictionary<ClaimedJob, byte> _held = new();

    // The look at the node's proof (renewal, then review): started by the maintenance loop only, never awaited by it.
    private Task _proofLook = Task.CompletedTask;

    private string WorkerId => node.NodeId;

    /// <summary>
    /// One maintenance pass: the held claims renewed, the stale claims released, then the pending files past their deadline
    /// and the orphans. Returns (released, handled).
    /// </summary>
    public async Task<(int Released, int Orphans)> MaintainAsync(CancellationToken cancellationToken)
    {
        // First, so the sweep below never releases a claim this live worker holds.
        await RenewHeldClaimsAsync(cancellationToken).ConfigureAwait(false);

        int released = await jobs.RequeueStaleAsync(
            FileJobs.CheckJobType,
            TimeSpan.FromSeconds(options.Value.ScanJobStaleSeconds),
            cancellationToken).ConfigureAwait(false);

        DateTime now = time.GetUtcNow().UtcDateTime;
        TimeSpan deadline = TimeSpan.FromMinutes(options.Value.ScanDeadlineMinutes);

        // Past the deadline whatever its job does (queued behind stuck calls, or its own call stuck): the lasting state.
        IReadOnlyList<Guid> late = await store.ListPendingPastAsync(now - deadline, timings.OrphanBatch, cancellationToken).ConfigureAwait(false);
        foreach (Guid id in late)
        {
            await processor.EndUncheckedAsync(id, ScanDetail.TimedOut, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<OrphanAttachment> orphans = await store.ListOrphansAsync(now - timings.OrphanGrace, timings.OrphanBatch, cancellationToken)
            .ConfigureAwait(false);
        foreach (OrphanAttachment orphan in orphans)
        {
            if (now - orphan.CreatedAt >= deadline)
            {
                await processor.EndUncheckedAsync(orphan.Id, ScanDetail.TimedOut, cancellationToken).ConfigureAwait(false);
            }
            else if (await store.LastEndedCheckJobAsync(orphan.Id, orphan.CreatedAt, cancellationToken).ConfigureAwait(false) == JobState.Dead)
            {
                await processor.EndUncheckedAsync(orphan.Id, ScanDetail.DeadLettered, cancellationToken).ConfigureAwait(false);
            }
            else if (!calls.IsRunning(orphan.Id))
            {
                // A file whose job was ended beside a call still running here (RunAsync) gets none: it would come back to
                // the same call every pass. The call, or the deadline above, decides that file.
                await FileJobs.EnqueueCheckAsync(jobs, orphan.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        return (released, late.Count + orphans.Count);
    }

    /// <summary>
    /// Renews, one by one, the claims this process holds in memory (never a query by worker id). A claim found lost is left
    /// alone: the run that holds it writes nothing (its verdict is fenced on the claim) and drops it when it ends.
    /// </summary>
    private async Task RenewHeldClaimsAsync(CancellationToken cancellationToken)
    {
        foreach (ClaimedJob claim in _held.Keys)
        {
            await jobs.RenewAsync(claim, WorkerId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Claims and runs at most one job, waiting for it. Returns false when the queue had none. For tests.</summary>
    public async Task<bool> RunOneAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ClaimedJob> claimed = await jobs.ClaimAsync(WorkerId, [FileJobs.CheckJobType], 1, cancellationToken).ConfigureAwait(false);
        if (claimed.Count == 0)
        {
            return false;
        }

        ClaimedJob job = claimed[0];
        _held[job] = 0;
        try
        {
            await RunAsync(job, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _held.TryRemove(job, out _);
        }

        return true;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!processor.CanRun)
        {
            FileScanLog.NoVerdictWriter(logger);
            return;
        }

        // Its own loop: the deadline must not wait for a scan slot (two stuck provider calls hold both).
        Task maintenance = MaintainLoopAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _slots.WaitAsync(stoppingToken).ConfigureAwait(false);
                IReadOnlyList<ClaimedJob> claimed;
                try
                {
                    claimed = await jobs.ClaimAsync(WorkerId, [FileJobs.CheckJobType], 1, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    _slots.Release();
                    FileScanLog.MaintenanceFailed(logger, ex.GetType().Name);
                    await Task.Delay(timings.PollInterval, time, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (claimed.Count == 0)
                {
                    _slots.Release();
                    await Task.Delay(timings.PollInterval, time, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // Tracked before it starts, so a run that ends at once cannot be removed before it was added.
                ClaimedJob job = claimed[0];
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _running[job.Id] = done.Task;
                _held[job] = 0;
                _ = Task.Run(
                    async () =>
                    {
                        try
                        {
                            await RunAsync(job, stoppingToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            _held.TryRemove(job, out _);
                            _running.TryRemove(job.Id, out _);
                            _slots.Release();
                            done.SetResult();
                        }
                    },
                    CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
        finally
        {
            await maintenance.ConfigureAwait(false);
            await Task.WhenAll(_running.Values.Append(_proofLook)).ConfigureAwait(false);
        }
    }

    /// <summary>The maintenance every <see cref="FileCheckTimings.MaintenanceInterval"/>, the first at once; ends with the stop.</summary>
    private async Task MaintainLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(timings.MaintenanceInterval, time);
            do
            {
                await MaintainSafelyAsync(stoppingToken).ConfigureAwait(false);
                StartProofLook(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>Event 4316 once for each provider call that became stuck since the last maintenance.</summary>
    private void ReportStuckCalls()
    {
        foreach (StuckScanCall call in calls.NewlyStuck())
        {
            if (call.IsProof)
            {
                FileScanLog.ProofCallStuck(logger, call.StartedAt, call.Deadline);
            }
            else
            {
                FileScanLog.ScanCallStuck(logger, call.AttachmentId, call.StartedAt, call.Deadline);
            }
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _slots.Dispose();
        base.Dispose();
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any failure of one run is recorded in the queue (retry or dead letter); it never ends the worker.")]
    private async Task RunAsync(ClaimedJob job, CancellationToken cancellationToken)
    {
        if (!FileJobs.TryReadCheckPayload(job.Payload, out Guid attachmentId))
        {
            // A payload no code writes: failed like any run (it ends in the dead letters); there is no attachment to end.
            await FailAsync(job, null, "The payload is not a file check payload.").ConfigureAwait(false);
            return;
        }

        if (calls.IsRunning(attachmentId))
        {
            // This node's provider call for the file is still running (its claim went stale while the call blocked and
            // the job came back): a second call beside it would only take a second slot. The claim is ended without
            // spending an attempt; the running call, or the deadline, decides the file.
            await ReleaseAsync(job).ConfigureAwait(false);
            return;
        }

        try
        {
            await processor.CheckAsync(attachmentId, job, cancellationToken).ConfigureAwait(false);
            await jobs.CompleteAsync(job, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A shutdown is not a failure of the file: the claim is ended without spending an attempt (a restart during
            // the last attempt must not dead-letter the file), and the maintenance of a running worker, here after the
            // restart or on another node, gives the still-pending file a new job.
            FileScanLog.Interrupted(logger);
            await ReleaseAsync(job).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            string message = ex is ScannerFailedException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
            await FailAsync(job, attachmentId, message.Length <= 1000 ? message : message[..1000]).ConfigureAwait(false);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A claim that cannot be ended now goes stale and is released by the sweep.")]
    private async Task ReleaseAsync(ClaimedJob job)
    {
        try
        {
            await jobs.CompleteAsync(job, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FileScanLog.MaintenanceFailed(logger, ex.GetType().Name);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Recording a failure must not replace it with a second one; the maintenance finds what is left.")]
    private async Task FailAsync(ClaimedJob job, Guid? attachmentId, string error)
    {
        FileScanLog.AttemptFailed(logger, job.Attempts, job.MaxAttempts, error);
        try
        {
            JobState? state = await jobs.FailAsync(job, error, CancellationToken.None).ConfigureAwait(false);
            if (state == JobState.Dead && attachmentId is { } id)
            {
                await processor.EndUncheckedAsync(id, ScanDetail.DeadLettered, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            FileScanLog.MaintenanceFailed(logger, ex.GetType().Name);
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed maintenance is retried at the next interval; only the stop ends its loop, which nothing restarts.")]
    private async Task MaintainSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            ReportStuckCalls();
            (int released, int orphans) = await MaintainAsync(cancellationToken).ConfigureAwait(false);
            if (released > 0 || orphans > 0)
            {
                FileScanLog.Maintained(logger, released, orphans);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            FileScanLog.MaintenanceFailed(logger, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Starts the look at the node's proof beside the maintenance, unless the previous look still runs (a proof call that
    /// hangs keeps one look, never a pile of them). Called from the maintenance loop only.
    /// </summary>
    private void StartProofLook(CancellationToken cancellationToken)
    {
        if (!_proofLook.IsCompleted)
        {
            return;
        }

        _proofLook = Task.Run(() => LookAtProofAsync(cancellationToken), CancellationToken.None);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A failed look is retried at the next interval; it must not stop the checks.")]
    private async Task LookAtProofAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The node's own proof (m4-files-av (b)): made when none matches the provider now or the stored one nears its
            // age, never because the service started; a failed attempt waits a growing pause.
            if (renewal is not null)
            {
                await renewal.RenewIfDueAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            FileScanLog.MaintenanceFailed(logger, ex.GetType().Name);
        }

        try
        {
            // The proof's signals (expired, about to expire, Defender off) must not wait for the next upload.
            await processor.ReviewProofAsync(cancellationToken, renewsItself: renewal?.RenewsItself == true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            FileScanLog.MaintenanceFailed(logger, ex.GetType().Name);
        }
    }
}
