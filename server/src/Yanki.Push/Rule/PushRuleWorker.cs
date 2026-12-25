using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Push.Sender;

namespace Yanki.Push.Rule;

/// <summary>
/// M5 (T15 a): runs the push rule on exactly one <c>api</c> node at a time, the way M4's verdict publication is a job an
/// <c>api</c> node owns. Ownership is one row of the job queue (<see cref="JobType"/>, single-flight on
/// <see cref="JobType"/> as its key): every <c>api</c> node offers it every few seconds and the one whose claim succeeds
/// runs the rule, renews its claim every <see cref="RenewInterval"/>, and every <see cref="RollInterval"/> puts the same row
/// back carrying the rule's cursor and claims it again (P47 a: the job is one row, as M5's call chains are, so no completed
/// row is left behind); a node that stops hands the job (with the cursor) over by putting the row back the same way, and a
/// node that dies leaves a claim that the others release after <see cref="StaleClaim"/>. The new
/// owner continues from the cursor when the job was without an owner for less than <see cref="PushRuleEngine.MaxReplay"/>
/// by SQL Server's clock, and otherwise starts from now (P33 b, P39 a: <see cref="StartOf"/>); a new owner writes its own
/// job right after its first pass (tried again at every pass until it succeeds), so that the job's stamps and the clock
/// offset it carries are of one node. With
/// <c>Yanki:Push:Enabled</c> off nothing runs: no job is written, nothing is read, nothing is sent (K4).
/// </summary>
internal sealed class PushRuleWorker(
    IOptions<PushOptions> options,
    IJobQueue jobs,
    INodeInfo node,
    PushRuleEngine engine,
    PushSender sender,
    PushTransportResolver transports,
    TimeProvider time,
    ILogger<PushRuleWorker> logger) : BackgroundService
{
    /// <summary>The job type and its single-flight key.</summary>
    public const string JobType = "push-rule";

    /// <summary>The owner's pace: a pass, then this wait.</summary>
    public static readonly TimeSpan PassInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How often a node that does not own the rule offers to take it.</summary>
    public static readonly TimeSpan OfferInterval = TimeSpan.FromSeconds(2);

    /// <summary>How often the owner renews its claim.</summary>
    public static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(5);

    /// <summary>How often the owner writes its cursor into the job (the roll).</summary>
    public static readonly TimeSpan RollInterval = TimeSpan.FromSeconds(30);

    /// <summary>The age after which an owner's claim is released (the owner died).</summary>
    public static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(20);

    /// <summary>Concurrent requests to the push services (or the relay).</summary>
    public const int SendWorkers = 8;

    private const int JobAttempts = 1_000;
    private static readonly string[] JobTypes = [JobType];

    private ClaimedJob? _claim;

    /// <summary>This node's clock less SQL Server's, as last read (written into the job with the cursor).</summary>
    private TimeSpan _offset;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A background loop must log and continue; an escaping exception would stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        Task sending = sender.RunAsync(SendWorkers, stoppingToken);
        DateTimeOffset nextOffer = time.GetUtcNow();
        DateTimeOffset nextRenew = DateTimeOffset.MaxValue;
        DateTimeOffset nextRoll = DateTimeOffset.MaxValue;
        bool stamped = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    DateTimeOffset now = time.GetUtcNow();
                    if (_claim is null && now >= nextOffer)
                    {
                        nextOffer = now + OfferInterval;
                        if (await TryTakeAsync(stoppingToken))
                        {
                            nextRenew = now + RenewInterval;

                            // The job taken carries the previous owner's offset while this node stamps it: written anew
                            // after the first pass (P39 a).
                            nextRoll = now;
                            stamped = false;
                        }
                    }

                    if (_claim is not null)
                    {
                        await engine.RunPassAsync(stoppingToken);
                        sender.PumpRetries();
                        now = time.GetUtcNow();
                        if (now >= nextRoll)
                        {
                            // Until this node's first roll after a take succeeds, the job pairs this node's stamps
                            // with the previous owner's offset: that roll is tried again at the next pass (P39 a).
                            DateTimeOffset rolled = now + RollInterval;
                            nextRoll = stamped ? rolled : now;
                            nextRenew = now + RenewInterval;
                            await RollAsync(stoppingToken);
                            nextRoll = rolled;
                            stamped = true;
                        }
                        else if (now >= nextRenew)
                        {
                            nextRenew = now + RenewInterval;
                            if (!await jobs.RenewAsync(_claim, node.NodeId, stoppingToken))
                            {
                                Lose();
                            }
                        }
                    }
                    else
                    {
                        // Not (or no longer) the owner: a push this node already decided and put aside is still its to send.
                        // Reached only when the offer above got its answer from SQL Server.
                        sender.PumpRetries();
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    PushLog.RulePassFailed(logger, ex);
                }

                try
                {
                    await Task.Delay(_claim is null ? OfferInterval : PassInterval, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            await HandOverAsync();
            try
            {
                await sending;
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        }
    }

    /// <summary>Whether this node runs the rule now (tests).</summary>
    internal bool Owns => _claim is not null;

    private async Task<bool> TryTakeAsync(CancellationToken cancellationToken)
    {
        await jobs.RequeueStaleAsync(JobType, StaleClaim, cancellationToken);
        await jobs.EnqueueAsync(JobType, "{}", dedupeKey: JobType, maxAttempts: JobAttempts, cancellationToken: cancellationToken);
        IReadOnlyList<ClaimedJob> claimed = await jobs.ClaimAsync(node.NodeId, JobTypes, 1, cancellationToken);
        if (claimed.Count == 0)
        {
            return false;
        }

        _claim = claimed[0];
        RuleStart start = StartOf(_claim);
        engine.Reset(start.After, start.Ringing);
        PushLog.RuleOwned(logger, transports.Route.ToString());
        return true;
    }

    /// <summary>
    /// Where a new ownership starts (P33 b, P39 a): the stored cursor and the ringing rows it handed over when the job was
    /// without an owner for at most <see cref="PushRuleEngine.MaxReplay"/>, otherwise nothing (from SQL Server's clock,
    /// nothing replayed). How long is read in the claim itself (<see cref="ClaimedJob.Idle"/>: SQL Server's clock less
    /// the previous owner's last renewal, or the hand-over's write) and corrected by the clock offset the previous owner
    /// wrote into the job, so neither node's clock nor its difference from SQL Server's counts. An ordinary change of
    /// owner after a node's death arrives at about 22 s (the last renewal, the 20 s stale claim, the 2 s offer). A
    /// payload without the offset (an earlier build) counts as written on SQL Server's clock; a claim that says nothing
    /// (a queue without <see cref="ClaimedJob.Idle"/>) continues.
    /// </summary>
    internal static RuleStart StartOf(ClaimedJob claim)
    {
        RuleState state = ReadState(claim.Payload);
        TimeSpan? unowned = claim.Idle + (state.Offset ?? TimeSpan.Zero);
        return state.After is not null && unowned > PushRuleEngine.MaxReplay
            ? new RuleStart(null, [], unowned, StartedFromNow: true)
            : new RuleStart(state.After, state.Ringing, unowned, StartedFromNow: false);
    }

    /// <summary>Writes the cursor into the job and claims it again (another node may take it in between: then it owns).</summary>
    private async Task RollAsync(CancellationToken cancellationToken)
    {
        // Read before the job is put back: a failed read leaves the claim held (renewed or rolled at the next pass).
        _offset = await engine.ReadClockOffsetAsync(cancellationToken);
        ClaimedJob? claimed = await RollJobAsync(jobs, _claim!, WriteState(engine), time.GetUtcNow(), node.NodeId, cancellationToken);
        if (claimed is null)
        {
            Lose();
            return;
        }

        // The job just written carries this node's own cursor: the engine keeps its state.
        _claim = claimed;
    }

    /// <summary>
    /// The roll's two statements (P47 a): the held row is put back, pending and due at once, with the new payload
    /// (<see cref="PutBackAsync"/>), then claimed again. Null when the claim was no longer held or another node claimed
    /// the row in between (it owns the rule now). The row keeps its id: the jobs table holds one row of the job's type
    /// for as long as the rule runs.
    /// </summary>
    internal static async Task<ClaimedJob?> RollJobAsync(
        IJobQueue jobs,
        ClaimedJob claim,
        string payload,
        DateTimeOffset now,
        string nodeId,
        CancellationToken cancellationToken)
    {
        if (!await PutBackAsync(jobs, claim, payload, now, cancellationToken))
        {
            return null;
        }

        IReadOnlyList<ClaimedJob> claimed = await jobs.ClaimAsync(nodeId, [claim.JobType], 1, cancellationToken);
        return claimed.Count == 0 ? null : claimed[0];
    }

    /// <summary>
    /// Puts the held row back, pending, due at <paramref name="now"/> and carrying <paramref name="payload"/> (the roll and
    /// the hand-over). The row's stamps are then those of a fresh write: its claim time is cleared and its last write is
    /// <paramref name="now"/> by this node's clock, so the claim after it measures <see cref="ClaimedJob.Idle"/> from this
    /// write, as it measured from the enqueue of the successor row before P47 a. False when the claim is no longer held.
    /// </summary>
    internal static Task<bool> PutBackAsync(IJobQueue jobs, ClaimedJob claim, string payload, DateTimeOffset now, CancellationToken cancellationToken) =>
        jobs.RescheduleAsync(claim, payload, now, JobAttempts, cancellationToken);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed hand-over leaves a stale claim that the other nodes release; stopping must go on.")]
    private async Task HandOverAsync()
    {
        if (_claim is not { } claim)
        {
            return;
        }

        _claim = null;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await PutBackAsync(jobs, claim, WriteState(engine), time.GetUtcNow(), limit.Token);
        }
        catch (Exception)
        {
            // The claim goes stale and another api node releases it.
        }

        PushLog.RuleReleased(logger);
    }

    private void Lose()
    {
        _claim = null;
        engine.Reset(null);
        PushLog.RuleReleased(logger);
    }

    /// <summary>The ringing rows handed to the next owner at most (a ring past it may be pushed again by the next owner).</summary>
    internal const int MaxHandedRinging = 5_000;

    /// <summary>
    /// The job's payload: the rule's cursor, the ringing rows already told (their end is told as missed), this node's clock
    /// offset from SQL Server's (P39 a) and when it was written. The write time is no longer read (P39 a replaced it); it
    /// is still written for a node of an earlier build during a rolling upgrade, whose own rule (P33 b) reads it.
    /// </summary>
    private string WriteState(PushRuleEngine engine) =>
        WriteState(engine.Cursor, engine.RingingSnapshot(MaxHandedRinging), time.GetUtcNow(), _offset);

    internal static string WriteState(Guid? cursor, IReadOnlyList<(Guid CallId, Guid UserId)> ringing, DateTimeOffset at, TimeSpan offset) =>
        cursor is null && ringing.Count == 0
            ? "{}"
            : JsonSerializer.Serialize(new StatePayload(
                cursor,
                ringing.Count == 0 ? null : [.. ringing.Select(r => new RingKey(r.CallId, r.UserId))],
                at,
                (long)offset.TotalMilliseconds));

    internal static RuleState ReadState(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return new RuleState(null, [], null);
        }

        try
        {
            StatePayload? state = JsonSerializer.Deserialize<StatePayload>(payload);
            return new RuleState(
                state?.After,
                [.. (state?.Ringing ?? []).Select(r => (r.C, r.U))],
                state?.OffsetMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        }
        catch (JsonException)
        {
            return new RuleState(null, [], null);
        }
    }

    /// <param name="After">The cursor.</param>
    /// <param name="Ringing">The ringing rows already told.</param>
    /// <param name="Offset">The writing node's clock less SQL Server's; null in a payload of an earlier build.</param>
    internal sealed record RuleState(Guid? After, IReadOnlyList<(Guid CallId, Guid UserId)> Ringing, TimeSpan? Offset);

    /// <param name="After">The cursor to continue from; null: from SQL Server's clock.</param>
    /// <param name="Ringing">The handed-over ringing rows followed.</param>
    /// <param name="Unowned">How long the job was without an owner by SQL Server's clock; null when the claim did not say.</param>
    /// <param name="StartedFromNow">A stored cursor was dropped as too old (diagnostic, tests).</param>
    internal sealed record RuleStart(Guid? After, IReadOnlyList<(Guid CallId, Guid UserId)> Ringing, TimeSpan? Unowned, bool StartedFromNow);

    /// <param name="After">The cursor.</param>
    /// <param name="Ringing">The ringing rows already told.</param>
    /// <param name="At">When it was written (read by the P33 b rule of an earlier build only).</param>
    /// <param name="OffsetMs">The writing node's clock less SQL Server's, in milliseconds (P39 a).</param>
    private sealed record StatePayload(Guid? After, RingKey[]? Ringing, DateTimeOffset? At, long? OffsetMs);

    private sealed record RingKey(Guid C, Guid U);
}
