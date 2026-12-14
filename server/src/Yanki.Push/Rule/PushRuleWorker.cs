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
/// runs the rule, renews its claim every <see cref="RenewInterval"/>, and every <see cref="RollInterval"/> completes it and
/// writes a new one carrying the rule's cursor, which it claims again; a node that stops hands the job (with the cursor)
/// over the same way, and a node that dies leaves a claim that the others release after <see cref="StaleClaim"/>. The new
/// owner continues from the cursor when it was stored less than <see cref="PushRuleEngine.MaxReplay"/> ago, and otherwise
/// starts from now (P33 b; the payload carries when it was written). With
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

    /// <summary>How often the owner writes its cursor into a new job.</summary>
    public static readonly TimeSpan RollInterval = TimeSpan.FromSeconds(30);

    /// <summary>The age after which an owner's claim is released (the owner died).</summary>
    public static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(20);

    /// <summary>Concurrent requests to the push services (or the relay).</summary>
    public const int SendWorkers = 8;

    private const int JobAttempts = 1_000;
    private static readonly string[] JobTypes = [JobType];

    private ClaimedJob? _claim;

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
                            nextRoll = now + RollInterval;
                        }
                    }

                    if (_claim is not null)
                    {
                        await engine.RunPassAsync(stoppingToken);
                        sender.PumpRetries();
                        now = time.GetUtcNow();
                        if (now >= nextRoll)
                        {
                            nextRoll = now + RollInterval;
                            nextRenew = now + RenewInterval;
                            await RollAsync(stoppingToken);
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
        RuleState state = ReadState(_claim.Payload);
        engine.Reset(state.After, state.Ringing, state.At);
        PushLog.RuleOwned(logger, transports.Route.ToString());
        return true;
    }

    /// <summary>Writes the cursor into a new job and claims it again (another node may take it in between: then it owns).</summary>
    private async Task RollAsync(CancellationToken cancellationToken)
    {
        ClaimedJob claim = _claim!;
        if (!await jobs.CompleteAsync(claim, cancellationToken))
        {
            Lose();
            return;
        }

        await jobs.EnqueueAsync(JobType, WriteState(engine), dedupeKey: JobType, maxAttempts: JobAttempts, cancellationToken: cancellationToken);
        IReadOnlyList<ClaimedJob> claimed = await jobs.ClaimAsync(node.NodeId, JobTypes, 1, cancellationToken);
        if (claimed.Count == 0)
        {
            Lose();
            return;
        }

        // The job just written carries this node's own cursor: the engine keeps its state.
        _claim = claimed[0];
    }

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
            if (await jobs.CompleteAsync(claim, limit.Token))
            {
                await jobs.EnqueueAsync(JobType, WriteState(engine), dedupeKey: JobType, maxAttempts: JobAttempts, cancellationToken: limit.Token);
            }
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
    /// The job's payload: the rule's cursor, the ringing rows already told (their end is told as missed) and when it was
    /// written (P33 b: a cursor stored more than a minute ago is not continued).
    /// </summary>
    private string WriteState(PushRuleEngine engine) => WriteState(engine.Cursor, engine.RingingSnapshot(MaxHandedRinging), time.GetUtcNow());

    internal static string WriteState(Guid? cursor, IReadOnlyList<(Guid CallId, Guid UserId)> ringing, DateTimeOffset at) =>
        cursor is null && ringing.Count == 0
            ? "{}"
            : JsonSerializer.Serialize(new StatePayload(cursor, ringing.Count == 0 ? null : [.. ringing.Select(r => new RingKey(r.CallId, r.UserId))], at));

    internal static RuleState ReadState(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return new RuleState(null, [], null);
        }

        try
        {
            StatePayload? state = JsonSerializer.Deserialize<StatePayload>(payload);
            return new RuleState(state?.After, [.. (state?.Ringing ?? []).Select(r => (r.C, r.U))], state?.At);
        }
        catch (JsonException)
        {
            return new RuleState(null, [], null);
        }
    }

    /// <param name="After">The cursor.</param>
    /// <param name="Ringing">The ringing rows already told.</param>
    /// <param name="At">When the payload was written; null in a payload of a build before P33.</param>
    internal sealed record RuleState(Guid? After, IReadOnlyList<(Guid CallId, Guid UserId)> Ringing, DateTimeOffset? At);

    private sealed record StatePayload(Guid? After, RingKey[]? Ringing, DateTimeOffset? At);

    private sealed record RingKey(Guid C, Guid U);
}
