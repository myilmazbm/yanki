namespace Yanki.Core.Calls;

/// <summary>
/// M5 (T1, T11): makes the call hint go out after a transition, over the existing user and conversation hint
/// publication. A hint is small (ids, state, version, the ring's time left), never replayed, and only speeds a client
/// up: the truth is <see cref="ICallStore"/>'s, read over HTTP.
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-calls (<c>Yanki.Realtime</c>'s new mapping; the frame is m5-contracts'). <b>Called by</b>
/// every package that commits a call transition, after the commit: m5-calls (its endpoints and <c>IMediaEvents</c>),
/// m5-calls-jobs (the ring deadline, the reconciliation, the removed person's re-removal, the re-announce), m5-meetings
/// (the host controls). Runs on <c>api</c> nodes only (only they join the broadcast); a job that changes a call runs
/// there (T4).</para>
/// <para><b>Who is told</b> (docs/protocol.md "Arama ipucu (T1)"). A user hint, encoded once per person, carrying that
/// person's own row's state and, when a request holds their seat, its id (P2; never to anybody else): to every person
/// with a row when the call's state changes (ringing → active → ended), and otherwise to each person whose own row
/// changed. So when the first accept makes a group call active, the members still rung get the active state with their
/// own state still ringing and keep ringing (ringing is each person's own). A call with a conversation also gets one
/// persistent conversation-scoped hint to its members when its state changes (T1 c: on overflow the existing rule turns
/// it into a resync of that conversation). A link meeting has no conversation: user hints to its participants only
/// (they may be dropped; the meeting does not ring). A missed call is told to that person's own devices only, by their
/// row ending missed (no separate notice).</para>
/// <para><b>Promises.</b> Never throws for a delivery failure (a hint that does not go out is repaired by the client's
/// read and by the re-announce); cancellation is honoured. Idempotent for the client: the same version twice is
/// ignored there. <b>What it may log</b>: call ids, versions, counts; never a user id together with a call.</para>
/// </remarks>
public interface ICallHints
{
    /// <summary>Publishes the hints of one committed write (<see cref="CallApplyResult.Applied"/>, or a created call).</summary>
    /// <param name="snapshot">The call after the write.</param>
    /// <param name="changes">The participant rows the write changed (all rows of a new call).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    ValueTask PublishAsync(CallSnapshot snapshot, IReadOnlyList<CallSeatChange> changes, CancellationToken cancellationToken);

    /// <summary>
    /// Announces the call's present state again without a write: the re-announce, every few seconds while a row rings, of a
    /// call to the people whose rows ring (T1 d; a ringing call, or an active group call whose other members still ring),
    /// with the ring's time left. A row whose ring deadline has passed, and a call whose room is not placed (announced to
    /// nobody, P20), are not announced. The repair after a mesh link returns is not this method: each node repairs its own
    /// connections (the implementation's local repair).
    /// </summary>
    ValueTask AnnounceAsync(CallSnapshot snapshot, CancellationToken cancellationToken);
}
