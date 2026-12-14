using Yanki.Core.Calls;
using Yanki.Data.Calls;
using Yanki.Server.Endpoints.Meetings;

namespace Yanki.Server.CallJobs;

/// <summary>
/// P19's backstop, run by the reconciliation pass (<see cref="CallReconcilePass"/>): whoever still rings or sits in a live
/// call of a conversation they are no longer a member of gets <see cref="CallMembershipEndedEvent"/>, exactly as the
/// membership step's queue (<c>CallMembershipWatch</c>, the fast path) would have given it. The queue lives in the memory
/// of the node that committed the change: a node that stops in between, a full queue, or a change committed on a node
/// without the call module leave the person seated; this pass finds them within one reconciliation interval, from SQL
/// alone (<see cref="SqlMeetingStore.ReadStrayAsync"/>: one set-based statement per pass for the whole cluster).
/// </summary>
/// <remarks>
/// A row the queue already handled is not found again (it is left or declined), so the two paths never act twice on one
/// change; when both race, the second decision finds the row out and changes nothing. One call's failure is logged and
/// the others go on; the next pass reads the rest again. At most <see cref="MaxPerPass"/> rows per pass: a larger backlog
/// is worked off over the following passes.
/// </remarks>
internal sealed class CallMembershipBackstop(
    SqlMeetingStore meetings,
    CallTransitions transitions,
    ILogger<CallMembershipBackstop> logger)
{
    /// <summary>The most rows one pass takes out.</summary>
    public const int MaxPerPass = 500;

    /// <summary>One pass: reads the stray rows and takes each person out; returns how many rows changed.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call failing must not stop the pass; the next pass reads the row again.")]
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<CallStrayRow> stray = await meetings.ReadStrayAsync(MaxPerPass, cancellationToken);
        if (stray.Count == 0)
        {
            return 0;
        }

        int taken = 0;
        foreach (CallStrayRow row in stray)
        {
            Guid user = row.UserId;
            try
            {
                CallTransitionResult result = await transitions.RunAsync(row.CallId, _ => new CallMembershipEndedEvent(user), cancellationToken);
                if (result.Applied)
                {
                    taken++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Guid callId = row.CallId;
                string error = ex.GetType().Name;
                MeetingLog.BackstopFailed(logger, callId, error);
            }
        }

        if (taken > 0)
        {
            int found = stray.Count;
            MeetingLog.BackstopTookOut(logger, taken, found);
        }

        return taken;
    }
}
