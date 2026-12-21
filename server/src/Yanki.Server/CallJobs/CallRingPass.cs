using Yanki.Core.Calls;
using Yanki.Data.Calls;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (T1 d, T4, P10, P17, P70 c): the ring chain's pass, every <see cref="IntervalSeconds"/> seconds on one <c>api</c> node
/// of the cluster: it keeps the ring deadlines, and nothing else. It reads the calls with a ringing row whose deadline has
/// passed (<see cref="ICallStore.ReadRingingAsync"/>: the ringing index with its whole literal predicate and the due bound,
/// earliest deadline first, at most <see cref="MaxCallsPerPass"/>: for ring-outs deadline order is the right order) and
/// rings each out (the server's clock decides, never a client's): <see cref="CallRingTimeoutEvent"/> through the state
/// machine and the store; every row that still rings becomes missed, a call nobody answered ends missed, an answered group
/// call goes on; the hints follow the write as m5-calls built them. A transition a request made first (an accept, a
/// decline, a cancel, an accept after the deadline that already rang the call out) is found by the guarded write and left
/// alone (the timeout then changes nothing). A call whose room was never placed (P20) is rung out like any other: it ends
/// missed, told only to its conversation, with no card.
/// </summary>
/// <remarks>
/// <para><b>The re-announce is not here</b> (P70): every <c>api</c> node reads the ringing rows itself and tells its own
/// connections (<c>Yanki.Realtime</c>'s <c>CallRingAnnouncer</c>), so a ring does not rest on which node claimed this pass
/// nor on the mesh link to it. A call whose deadline is still ahead is not read here at all.</para>
/// <para><b>Pace and bounds.</b> A pass every <see cref="IntervalSeconds"/> s after the previous one's end, claimed within
/// a poll (<see cref="CallJobPass.PollInterval"/>, 1 s) of being due, plus, with several api nodes, the skew between their
/// clocks (the node that ends a pass sets the next one's due time from its own clock). A deadline is applied at most
/// 3 s + 1 s + a pass late (a device stops by itself at the deadline it was given; the late write only tells the missed
/// rows and ends the call). A node that dies during a pass leaves it to another node after at most
/// <see cref="StaleClaimSeconds"/> + 2 + 1 = 9 s. Each pass is cancelled at <see cref="BudgetSeconds"/> s.</para>
/// <para><b>Cost</b> (diagnostic; docs/data-model.md, the call jobs' paragraph). An idle pass, and a pass while calls ring
/// but none is due, is one seek of the filtered index that finds nothing: 1 statement, 2 logical reads at 300 and 4 at
/// 1,900 ringing calls, where the pass that also announced read every ringing call's snapshot (1,830 reads at 300, 11,570
/// at 1,900, with 200,000 ended calls in the table).</para>
/// </remarks>
internal sealed class CallRingPass(
    ICallStore store,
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
        int expired = await PassAsync(onlyCall: null, transitions, cancellationToken);
        if (logger.IsEnabled(LogLevel.Debug) && expired > 0)
        {
            CallJobsLog.RingPass(logger, expired);
        }

        return null;
    }

    /// <summary>
    /// One pass with <paramref name="runner"/>'s clock (the flows' <c>ring-expire</c> passes a runner whose clock is past
    /// every deadline): the deadlines that passed are applied. A call whose deadline is still ahead is not read.
    /// </summary>
    /// <param name="onlyCall">Only this call (the flows' action); null: every ringing call.</param>
    /// <param name="runner">The transitions to decide and write with.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The calls rung out.</returns>
    public async Task<int> PassAsync(Guid? onlyCall, CallTransitions runner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runner);
        DateTime now = runner.Now();
        IReadOnlyList<RingingCall> due = await store.ReadRingingAsync(now, MaxCallsPerPass, cancellationToken);
        if (due.Count == 0)
        {
            return 0;
        }

        int expired = 0;
        int failed = 0;
        await Parallel.ForEachAsync(
            due.Where(r => (onlyCall is null || r.CallId == onlyCall) && r.RingDeadline <= now),
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (call, ct) =>
            {
                // One call's failure (a transient SQL error, a write that lost too many rounds) never stops the pass: the
                // reads are ordered by deadline, so a call failing again and again would otherwise sit first and keep
                // every later call from being rung out.
                switch (await HandleAsync(call.CallId, now, runner, ct))
                {
                    case Handled.Expired:
                        Interlocked.Increment(ref expired);
                        break;
                    case Handled.Failed:
                        Interlocked.Increment(ref failed);
                        break;
                    default:
                        break;
                }
            });

        metrics.Action("ring_expired", expired);
        metrics.Action("ring_failed", failed);
        return expired;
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

            if (deadline > now)
            {
                // Not due after all (the read rounds the bound to the column's milliseconds).
                return Handled.Nothing;
            }

            // Placed or not (P20): a call never placed ends here too, silently (its end reaches only its conversation, and it
            // gets no card: the publisher's guard and the card's mark see to that).
            CallTransitionResult result = await runner.RunAsync(snapshot, static _ => new CallRingTimeoutEvent(), actor: null, veto: null, cancellationToken);
            return result.Applied ? Handled.Expired : Handled.Nothing;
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
        Failed,
    }
}
