using Yanki.Core.Domain;

namespace Yanki.Core.Calls;

/// <summary>
/// M5 (T1, T3, T4, T6, T10, T11): the truth of calls, in SQL (<c>calls</c>, <c>call_participants</c>; the schema is
/// m5-schema's, docs/data-model.md "Aramalar (M5)").
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-calls (<c>Yanki.Data/Calls</c>, raw ADO.NET like the other hot stores). <b>Called by</b>
/// m5-calls (endpoints, the live-calls read, the mesh repair), m5-calls-jobs (ring deadline, re-announce,
/// reconciliation, card), m5-meetings (create, join, host controls), m5-livekit (the node loads for placement).</para>
/// <para><b>Transactions.</b> Every member is one short transaction on the call tables only (<c>calls</c>, then
/// <c>call_participants</c>); none touches <c>conversations</c>, <c>conversation_members</c> or <c>messages</c>, so the
/// lock order of the brief (teams, conversations, members, attachments) gains "calls last" and nothing in between. No
/// member takes or returns an open transaction, so no caller can hold one across a call to LiveKit
/// (<c>IMediaRooms</c>) or to the relay: decide, write, commit, then call out.</para>
/// <para><b>Guarded writes.</b> <see cref="ApplyAsync"/> is one statement batch whose <c>UPDATE calls</c> is guarded by
/// the version and the placement the decision was made on (<c>WHERE id = @id AND version = @version AND media_node IS
/// NOT DISTINCT FROM @node AND media_room_id IS NOT DISTINCT FROM @room</c>, the basis's values): it either wins, raises
/// the version by one and writes every participant change, or changes nothing and returns the call as it found it.
/// <see cref="SetPlacementAsync"/> is guarded by the placement it expects and does not raise the version, so the
/// placement in the guard is what makes a decision taken before a move (T6) lose. Repeating a request is harmless
/// because the state machine answers a repeat without a write.</para>
/// <para><b>One live call per conversation</b> is the database's: the filtered unique index
/// <c>UX_calls_live_conversation</c> on <c>conversation_id WHERE conversation_id IS NOT NULL AND state &lt; 2</c>. A
/// second start loses on that index whatever the order of statements (SQL error 2601 naming it;
/// <c>Yanki.Data.Configurations.CallSchema.IsLiveConversationConflict</c> tells it from any other failure) and
/// <see cref="CreateAsync"/> answers <see cref="CallCreateKind.LiveCallExists"/> with the live call: the caller then
/// joins it (T3). A link meeting has no conversation and never meets the index.</para>
/// <para><b>What it may log.</b> Call ids, kinds, states, versions, counts. Never a title, a link secret, or a user id
/// together with a call or a conversation.</para>
/// </remarks>
public interface ICallStore
{
    /// <summary>
    /// Creates a call with its first participant rows (version 1). Ids come from <c>SequentialGuid</c> (the clustered
    /// key's order); the room name is <c>MediaNames.RoomName</c> of the id. The room is not placed yet: the caller
    /// places it after the commit (<c>IMediaRooms.CreateRoomAsync</c>) and records it with <see cref="SetPlacementAsync"/>.
    /// </summary>
    /// <returns>
    /// <see cref="CallCreateKind.Created"/>; or <see cref="CallCreateKind.Repeated"/> with the call this start request
    /// created before (<c>UX_calls_start_request</c>, per starter); or <see cref="CallCreateKind.LiveCallExists"/> with the
    /// conversation's live call (read after the lost insert; if that call ended meanwhile the store inserts once more).
    /// </returns>
    Task<CallCreateResult> CreateAsync(NewCall request, CancellationToken cancellationToken);

    /// <summary>The call with every participant row, or null when there is no such call. One statement.</summary>
    Task<CallSnapshot?> ReadAsync(Guid callId, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="decision"/> (made by <see cref="CallStateMachine.Decide"/> on <paramref name="basis"/>) if
    /// the call is still at <paramref name="basis"/>'s version and on its placement (<see cref="CallSnapshot.MediaNode"/>
    /// and <see cref="CallSnapshot.MediaRoomId"/>, nulls equal): the call's state, outcome, version + 1,
    /// <c>ring_deadline</c> (<see cref="CallDecision.RingDeadline"/>: null once no row rings), <c>answered_at</c> when it
    /// became active, <c>ended_at</c> when it ended, the peak participant count; every
    /// participant change (<c>joined_at</c> when a seat was taken, <c>left_at</c> and the duration when one was vacated,
    /// <c>removed_by</c> and <c>removed_at</c> when removed). At <paramref name="now"/>.
    /// </summary>
    /// <returns>Applied with the call after the write, or a conflict with the call as the store found it (another version, or moved).</returns>
    Task<CallApplyResult> ApplyAsync(CallSnapshot basis, CallDecision decision, DateTime now, CancellationToken cancellationToken);

    /// <summary>
    /// Records where the room lives (T6), guarded: only while the call lives and its node is still
    /// <paramref name="expectedNode"/> (null: not placed yet). The first client that asks for a move wins; the others find
    /// the new placement and use it. Does not raise the version (no client-visible state changes); a decision made on the
    /// old placement still loses at <see cref="ApplyAsync"/>, whose guard compares the placement too. A change of a
    /// placement that existed marks every seat of the call "media gone since" now (<see cref="CallSeat.MediaGoneAt"/>; P46
    /// as P48's special case): everyone has to come to the new room.
    /// </summary>
    /// <returns>The placement in force after the call: the new one when this call won, the one found otherwise; null when the call ended or does not exist.</returns>
    Task<CallPlacement?> SetPlacementAsync(Guid callId, string? expectedNode, CallPlacement placement, CancellationToken cancellationToken);

    /// <summary>
    /// T1 (a), T11: "my ringing and live calls": the live calls the person has a row in (ringing or seated), and the live
    /// calls of every conversation the person is a member of. Read after every connection open and every resync, so on
    /// the hot side: two index seeks (<c>IX_call_participants_live_user</c>; <c>UX_calls_live_conversation</c> against the
    /// person's memberships), no scan of either call table (docs/data-model.md has the plan and its measured cost).
    /// </summary>
    Task<IReadOnlyList<LiveCallSummary>> ReadLiveCallsForUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// T4, P70 (c): the calls with a ringing row whose ring deadline is at or before <paramref name="dueBy"/>, earliest
    /// deadline first, at most <paramref name="max"/> (<c>IX_calls_ringing</c>; <c>ring_deadline</c> is set exactly while
    /// a row rings): ringing calls, and active group calls whose other members still ring. The ring-deadline job rings
    /// these out (<see cref="CallRingTimeoutEvent"/>: the rows become missed, a call nobody answered ends). Also how a lost
    /// or orphaned ring-deadline job's work is found again: any call with a row ringing past its deadline is in this list.
    /// A call whose deadline is still ahead is not read (the re-announce is each node's own read,
    /// <see cref="ReadRingingPageAsync"/>).
    /// </summary>
    /// <remarks>
    /// The index is filtered on <c>[state] &lt; 2 AND [ring_deadline] IS NOT NULL</c>, and SQL Server uses a filtered index
    /// only when the query's own predicate implies the whole filter, written as literals (not parameters). The seek
    /// therefore repeats both terms: <c>WHERE state &lt; 2 AND ring_deadline IS NOT NULL AND ring_deadline &lt;= @due
    /// ORDER BY ring_deadline</c>. A query with only <c>ring_deadline IS NOT NULL</c> misses the index and reads the calls
    /// table.
    /// </remarks>
    Task<IReadOnlyList<RingingCall>> ReadRingingAsync(DateTime dueBy, int max, CancellationToken cancellationToken);

    /// <summary>
    /// P70 (a, d): one page of every call with a ringing row, for the re-announce each <c>api</c> node runs for its own
    /// connections: at most <paramref name="max"/> calls after <paramref name="after"/> (null: from the start) in the order
    /// of <c>IX_calls_ringing</c>'s key (<c>ring_deadline</c>, then the clustered id the key carries), each with its
    /// <b>ringing rows only</b> (<see cref="CallSnapshot.Participants"/> holds no other row: enough for the person hint of a
    /// ringing row, not a whole snapshot). A call is returned even when its room is not placed or no row rings any more
    /// (an empty participant list): a page shorter than <paramref name="max"/> is therefore the last, and the next page
    /// starts after the last call returned (its <see cref="RingingRead.Key"/>). The read scales with the ringing calls and
    /// their ringing rows, never with every live call.
    /// </summary>
    /// <remarks>
    /// The seek repeats the filter as literals (<see cref="ReadRingingAsync"/>): <c>WHERE state &lt; 2 AND ring_deadline
    /// IS NOT NULL AND ring_deadline &gt;= @d AND (ring_deadline &gt; @d OR id &gt; @id) ORDER BY ring_deadline, id</c>,
    /// then each call's row by its key and its ringing rows by the participants' key. No sort, no scan of the calls table.
    /// </remarks>
    Task<IReadOnlyList<RingingRead>> ReadRingingPageAsync(RingingCursor? after, int max, CancellationToken cancellationToken);

    /// <summary>
    /// T4: the reconciliation's view of one node (<c>IX_calls_live_node</c>): its live calls with their room id and, per
    /// call, the seated and the removed participants; for a seated one whether the seat's session is still live (P1:
    /// a seat whose session ended is taken out).
    /// </summary>
    Task<IReadOnlyList<LiveCallOnNode>> ReadLiveCallsOnNodeAsync(string nodeName, DateTime now, CancellationToken cancellationToken);

    /// <summary>
    /// T1 (d), T4: every live call with its participant rows, one page at a time: at most <paramref name="max"/> calls
    /// after <paramref name="after"/> (null: from the start), in the order of <c>IX_calls_state</c>'s key, the first
    /// migration's <c>state &lt; 2</c> index, whose key carries the clustered id: ringing calls first, then active ones,
    /// each by id. The seek is <c>WHERE state &lt; 2 AND (state &gt; @state OR (state = @state AND id &gt; @id)) ORDER BY
    /// state, id</c>: no sort, no scan of ended calls. The next page starts after the last call returned
    /// (<see cref="LiveCallCursor.After"/>); a page shorter than <paramref name="max"/> is the last. A call live during the
    /// whole pass is returned at least once (a call that becomes active during the pass may be returned twice, which both
    /// readers tolerate). The mesh repair pages through it when a link returns and keeps the calls of the people it has
    /// connections for (one pass per node, not one read per person); the reconciliation finds here the live calls no node
    /// listing covers (never placed, or placed on a node that is no longer configured) and the seats whose session ended.
    /// </summary>
    /// <param name="after">Where the page starts; null for the first page.</param>
    /// <param name="max">The most calls in the page.</param>
    /// <param name="now">The node's clock, UTC: a seat session expired at it has ended.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<IReadOnlyList<LiveCallRead>> ReadLiveCallsAsync(LiveCallCursor? after, int max, DateTime now, CancellationToken cancellationToken);

    /// <summary>T6: the number of seated participants per media node, over the live calls (placement on the least loaded).</summary>
    Task<IReadOnlyDictionary<string, int>> ReadNodeLoadsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// T10: ended calls of a conversation whose card is not written yet, oldest end first (<c>IX_calls_uncarded</c>):
    /// how a card job lost with a node is found again. Only calls that ended before <paramref name="endedBefore"/> (leave
    /// the card job its own time first).
    /// </summary>
    Task<IReadOnlyList<Guid>> ReadUncardedAsync(DateTime endedBefore, int max, CancellationToken cancellationToken);

    /// <summary>
    /// T10: records the card's message id, once (<c>WHERE card_message_id IS NULL</c>). The card itself is written by the
    /// card writer (m5-calls-jobs) in its own transaction with a key derived from the caller and the call, so a second
    /// writer finds the message and records the same id.
    /// </summary>
    /// <returns>True when this call recorded it; false when it was recorded before.</returns>
    Task<bool> SetCardMessageAsync(Guid callId, Guid messageId, CancellationToken cancellationToken);
}

/// <summary>A call to create.</summary>
/// <param name="Kind">Direct, group or meeting.</param>
/// <param name="ConversationId">The conversation; null for a link meeting.</param>
/// <param name="StartedBy">The caller or the meeting's creator.</param>
/// <param name="StartRequestId">The client-made request id of the start or of the link meeting's creation.</param>
/// <param name="StartSessionId">The starter's session (their seat's session).</param>
/// <param name="RingDeadline">The ring's end (ringing calls); null for a meeting.</param>
/// <param name="Webinar">A webinar (meetings only).</param>
/// <param name="Title">A meeting's optional title (at most <see cref="CallBounds.TitleMaxUnits"/> UTF-16 units).</param>
/// <param name="LinkSecret">A link meeting's secret (<see cref="CallContract.LinkSecretBytes"/> bytes); null otherwise.</param>
/// <param name="Ring">The people to ring (a ringing call: every other member of the conversation); empty for a meeting.</param>
/// <param name="Now">The node's clock, UTC.</param>
/// <remarks>
/// The rows written: the starter seated (state joined, the start request holding the seat, role host in a meeting and
/// participant otherwise) and every person of <paramref name="Ring"/> ringing (role participant). A ringing call starts
/// <see cref="CallState.Ringing"/>, a meeting <see cref="CallState.Active"/>; outcome none; version 1.
/// </remarks>
public sealed record NewCall(
    CallKind Kind,
    Guid? ConversationId,
    Guid StartedBy,
    Guid StartRequestId,
    Guid StartSessionId,
    DateTime? RingDeadline,
    bool Webinar,
    string? Title,
    byte[]? LinkSecret,
    IReadOnlyList<Guid> Ring,
    DateTime Now)
{
    /// <summary>No title, no secret, no people.</summary>
    public override string ToString() => $"NewCall {{ Kind = {Kind}, Ring = {Ring.Count} }}";
}

/// <summary>What <see cref="ICallStore.CreateAsync"/> did.</summary>
public enum CallCreateKind
{
    /// <summary>A new call.</summary>
    Created = 0,

    /// <summary>The same start request created this call before.</summary>
    Repeated = 1,

    /// <summary>The conversation already has a live call (T3): the caller joins it.</summary>
    LiveCallExists = 2,
}

/// <summary>The result of <see cref="ICallStore.CreateAsync"/>.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Call">The new call, the repeated one, or the conversation's live call.</param>
public sealed record CallCreateResult(CallCreateKind Kind, CallSnapshot Call);

/// <summary>The result of <see cref="ICallStore.ApplyAsync"/>.</summary>
/// <param name="Applied">The write won.</param>
/// <param name="Call">After the write when it won; as the store found it when it lost (decide again on it); null when the call does not exist.</param>
/// <param name="Changes">The participant rows written (the decision's changes) when it won; empty otherwise.</param>
public sealed record CallApplyResult(bool Applied, CallSnapshot? Call, IReadOnlyList<CallSeatChange> Changes);

/// <summary>Where a room lives (T6).</summary>
/// <param name="NodeName">The configured media node.</param>
/// <param name="RoomId">LiveKit's room id.</param>
public sealed record CallPlacement(string NodeName, string RoomId);

/// <summary>One row of "my ringing and live calls" (T1 a, T11).</summary>
/// <param name="CallId">The call.</param>
/// <param name="ConversationId">Its conversation; null for a link meeting.</param>
/// <param name="Kind">Direct, group or meeting.</param>
/// <param name="State">Ringing or active.</param>
/// <param name="Version">The call's version.</param>
/// <param name="StartedBy">The caller or the meeting's creator.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="RingDeadline">The ring's end while a row of the call rings (the person's own, or another member's); null otherwise and for a meeting.</param>
/// <param name="Webinar">A webinar.</param>
/// <param name="MyState">The person's own row's state; null when the person has no row (a live call of one of their conversations).</param>
/// <param name="MyRole">The person's own role, when they have a row.</param>
/// <param name="MySeatRequestId">The request that holds the person's seat, when seated (only ever sent to the person's own devices, P2).</param>
public sealed record LiveCallSummary(
    Guid CallId,
    Guid? ConversationId,
    CallKind Kind,
    CallState State,
    long Version,
    Guid StartedBy,
    DateTime StartedAt,
    DateTime? RingDeadline,
    bool Webinar,
    CallParticipantState? MyState,
    CallParticipantRole? MyRole,
    Guid? MySeatRequestId);

/// <summary>Where a page of <see cref="ICallStore.ReadLiveCallsAsync"/> starts: after this call in <c>IX_calls_state</c>'s order.</summary>
/// <param name="State">The last call's state (ringing or active).</param>
/// <param name="CallId">The last call's id.</param>
public sealed record LiveCallCursor(CallState State, Guid CallId)
{
    /// <summary>The cursor after <paramref name="call"/>, the last call of a page.</summary>
    public static LiveCallCursor After(LiveCallRead call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return new LiveCallCursor(call.Call.State, call.Call.CallId);
    }
}

/// <summary>One live call of <see cref="ICallStore.ReadLiveCallsAsync"/>.</summary>
/// <param name="Call">The call with every participant row.</param>
/// <param name="EndedSeatSessions">
/// The seated people whose seat's session no longer lives (gone, revoked, or expired at the read's <c>now</c>), as the
/// event the jobs apply for each (P1; the same test as <see cref="LiveSeat.SeatSessionLive"/>). Empty for most calls.
/// </param>
/// <remarks>
/// P46's placement stamp is no longer read here: a placement change marks the call's seats "media gone since" itself
/// (<see cref="CallSeat.MediaGoneAt"/>, P48), and the seats' marks are in <paramref name="Call"/>.
/// </remarks>
public sealed record LiveCallRead(CallSnapshot Call, IReadOnlyList<CallSeatSessionEndedEvent> EndedSeatSessions);

/// <summary>
/// Where a page of <see cref="ICallStore.ReadRingingPageAsync"/> starts: after this call in <c>IX_calls_ringing</c>'s order
/// (the deadline, then the id in SQL Server's order of <c>uniqueidentifier</c>, which <see cref="System.Data.SqlTypes.SqlGuid"/>
/// compares the same way).
/// </summary>
/// <param name="RingDeadline">The last call's ring deadline.</param>
/// <param name="CallId">The last call's id.</param>
public sealed record RingingCursor(DateTime RingDeadline, Guid CallId)
{
    /// <summary>Orders two calls as <c>IX_calls_ringing</c> does: by deadline, then by id in SQL Server's order.</summary>
    public static int Compare(DateTime deadline, Guid callId, RingingCursor other)
    {
        ArgumentNullException.ThrowIfNull(other);
        int byDeadline = deadline.CompareTo(other.RingDeadline);
        return byDeadline != 0 ? byDeadline : new System.Data.SqlTypes.SqlGuid(callId).CompareTo(new System.Data.SqlTypes.SqlGuid(other.CallId));
    }
}

/// <summary>One call of <see cref="ICallStore.ReadRingingPageAsync"/>.</summary>
/// <param name="Call">The call with its ringing rows only.</param>
/// <param name="Key">
/// The call's place in <c>IX_calls_ringing</c> as the page's seek read it: the next page starts after the last call's key.
/// Taken from the index row, not from <see cref="CallSnapshot.RingDeadline"/>: without READ_COMMITTED_SNAPSHOT the call's
/// row may be read after it stopped ringing (its deadline null) or changed, and a cursor built from it would restart or
/// skip the index.
/// </param>
public sealed record RingingRead(CallSnapshot Call, RingingCursor Key);

/// <summary>One call with a ringing row (T4): ringing, or active with other members still ringing.</summary>
/// <param name="CallId">The call.</param>
/// <param name="RingDeadline">When the ring ends for the rows that still ring.</param>
/// <param name="Version">The call's version.</param>
public sealed record RingingCall(Guid CallId, DateTime RingDeadline, long Version);

/// <summary>One live call on a node, for the reconciliation (T4).</summary>
/// <param name="CallId">The call (the room's name).</param>
/// <param name="RoomId">LiveKit's room id recorded for it.</param>
/// <param name="Version">The call's version.</param>
/// <param name="Seats">The seated and the removed participants.</param>
public sealed record LiveCallOnNode(Guid CallId, string RoomId, long Version, IReadOnlyList<LiveSeat> Seats);

/// <summary>A seated or removed participant of a live call, for the reconciliation.</summary>
/// <param name="UserId">The person.</param>
/// <param name="State">Joined or removed.</param>
/// <param name="MediaSessionId">LiveKit's session id of the seat's connection, once reported.</param>
/// <param name="JoinedAt">When the seat was taken.</param>
/// <param name="SeatSessionId">The session holding the seat (for <c>CallSeatSessionEndedEvent</c>).</param>
/// <param name="SeatSessionLive">For a seated person: the seat's session exists and is neither revoked nor expired.</param>
public sealed record LiveSeat(
    Guid UserId,
    CallParticipantState State,
    string? MediaSessionId,
    DateTime? JoinedAt,
    Guid? SeatSessionId,
    bool SeatSessionLive);
