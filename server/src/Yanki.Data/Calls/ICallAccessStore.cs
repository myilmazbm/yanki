using Yanki.Core.Calls;
using Yanki.Core.Domain;

namespace Yanki.Data.Calls;

/// <summary>
/// M5 (m5-calls): the call store's members for a person's request, where the person's right to see the call is proven
/// in the same statement that reads or writes it (docs/protocol.md "Arama uçları": "aramayı görebilen"; the reviewer's
/// "membership proven in the statement that acts"). <see cref="ICallStore"/>'s own members carry no person: they are
/// the jobs' and the media side's, which act for the server.
/// </summary>
/// <remarks>
/// <para><b>Who may see a call.</b> A call of a conversation: a current member of that conversation (a row of
/// <c>conversation_members</c>). A meeting opened by a link: a person with a participant row in it, a removed one
/// included. The link's secret is the meeting route's own check (m5-meetings), made before a row exists.</para>
/// <para><b>Implemented by</b> <see cref="SqlCallStore"/>, together with <see cref="ICallStore"/>. <b>Called by</b>
/// m5-calls' endpoints and m5-meetings' (join, the host controls, the link meeting).</para>
/// </remarks>
public interface ICallAccessStore
{
    /// <summary>
    /// What a start in <paramref name="conversationId"/> by <paramref name="userId"/> needs, in one batch: the
    /// conversation (null when it does not exist or the person is not a member), the call this start request made
    /// before, the conversation's live call, and (only when <paramref name="ringLimit"/> allows a ring there) the other
    /// members to ring.
    /// </summary>
    /// <param name="conversationId">The conversation.</param>
    /// <param name="userId">The starter.</param>
    /// <param name="startRequestId">The start's request id.</param>
    /// <param name="ringLimit">The largest group that rings (<c>Yanki:Media:RingLimit</c>); a DM always rings.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<CallStartContext?> ReadStartContextAsync(Guid conversationId, Guid userId, Guid startRequestId, int ringLimit, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ICallStore.CreateAsync"/> with the starter's membership of the conversation proven by the insert itself:
    /// null when the starter is not a member of <see cref="NewCall.ConversationId"/> at that moment (nothing written).
    /// A call without a conversation (a link meeting) needs no membership.
    /// </summary>
    Task<CallCreateResult?> CreateAsMemberAsync(NewCall request, CancellationToken cancellationToken);

    /// <summary>The call with every participant row when <paramref name="userId"/> may see it; null otherwise (or no such call). One statement.</summary>
    Task<CallSnapshot?> ReadVisibleAsync(Guid callId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ICallStore.ApplyAsync"/> with <paramref name="userId"/>'s right to see the call proven by the guarded
    /// update itself: <see cref="CallAccessApplyResult.NotVisible"/> when the call is still at the basis's version and
    /// placement but the person may no longer see it (removed from the conversation meanwhile; nothing written).
    /// </summary>
    Task<CallAccessApplyResult> ApplyAsMemberAsync(CallSnapshot basis, CallDecision decision, Guid userId, DateTime now, CancellationToken cancellationToken);
}

/// <summary>What a start needs to know about its conversation (<see cref="ICallAccessStore.ReadStartContextAsync"/>).</summary>
/// <param name="Type">The conversation's type.</param>
/// <param name="Archived">The conversation is archived (no call may start there).</param>
/// <param name="MemberCount">Its member count.</param>
/// <param name="RepeatedCallId">The call this starter's request made before, if any.</param>
/// <param name="LiveCallId">The conversation's live call, if any.</param>
/// <param name="RingTargets">The other members, read only when a ring is allowed there (a DM, or a group within the ring limit); empty otherwise.</param>
public sealed record CallStartContext(
    ConversationType Type,
    bool Archived,
    int MemberCount,
    Guid? RepeatedCallId,
    Guid? LiveCallId,
    IReadOnlyList<Guid> RingTargets)
{
    /// <summary>Counts only: no member.</summary>
    public override string ToString() => $"CallStartContext {{ Type = {Type}, MemberCount = {MemberCount}, RingTargets = {RingTargets.Count} }}";
}

/// <summary>The result of <see cref="ICallAccessStore.ApplyAsMemberAsync"/>.</summary>
/// <param name="Applied">The write won.</param>
/// <param name="NotVisible">The person may not see the call (nothing written; answer as for an unknown call).</param>
/// <param name="Call">After the write when it won; as found when it lost (decide again on it); null when the call is gone.</param>
/// <param name="Changes">The participant rows written when it won; empty otherwise.</param>
public sealed record CallAccessApplyResult(bool Applied, bool NotVisible, CallSnapshot? Call, IReadOnlyList<CallSeatChange> Changes);
