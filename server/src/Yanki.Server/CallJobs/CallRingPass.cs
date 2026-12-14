using Yanki.Core.Calls;
using Yanki.Data.Calls;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (T1 d, T4, P10, P17): the ring chain's pass, every <see cref="IntervalSeconds"/> seconds on one <c>api</c> node of
/// the cluster. It reads the calls with a ringing row (<see cref="ICallStore.ReadRingingAsync"/>: the ringing index with
/// its whole literal predicate) and for each one:
/// <list type="bullet">
/// <item>the deadline passed (the server's clock decides, never a client's): <see cref="CallRingTimeoutEvent"/> through the
/// state machine and the store; every row that still rings becomes missed, a call nobody answered ends missed, an answered
/// group call goes on; the hints follow the write as m5-calls built them. A transition a request made first (an accept,
/// a decline, a cancel, an accept after the deadline that already rang the call out) is found by the guarded write and
/// left alone (the timeout then changes nothing);</item>
/// <item>the deadline is ahead: the call is announced again to the people whose own rows ring
/// (<see cref="ICallHints.AnnounceAsync"/>, with the time left), so a device whose first hint was lost rings within a pass
/// interval; it stops by itself at the deadline (the hints skip a row past it, and the pass then rings the call out).</item>
/// </list>
/// A call whose room was never placed (its start died between the row and the placement, or is still placing) is never
/// announced (P20), but its deadline applies as to any other call: it ends missed, told only to its conversation, with no
/// card.
/// </summary>
/// <remarks>
/// <para><b>Pace and bounds.</b> A pass every <see cref="IntervalSeconds"/> s after the previous one's end, claimed within
/// a poll (<see cref="CallJobPass.PollInterval"/>, 1 s) of being due. The gap between two announcements of one call is
/// therefore the interval, plus up to the poll, plus the pass's own duration (the call sits at about the same place in
/// each pass, read in deadline order): 3 s + at most 1 s + the pass, plus, with several api nodes, the skew between their
/// clocks (the node that ends a pass sets the next one's due time from its own clock, and the claiming node compares it
/// with its own). <see cref="CallContract.MaxReannounceSeconds"/> (5 s) holds while the pass and the skew together stay
/// under a second. Measured (diagnostic; docs/data-model.md, the call jobs' paragraph; one api node, so no skew): an idle
/// pass 0.2 ms; a pass over 300 ringing calls 9 ms at p50 and 29 ms at worst, SQL only (the announcements went to a
/// recording stand-in, not the mesh), so about 4.03 s at worst on one node. A ring whose first hint was lost and that began right after a pass read the
/// index waits for that pass to end too: 3 s + 1 s + two passes. A deadline is applied at most the same gap late (a device
/// stops by itself at the deadline it was given; the late write only tells the missed rows and ends the call). A node that
/// dies during a pass leaves it to another node after at most <see cref="StaleClaimSeconds"/> + 2 + 1 = 9 s, less than a
/// ring lasts (<see cref="CallContract.MinRingSeconds"/> is 10, the default 30). Each pass is cancelled at
/// <see cref="BudgetSeconds"/> s.</para>
/// <para><b>Cost.</b> An idle pass is one read of the empty filtered index (<c>IX_calls_ringing</c>, an ordered scan of
/// the filtered rows only); with the chain's own statements an idle cluster of one api node pays about 250 statements,
/// 1,500 logical reads and 9 ms of SQL processor time a minute for both chains together (two nodes: 414, 2,200, 15 ms),
/// measured before P36's membership statement joined each reconciliation pass (not measured; it adds to these). A
/// ringing call costs one read per pass for its announcement.</para>
/// </remarks>
internal sealed class CallRingPass(
    ICallStore store,
    ICallHints hints,
    CallTransitions transitions,
    CallJobsMetrics metrics,
    ILogger<CallRingPass> logger) : CallJobPass
{
    /// <summary>The job type and the chain's key.</summary>
    public const string Type = "call-ring";

    /// <summary>Seconds from a pass to the next.</summary>
    public const int IntervalSeconds = 3;

    /// <summary>Seconds after which a pass's claim is released to another node.</summary>
    public const int StaleClaimSeconds = 6;

    /// <summary>Seconds a pass may run.</summary>
    public const int BudgetSeconds = 4;

    /// <summary>The most calls one pass reads (earliest deadline first: a backlog drains in deadline order).</summary>
    public const int MaxCallsPerPass = 2_000;

    /// <summary>Calls handled at once within a pass.</summary>
    public const int Parallelism = 8;

    /// <inheritdoc />
    public override string Name => "ring";

    /// <inheritdoc />
    public override string JobType => Type;

    /// <inheritdoc />
    public override TimeSpan Interval => TimeSpan.FromSeconds(IntervalSeconds);

    /// <inheritdoc />
    public override TimeSpan PollInterval => TimeSpan.FromSeconds(1);

    /// <inheritdoc />
    public override TimeSpan HousekeepingInterval => TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public override TimeSpan StaleClaim => TimeSpan.FromSeconds(StaleClaimSeconds);

    /// <inheritdoc />
    public override TimeSpan Budget => TimeSpan.FromSeconds(BudgetSeconds);

    /// <inheritdoc />
    public override async Task<string?> RunAsync(string state, CancellationToken cancellationToken)
    {
        (int expired, int announced) = await PassAsync(onlyCall: null, transitions, cancellationToken);
        if (logger.IsEnabled(LogLevel.Debug) && expired + announced > 0)
        {
            CallJobsLog.RingPass(logger, expired, announced);
        }

        return null;
    }

    /// <summary>
    /// One pass with <paramref name="runner"/>'s clock (the flows' <c>ring-expire</c> passes a runner whose clock is past
    /// every deadline): the deadlines that passed are applied, the other ringing calls announced again.
    /// </summary>
    /// <param name="onlyCall">Only this call (the flows' action); null: every ringing call.</param>
    /// <param name="runner">The transitions to decide and write with.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The calls rung out and the calls announced.</returns>
    public async Task<(int Expired, int Announced)> PassAsync(Guid? onlyCall, CallTransitions runner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runner);
        IReadOnlyList<RingingCall> ringing = await store.ReadRingingAsync(MaxCallsPerPass, cancellationToken);
        if (ringing.Count == 0)
        {
            return (0, 0);
        }

        DateTime now = runner.Now();
        int expired = 0;
        int announced = 0;
        int failed = 0;
        await Parallel.ForEachAsync(
            ringing.Where(r => onlyCall is null || r.CallId == onlyCall),
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (call, ct) =>
            {
                // One call's failure (a transient SQL error, a write that lost too many rounds, a broadcast that failed)
                // never stops the pass: the reads are ordered by deadline, so a call failing again and again would
                // otherwise sit first and keep every later call from being rung out or announced.
                switch (await HandleAsync(call.CallId, now, runner, ct))
                {
                    case Handled.Expired:
                        Interlocked.Increment(ref expired);
                        break;
                    case Handled.Announced:
                        Interlocked.Increment(ref announced);
                        break;
                    case Handled.Failed:
                        Interlocked.Increment(ref failed);
                        break;
                    default:
                        break;
                }
            });

        metrics.Action("ring_expired", expired);
        metrics.Action("reannounced", announced);
        metrics.Action("ring_failed", failed);
        return (expired, announced);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call failing must not stop the pass; the next pass finds the call again.")]
    private async Task<Handled> HandleAsync(Guid callId, DateTime now, CallTransitions runner, CancellationToken cancellationToken)
    {
        try
        {
            CallSnapshot? snapshot = await store.ReadAsync(callId, cancellationToken);
            if (snapshot is null || !snapshot.IsLive || snapshot.RingDeadline is not { } deadline)
            {
                // Gone, ended, or no ring left since the read.
                return Handled.Nothing;
            }

            if (deadline <= now)
            {
                // Placed or not (P20): a call never placed ends here too, silently (its end reaches only its conversation,
                // and it gets no card: the publisher's guard and the card's mark see to that).
                CallTransitionResult result = await runner.RunAsync(snapshot, static _ => new CallRingTimeoutEvent(), actor: null, veto: null, cancellationToken);
                return result.Applied ? Handled.Expired : Handled.Nothing;
            }

            if (snapshot.MediaNode is null)
            {
                // Never placed (its start died before the placement, or is still placing it): never announced (P20).
                return Handled.Nothing;
            }

            await hints.AnnounceAsync(snapshot, cancellationToken);
            return Handled.Announced;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string error = ex.GetType().Name;
            CallJobsLog.RingCallFailed(logger, callId, error);
            return Handled.Failed;
        }
    }

    private enum Handled
    {
        Nothing,
        Expired,
        Announced,
        Failed,
    }
}
