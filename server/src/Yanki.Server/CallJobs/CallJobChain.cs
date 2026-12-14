using Yanki.Core.Data;
using Yanki.Core.Hosting;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (T4): one chain of passes in the job queue, which has no repeating job. The chain is one row of
/// <see cref="CallJobPass.JobType"/> (its de-duplication key is the type): a node claims it when due and runs the pass;
/// when the pass is done, the same node puts the row back, pending, due <see cref="CallJobPass.Interval"/> later and
/// carrying the next pass's state (<see cref="IJobQueue.RescheduleAsync"/>). A pass leaves no row behind: the table
/// holds one row per chain however long the chain runs (m5-integration-merge; until then every pass completed its row
/// and inserted a successor, about 31,700 completed rows a day). The queue's unique key on a pending or running job's
/// de-duplication key is what keeps exactly one chain per cluster, whatever the number of <c>api</c> nodes: every
/// <c>api</c> node runs this loop and any of them may run the next pass, but only the one whose claim holds runs it.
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
/// the margin) finds the return of the row refused (the queue's fencing) and changes nothing. Even then the passes'
/// writes stay safe: every call write is guarded by the call's version and a repeated decision changes nothing.</para>
/// <para><b>A pass that fails</b> is logged (5100) and counted; the chain goes on: the row is put back as for a pass
/// that succeeded.</para>
/// <para><b>At rest</b> (<see cref="CallJobsGate"/>: no media node configured and no call ringing or live) a node runs no
/// pass, claims nothing and offers nothing; at each of the gate's checks it releases a stale claim of the type and deletes
/// the chain's pending row once that row has been due for <see cref="AbandonedAfter"/> (a row another node still keeps
/// is never that overdue), so a cluster at rest holds no row a few minutes after its last call.</para>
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
    ILogger logger,
    CallJobsGate? gate = null)
{
    /// <summary>
    /// Claims of the chain's row allowed in a row without a pass that ended (each pass that ends gives this many again):
    /// a row whose claim is released this many times running is dead-lettered and the next offer starts the chain anew.
    /// </summary>
    internal const int MaxAttempts = 100;

    private readonly string[] _types = [pass.JobType];
    private DateTimeOffset _nextHousekeeping = DateTimeOffset.MinValue;
    private DateTimeOffset _nextRestCleanup = DateTimeOffset.MinValue;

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

    /// <summary>
    /// One tick: at rest (the node's <see cref="CallJobsGate"/> says so), the rest's cleanup when due and nothing else;
    /// otherwise housekeeping when due, then at most one pass. Returns whether this node ran a pass.
    /// </summary>
    public async Task<bool> TickAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (gate is not null && !await gate.ShouldRunAsync(cancellationToken))
        {
            if (now >= _nextRestCleanup)
            {
                _nextRestCleanup = now + CallJobsGate.CheckInterval;
                await RestAsync(cancellationToken);
            }

            // On waking, the chain is offered at once.
            _nextHousekeeping = DateTimeOffset.MinValue;
            return false;
        }

        _nextRestCleanup = DateTimeOffset.MinValue;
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

    /// <summary>
    /// The chain at rest holds no row: a claim of the type left by a node that died is released, then the pending row is
    /// deleted once it has been due for <see cref="AbandonedAfter"/>. A row a live node is running is left to it, and so is
    /// a pending row that is not that overdue: another node may still keep the chain (it has a media node configured, or
    /// its gate saw a call this node's older check did not), and such a node claims a due row within a poll. A row nobody
    /// keeps goes at a later check.
    /// </summary>
    public async Task RestAsync(CancellationToken cancellationToken)
    {
        await jobs.RequeueStaleAsync(pass.JobType, pass.StaleClaim, cancellationToken);
        DateTimeOffset dueBefore = time.GetUtcNow() - AbandonedAfter;
        await jobs.RemovePendingAsync(pass.JobType, dueBefore, cancellationToken);
    }

    /// <summary>
    /// How long a chain's pending row must have been due before a resting node deletes it: far beyond the polls and the
    /// housekeeping of a node that keeps the chain (seconds), and beyond a clock skew between nodes of that order.
    /// </summary>
    internal static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(1);

    /// <summary>Runs the claimed pass within its budget, then puts the chain's row back for the next pass.</summary>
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

        // The row goes back, pending, only while the claim holds (one fenced statement). A node that stops hands the pass
        // on due now, within a few seconds of its own; if that fails, the claim goes stale.
        using var handOver = new CancellationTokenSource(HandOverTimeout, time);
        CancellationToken token = stopping ? handOver.Token : stoppingToken;
        DateTimeOffset due = stopping ? time.GetUtcNow() : time.GetUtcNow() + pass.Interval;
        await jobs.RescheduleAsync(claim, next, due, MaxAttempts, token);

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
    CallJobsGate gate,
    ILogger<CallJobsWorker> logger) : BackgroundService
{
    /// <summary>The chains of this node (tests drive them directly).</summary>
    internal CallJobChain Ring { get; } = new(ring, jobs, node, time, metrics, logger, gate);

    /// <summary>The reconciliation's chain.</summary>
    internal CallJobChain Reconcile { get; } = new(reconcile, jobs, node, time, metrics, logger, gate);

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Ring.RunAsync(stoppingToken), Reconcile.RunAsync(stoppingToken));
}
