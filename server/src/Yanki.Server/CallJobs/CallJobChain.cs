using Yanki.Core.Data;
using Yanki.Core.Hosting;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (T4): one chain of passes in the job queue, which has no repeating job. A pass is a job of
/// <see cref="CallJobPass.JobType"/>; when it is done, the node that ran it completes it and puts its successor into the
/// queue under the same de-duplication key (the type), due <see cref="CallJobPass.Interval"/> later. The queue's unique
/// key on a pending or running job's de-duplication key is what keeps exactly one chain per cluster, whatever the number
/// of <c>api</c> nodes: every <c>api</c> node runs this loop and any of them may run the next pass, but only the one whose
/// claim holds runs it.
/// </summary>
/// <remarks>
/// <para><b>Each tick</b> (every <see cref="CallJobPass.PollInterval"/>) a node claims a due pass of the type (one
/// statement, the queue's own claim). Every <see cref="CallJobPass.HousekeepingInterval"/> it also releases a claim older
/// than <see cref="CallJobPass.StaleClaim"/> (its node died in the middle of a pass) and offers the chain (an enqueue with
/// the key, which inserts nothing while a pass is pending or running): a chain lost between a completion and its
/// successor's insert, or never started, starts again.</para>
/// <para><b>Two nodes never work the same pass.</b> A claim is exclusive (the queue's <c>UPDLOCK, READPAST</c>), and a
/// pass is cancelled at <see cref="CallJobPass.Budget"/>, before its claim can go stale and be released to another node;
/// the margin between the two covers a clock skew between nodes of up to that difference (the claim's time is the
/// claiming node's clock, the cutoff the releasing node's). A node whose claim was released anyway (a pause longer than
/// the margin) finds its completion refused (the queue's fencing) and puts no successor in. Even then the passes'
/// writes stay safe: every call write is guarded by the call's version and a repeated decision changes nothing.</para>
/// <para><b>A pass that fails</b> is logged (5100) and counted; the chain goes on: the pass is completed and its
/// successor written as for a pass that succeeded.</para>
/// <para><b>Take-over times</b> (the constants are each pass's): a node that dies between passes costs nothing (the next
/// pass is a pending job any node claims when due); one that dies during a pass leaves it to another node after at most
/// <see cref="CallJobPass.StaleClaim"/> + <see cref="CallJobPass.HousekeepingInterval"/> + <see cref="CallJobPass.PollInterval"/>.</para>
/// </remarks>
internal sealed class CallJobChain(
    CallJobPass pass,
    IJobQueue jobs,
    INodeInfo node,
    TimeProvider time,
    CallJobsMetrics metrics,
    ILogger logger)
{
    /// <summary>Attempts of a pass's job: one claim normally; a released claim is retried up to this many times.</summary>
    internal const int MaxAttempts = 100;

    private readonly string[] _types = [pass.JobType];
    private DateTimeOffset _nextHousekeeping = DateTimeOffset.MinValue;

    /// <summary>The pass this chain runs.</summary>
    public CallJobPass Pass => pass;

    /// <summary>
    /// The loop of one <c>api</c> node: housekeeping when due, a claim, the pass when claimed. Returns when
    /// <paramref name="stoppingToken"/> is cancelled.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A background loop must log and continue; an escaping exception would stop the host.")]
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                string job = pass.Name;
                CallJobsLog.PassFailed(logger, job, ex);
            }

            try
            {
                await Task.Delay(pass.PollInterval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One tick: housekeeping when due, then at most one pass. Returns whether this node ran a pass.</summary>
    public async Task<bool> TickAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (now >= _nextHousekeeping)
        {
            _nextHousekeeping = now + pass.HousekeepingInterval;
            await HousekeepAsync(cancellationToken);
        }

        IReadOnlyList<ClaimedJob> claimed = await jobs.ClaimAsync(node.NodeId, _types, 1, cancellationToken);
        if (claimed.Count == 0)
        {
            return false;
        }

        await RunClaimedAsync(claimed[0], cancellationToken);
        return true;
    }

    /// <summary>Releases a stale claim of the type and offers the chain (makes its job when none is pending or running).</summary>
    public async Task HousekeepAsync(CancellationToken cancellationToken)
    {
        int released = await jobs.RequeueStaleAsync(pass.JobType, pass.StaleClaim, cancellationToken);
        if (released > 0)
        {
            string job = pass.JobType;
            CallJobsLog.StaleReleased(logger, job, released);
        }

        await jobs.EnqueueAsync(pass.JobType, CallJobPass.EmptyState, runAt: null, dedupeKey: pass.JobType, MaxAttempts, cancellationToken);
    }

    /// <summary>Runs the claimed pass within its budget, then completes it and writes its successor.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed pass is logged and the chain goes on (T4).")]
    internal async Task RunClaimedAsync(ClaimedJob claim, CancellationToken stoppingToken)
    {
        string job = pass.Name;
        string state = claim.Payload;
        string next = CallJobPass.EmptyState;
        bool stopping = false;
        using (var limit = new CancellationTokenSource(pass.Budget, time))
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, limit.Token))
        {
            try
            {
                next = await pass.RunAsync(state, budget.Token) ?? CallJobPass.EmptyState;
                metrics.Pass(job, "ok");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // The node stops: the pass is handed on at once (below), due now, with the state it was given.
                stopping = true;
                next = state;
            }
            catch (OperationCanceledException)
            {
                metrics.Pass(job, "overrun");
                long budgetMs = (long)pass.Budget.TotalMilliseconds;
                CallJobsLog.PassOverran(logger, job, budgetMs);
            }
            catch (Exception ex)
            {
                metrics.Pass(job, "failed");
                CallJobsLog.PassFailed(logger, job, ex);
            }
        }

        // Completed only while the claim holds; then the successor (the key is free once this job is completed). A node
        // that stops hands the pass on due now, within a few seconds of its own; if that fails, the claim goes stale.
        using var handOver = new CancellationTokenSource(HandOverTimeout, time);
        CancellationToken token = stopping ? handOver.Token : stoppingToken;
        if (await jobs.CompleteAsync(claim, token))
        {
            DateTimeOffset due = stopping ? time.GetUtcNow() : time.GetUtcNow() + pass.Interval;
            await jobs.EnqueueAsync(pass.JobType, next, due, pass.JobType, MaxAttempts, token);
        }

        if (stopping)
        {
            stoppingToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>The longest a stopping node spends handing its pass on.</summary>
    internal static readonly TimeSpan HandOverTimeout = TimeSpan.FromSeconds(5);
}

/// <summary>One kind of pass of a chain (<see cref="CallJobChain"/>): its job type, its pace and its work.</summary>
internal abstract class CallJobPass
{
    /// <summary>The payload of a pass that hands nothing to the next.</summary>
    public const string EmptyState = "{}";

    /// <summary>The pass's short name (logs, metric tag).</summary>
    public abstract string Name { get; }

    /// <summary>The job type, also the chain's de-duplication key.</summary>
    public abstract string JobType { get; }

    /// <summary>From one pass's end to the next pass being due.</summary>
    public abstract TimeSpan Interval { get; }

    /// <summary>How often a node tries to claim a due pass.</summary>
    public abstract TimeSpan PollInterval { get; }

    /// <summary>How often a node releases a stale claim and offers the chain.</summary>
    public abstract TimeSpan HousekeepingInterval { get; }

    /// <summary>The age after which a pass's claim is released to another node (its node died).</summary>
    public abstract TimeSpan StaleClaim { get; }

    /// <summary>The longest a pass may run; well below <see cref="StaleClaim"/>.</summary>
    public abstract TimeSpan Budget { get; }

    /// <summary>The pass's work, given the state the previous pass handed on; returns the state for the next one (null: none).</summary>
    public abstract Task<string?> RunAsync(string state, CancellationToken cancellationToken);
}

/// <summary>
/// The call jobs on an <c>api</c> node (T4: only <c>api</c> nodes join the broadcast the hints need): the ring chain and
/// the reconciliation chain, each in its own loop so a slow media node never delays a ring.
/// </summary>
internal sealed class CallJobsWorker(
    CallRingPass ring,
    CallReconcilePass reconcile,
    IJobQueue jobs,
    INodeInfo node,
    TimeProvider time,
    CallJobsMetrics metrics,
    ILogger<CallJobsWorker> logger) : BackgroundService
{
    /// <summary>The chains of this node (tests drive them directly).</summary>
    internal CallJobChain Ring { get; } = new(ring, jobs, node, time, metrics, logger);

    /// <summary>The reconciliation's chain.</summary>
    internal CallJobChain Reconcile { get; } = new(reconcile, jobs, node, time, metrics, logger);

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Ring.RunAsync(stoppingToken), Reconcile.RunAsync(stoppingToken));
}
