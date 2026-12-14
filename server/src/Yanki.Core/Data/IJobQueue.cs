using Yanki.Core.Domain;

namespace Yanki.Core.Data;

/// <summary>
/// A job handed to a worker by <see cref="IJobQueue.ClaimAsync"/>.
/// </summary>
/// <param name="Id">Job row id.</param>
/// <param name="JobType">Handler discriminator.</param>
/// <param name="Payload">Handler input as JSON.</param>
/// <param name="Attempts">Attempt number of this claim, starting at 1.</param>
/// <param name="MaxAttempts">Attempts after which the job is dead-lettered.</param>
public sealed record ClaimedJob(Guid Id, string JobType, string Payload, int Attempts, int MaxAttempts)
{
    /// <summary>
    /// How long before this claim the row was last held or written, read in the claim's own statement: SQL Server's clock
    /// at the claim less the row's last stamp, which is the last renewal of the claim before it when that claim was
    /// released as stale (a release keeps it), and otherwise the row's last write (its enqueue, or a failed attempt). The
    /// stamp was written with the clock of the node that wrote it, so this is off by that node's difference from SQL
    /// Server's clock (M5 P39 a: the push rule's job carries it to correct for). Null when the queue does not say.
    /// </summary>
    public TimeSpan? Idle { get; init; }
}

/// <summary>
/// Durable background job queue backed by a single SQL Server table. Claims use
/// <c>WITH (ROWLOCK, READPAST, UPDLOCK)</c> so N workers drain it without blocking each other and
/// every job is handed out exactly once. There is no separate broker product.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "This is a queue; the suffix is the clearest possible name for it.")]
public interface IJobQueue
{
    /// <summary>Default attempts before a job is dead-lettered.</summary>
    public const int DefaultMaxAttempts = 5;

    /// <summary>
    /// Enqueues a job. When <paramref name="dedupeKey"/> is given and a job with that key is still
    /// pending or running, nothing is inserted and that job's id is returned.
    /// </summary>
    /// <param name="jobType">Handler discriminator.</param>
    /// <param name="payload">Handler input as JSON.</param>
    /// <param name="runAt">Earliest execution time; null means "now".</param>
    /// <param name="dedupeKey">Optional single-flight key.</param>
    /// <param name="maxAttempts">Attempts before dead-lettering.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<Guid> EnqueueAsync(
        string jobType,
        string payload,
        DateTimeOffset? runAt = null,
        string? dedupeKey = null,
        int maxAttempts = DefaultMaxAttempts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims up to <paramref name="maxJobs"/> due jobs for <paramref name="workerId"/>,
    /// oldest <c>run_at</c> first. Pass an empty <paramref name="jobTypes"/> to claim any type.
    /// </summary>
    Task<IReadOnlyList<ClaimedJob>> ClaimAsync(
        string workerId,
        IReadOnlyCollection<string> jobTypes,
        int maxJobs,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks a running job as succeeded. The claim is the fencing token: the update applies only while
    /// the row is still running with the <see cref="ClaimedJob.Attempts"/> value of
    /// <paramref name="claim"/>, so a worker whose claim went stale and was re-claimed cannot complete
    /// someone else's attempt. Returns false when the claim is no longer held.
    /// </summary>
    Task<bool> CompleteAsync(ClaimedJob claim, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renews a claim its worker still holds: sets the claim's time to now, so the stale sweeps
    /// (<see cref="RequeueStaleAsync(TimeSpan, CancellationToken)"/>) leave the job of a live, busy worker alone. Fenced as
    /// <see cref="CompleteAsync"/> is, and on the worker as well: the update applies only while the row is still running
    /// with the <see cref="ClaimedJob.Attempts"/> value of <paramref name="claim"/> and is locked by
    /// <paramref name="workerId"/>. A worker renews the claims it holds in memory, one by one; a claim left by an earlier
    /// process under the same worker id is not renewed and goes stale. Returns false, changing nothing, when the claim is
    /// no longer held.
    /// </summary>
    /// <param name="claim">The claim as <see cref="ClaimAsync"/> returned it.</param>
    /// <param name="workerId">The worker id the claim was taken with.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<bool> RenewAsync(ClaimedJob claim, string workerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the pending job that holds <paramref name="dedupeKey"/> as succeeded without running it, when nobody holds it:
    /// a job already claimed (running), finished or absent is left alone. For a caller that did the job's work itself and
    /// wants to spare the queue a repeat (M4: a verdict published directly completes its publication job). A claimer that
    /// races this call either finds the row completed or keeps its claim; the job never runs twice because of it. Returns
    /// true when a pending job was completed.
    /// </summary>
    /// <param name="dedupeKey">The single-flight key the job was written with.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<bool> CompletePendingAsync(string dedupeKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a running job its worker still holds back into the queue, pending, due at <paramref name="runAt"/> and carrying
    /// <paramref name="payload"/>: for a standing job that runs again and again (M5's call chains), which keeps one row
    /// instead of completing a row and inserting its successor at every run. Fenced as <see cref="CompleteAsync"/> is. The
    /// claim count is kept (it is the fence); the job may be claimed <paramref name="maxAttempts"/> more times before it
    /// is dead-lettered. Returns false, changing nothing, when the claim is no longer held.
    /// </summary>
    /// <param name="claim">The claim as <see cref="ClaimAsync"/> returned it.</param>
    /// <param name="payload">The payload of the job's next run.</param>
    /// <param name="runAt">When the job is due again.</param>
    /// <param name="maxAttempts">Claims allowed from now on before the job is dead-lettered.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<bool> RescheduleAsync(
        ClaimedJob claim,
        string payload,
        DateTimeOffset runAt,
        int maxAttempts = DefaultMaxAttempts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the pending job that holds <paramref name="dedupeKey"/>, leaving no row behind: for a standing job that is
    /// stopped while nothing needs it (M5's call chains at rest). Only a job due before <paramref name="dueBefore"/> is
    /// deleted: a standing job some worker still keeps is claimed within moments of being due and put back due later, so
    /// its row is never long overdue, and a worker that decides nothing needs the job (from its own view, which may be
    /// older or configured differently) cannot take the row from under one that does. A job claimed (running), finished,
    /// due at or after <paramref name="dueBefore"/> or absent is left alone. Returns true when a pending job was deleted.
    /// </summary>
    /// <param name="dedupeKey">The single-flight key the job was written with.</param>
    /// <param name="dueBefore">Only a job whose <c>run_at</c> is earlier than this is deleted.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<bool> RemovePendingAsync(string dedupeKey, DateTimeOffset dueBefore, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a failed attempt. Reschedules with exponential backoff, or moves the job to
    /// <see cref="JobState.Dead"/> once <c>attempts >= max_attempts</c>. Fenced on the claim like
    /// <see cref="CompleteAsync"/>. Returns the resulting state, or null when the claim is no longer
    /// held and nothing was changed.
    /// </summary>
    Task<JobState?> FailAsync(ClaimedJob claim, string errorMessage, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases jobs whose worker died once their claim is older than <paramref name="lockTimeout"/>:
    /// back to <see cref="JobState.Pending"/>, or to <see cref="JobState.Dead"/> when the lost claim
    /// was already the last allowed attempt, so a job that kills its worker is not retried forever.
    /// The released row keeps its <c>locked_at</c> (the lost claim's last renewal, <see cref="ClaimedJob.Idle"/>).
    /// Returns the number of jobs released.
    /// </summary>
    Task<int> RequeueStaleAsync(TimeSpan lockTimeout, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="RequeueStaleAsync(TimeSpan, CancellationToken)"/>, but only for jobs of <paramref name="jobType"/>, with
    /// that type's own staleness window (M4 T13: the scan job's claim goes stale long before the table-wide window of
    /// the other callers). The table-wide sweep still applies to the type as well, so a typed window is useful only
    /// when it is shorter. Returns the number of jobs released.
    /// </summary>
    /// <param name="jobType">The only type released.</param>
    /// <param name="lockTimeout">Age after which a claim of that type is stale.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<int> RequeueStaleAsync(string jobType, TimeSpan lockTimeout, CancellationToken cancellationToken = default);
}
