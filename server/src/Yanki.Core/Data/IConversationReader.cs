using Yanki.Core.Conversations;

namespace Yanki.Core.Data;

/// <summary>
/// The reads a member makes about their own conversations (HTTP: <c>/sync</c>, history, changes, member
/// list) plus the member list the node's cache loads. Implemented by m2-data; singleton, thread-safe,
/// callable without a DI scope. Transient failures throw <see cref="DataUnavailableException"/>.
/// </summary>
/// <remarks>
/// Every user-scoped read applies membership and the visibility frontier (K7) in the same statement as
/// the read (plan T4): there is no window between check and read, and "not a member" and "no such
/// conversation" give the same answer (null). A removed member is not a member (K7 (d)).
/// </remarks>
public interface IConversationReader
{
    /// <summary>
    /// Every current membership of <paramref name="userId"/> with its counters, in one batch; touches no
    /// <c>messages</c> row (docs/protocol.md "GET /api/v1/sync"). Order undefined. Conversations the user is
    /// not a member of are absent.
    /// </summary>
    Task<IReadOnlyList<SyncConversationRecord>> ReadSyncAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// One history page for <paramref name="userId"/>; null when the conversation does not exist or the
    /// user is not a member. Page, membership, visibility frontier and <c>last_seq</c> come from one
    /// snapshot. See <see cref="HistoryPage"/> for the range.
    /// </summary>
    Task<HistoryPage?> ReadHistoryAsync(Guid conversationId, Guid userId, HistoryQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Visible messages with <c>rev &gt; <paramref name="sinceRev"/></c>, in their current state, rev
    /// ascending, at most <paramref name="limit"/>; null when not a member or no such conversation. A message
    /// that changed twice appears once, with its last rev. See <see cref="ChangesPage"/> for the range.
    /// </summary>
    Task<ChangesPage?> ReadChangesAsync(Guid conversationId, Guid userId, long sinceRev, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The member list and <c>members_rev</c> in one statement (T4); null when the conversation does not
    /// exist. Not user-scoped: the HTTP handler answers 404 when the caller is not in the returned list,
    /// which is the same statement, and the member cache (<see cref="IConversationMembership"/>) loads
    /// through it.
    /// </summary>
    Task<ConversationMembersSnapshot?> ReadMembersAsync(Guid conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// The authoritative (uncached) membership check, for the rare paths that need it outside a read: the
    /// per-conversation budget is exhausted and the caller must still tell <c>NOT_FOUND</c> from
    /// <c>RATE_LIMITED</c>.
    /// </summary>
    Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// M3 (T1, docs/protocol.md "Okuma: thread sayfası"): one thread page for <paramref name="userId"/>, root,
    /// membership, visibility and replies from one statement over the <c>(parent_id, seq)</c> index (no new index on
    /// <c>messages</c>). Null for every 404 of the protocol's order (no such conversation, not a member, the root is
    /// not a root of this conversation, or the root is invisible and no reply of the whole thread is visible). The
    /// range follows <see cref="HistoryPage"/>'s table counting only visible replies of this root. Implemented by
    /// m3-message-data; the default refuses loudly until then.
    /// <para>The three combined reads (this, <see cref="ReadReactionUsersAsync"/> and <see cref="ReadAuditRangeAsync"/>)
    /// take parsed input and answer membership, visibility and data together, so the endpoint's order is the protocol's
    /// (docs/m3-plan.md P19 c): format and range (<c>400</c>) and the budget (<c>429</c>, where the route has one) are
    /// checked before the call, then this one statement gives <c>404</c> (null) or <c>200</c>. No separate membership
    /// check precedes them.</para>
    /// </summary>
    Task<ThreadPage?> ReadThreadAsync(Guid conversationId, Guid userId, Guid rootId, HistoryQuery query, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The thread page is not implemented yet (m3-message-data).");

    /// <summary>
    /// M3 (T3, docs/protocol.md "Ayrıntı ucu"): one page of the users who reacted to a message with one emoji, in a
    /// stable order, after the opaque <paramref name="after"/> position (null for the first page). Null when the
    /// conversation does not exist, the caller is not a member, or the message is missing or outside the caller's
    /// visibility; an empty page for a deleted message. Membership, visibility and the page come from one statement,
    /// called after the format checks and the detail budget (see <see cref="ReadThreadAsync"/>). Implemented by
    /// m3-message-data.
    /// </summary>
    Task<ReactionUsersPage?> ReadReactionUsersAsync(
        Guid conversationId,
        Guid userId,
        Guid messageId,
        string emoji,
        ReactionUsersCursor? after,
        int limit,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("The reaction detail is not implemented yet (m3-message-data).");

    /// <summary>
    /// M3 (T12, docs/protocol.md "Kayıp denetimi özeti"): the rows of the loss-audit digest for
    /// <c>fromSeq ≤ seq ≤ min(toSeq, lastSeq)</c> visible to <paramref name="userId"/>, with membership, visibility,
    /// <c>last_seq</c> and <c>last_rev</c> from one statement (the one named exception to "no aggregation over
    /// <c>messages</c>", docs/data-model.md). Returns the rows, not the digest: the formula has one home
    /// (<c>Yanki.Core.Operations.LossAuditDigest</c>). Null when not a member or no such conversation. The caller
    /// checked <c>1 ≤ fromSeq ≤ toSeq</c> and <c>toSeq − fromSeq + 1 ≤ 1,000</c> and took the request from the loss-audit
    /// budget before the call (see <see cref="ReadThreadAsync"/>). Implemented by m3-message-data.
    /// </summary>
    Task<AuditRange?> ReadAuditRangeAsync(Guid conversationId, Guid userId, long fromSeq, long toSeq, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The loss-audit read is not implemented yet (m3-message-data).");
}

/// <summary>
/// M3 (T1): a thread page. The range is authoritative for this root's visible replies only:
/// every visible reply of the root with <c>RangeFrom ≤ seq ≤ RangeTo</c> is in <see cref="Replies"/>.
/// </summary>
/// <param name="Root">The root in its current state (with its thread summary) when visible to the caller; null otherwise (the client shows a placeholder).</param>
/// <param name="Replies">Visible replies of the root, seq ascending, current state (no thread summary).</param>
/// <param name="RangeFrom">Lower end of the authoritative range.</param>
/// <param name="RangeTo">Upper end.</param>
/// <param name="HasMore">More visible replies beyond the page in the reading direction.</param>
/// <param name="MyReactions">See <see cref="HistoryPage.MyReactions"/>.</param>
public sealed record ThreadPage(
    ChatMessageRecord? Root,
    IReadOnlyList<ChatMessageRecord> Replies,
    long RangeFrom,
    long RangeTo,
    bool HasMore,
    IReadOnlyDictionary<Guid, IReadOnlyList<string>>? MyReactions = null);

/// <summary>M3 (T3): the position after which the next reaction detail page starts; opaque to clients (the endpoint encodes it).</summary>
/// <param name="CreatedAt">The last listed reaction's <c>created_at</c>.</param>
/// <param name="UserId">The last listed user (tie-break).</param>
public readonly record struct ReactionUsersCursor(DateTime CreatedAt, Guid UserId);

/// <summary>M3 (T3): one page of the reaction detail.</summary>
/// <param name="UserIds">Users who reacted with the emoji, in reaction order.</param>
/// <param name="Next">Where the next page starts; null when this is the last page.</param>
public sealed record ReactionUsersPage(IReadOnlyList<Guid> UserIds, ReactionUsersCursor? Next);

/// <summary>M3 (T12): the rows of a loss-audit range and the bounds of the same snapshot.</summary>
/// <param name="FromSeq">The asked lower end.</param>
/// <param name="ToSeq"><c>min(toSeq, lastSeq)</c>; below <paramref name="FromSeq"/> when the range is empty.</param>
/// <param name="LastRev">The conversation's <c>last_rev</c> (not visibility-scoped, like <c>/sync</c>).</param>
/// <param name="Rows">Visible messages of the range, seq ascending.</param>
public sealed record AuditRange(long FromSeq, long ToSeq, long LastRev, IReadOnlyList<AuditRow> Rows);

/// <summary>One line of the loss-audit digest: <c>"&lt;seq&gt;:&lt;canonical id&gt;:&lt;rev&gt;\n"</c>.</summary>
/// <param name="Seq">The message seq.</param>
/// <param name="MessageId">The message id.</param>
/// <param name="Rev">The message rev (0 when it never changed; a deleted message carries the deletion's rev).</param>
public readonly record struct AuditRow(long Seq, Guid MessageId, long Rev);

/// <summary>Which history page to read.</summary>
public enum HistoryDirection
{
    /// <summary>No cursor: the newest page.</summary>
    Latest = 0,

    /// <summary><c>beforeSeq = Cursor</c>: the newest messages with <c>seq &lt; Cursor</c>.</summary>
    Before = 1,

    /// <summary><c>afterSeq = Cursor</c>: the oldest messages with <c>seq &gt; Cursor</c>.</summary>
    After = 2,
}

/// <summary>A validated history query (<c>Cursor ≥ 0</c>, <c>1 ≤ Limit ≤ 100</c>); M3: also the thread page's query.</summary>
/// <param name="Direction">Latest, before or after.</param>
/// <param name="Cursor">The cursor seq; ignored for <see cref="HistoryDirection.Latest"/>.</param>
/// <param name="Limit">Page size.</param>
public readonly record struct HistoryQuery(HistoryDirection Direction, long Cursor, int Limit);

/// <summary>
/// One history page with its authoritative range (docs/protocol.md "GET …/messages", T1). With
/// <c>V</c> the caller's visibility frontier:
/// <list type="table">
/// <listheader><term>Direction</term><description>Selected / RangeTo / RangeFrom / HasMore</description></listheader>
/// <item><term>Latest</term><description>the newest of <c>V ≤ seq ≤ lastSeq</c>, at most Limit / <c>lastSeq</c> /
/// HasMore ? smallest returned seq : <c>V</c> / a visible message exists below the smallest returned seq</description></item>
/// <item><term>Before B</term><description>the newest of <c>V ≤ seq &lt; B</c> / <c>min(B − 1, lastSeq)</c> / as Latest / as Latest</description></item>
/// <item><term>After A</term><description>the oldest of <c>seq &gt; max(A, V − 1)</c>, at most Limit / HasMore ? largest
/// returned seq : <c>lastSeq</c> / <c>max(A + 1, V)</c> / a message exists above the largest returned seq</description></item>
/// </list>
/// Every visible message with <c>RangeFrom ≤ seq ≤ RangeTo</c> is in <see cref="Messages"/>;
/// <c>RangeFrom &gt; RangeTo</c> is an empty range (for example <c>A ≥ lastSeq</c>).
/// </summary>
/// <param name="Messages">Seq ascending, current state (deleted messages included, without body).</param>
/// <param name="RangeFrom">Lower end of the authoritative range.</param>
/// <param name="RangeTo">Upper end of the authoritative range.</param>
/// <param name="HasMore">See the table.</param>
/// <param name="MyReactions">
/// M3 (T3, docs/protocol.md "<c>myReactions</c> zarfı"): for every message of the page whose reaction summary has an
/// incomplete entry, the caller's complete emoji set on it (empty when none), in the page's snapshot; no key for a
/// message whose summary is complete. Null = not read (an M2 reader): the envelope then writes nothing. Pages carry
/// <c>myReactions</c> (<c>{}</c> when empty) from the commit whose reader fills it, independent of the announced feature
/// level (docs/m3-plan.md P19 a), so M2's answer bytes change once: m3-message-data re-pins the byte test
/// (<c>M2AnswerBytesTests</c>) in that commit and m3-integration adds the byte check over seeded M2 data. Until then
/// (this package) the readers return null.
/// </param>
public sealed record HistoryPage(
    IReadOnlyList<ChatMessageRecord> Messages,
    long RangeFrom,
    long RangeTo,
    bool HasMore,
    IReadOnlyDictionary<Guid, IReadOnlyList<string>>? MyReactions = null);

/// <summary>
/// One change page with its authoritative range (docs/protocol.md "GET …/changes"):
/// <c>RangeFromRev = sinceRev + 1</c>; <c>RangeToRev</c> is the last returned rev when
/// <see cref="HasMore"/>, else <c>last_rev</c> of the same snapshot. Revs inside the range that are not
/// returned were overwritten or are outside the caller's visibility; they are not holes.
/// </summary>
/// <param name="Changes">Visible changed messages, rev ascending, current state.</param>
/// <param name="RangeFromRev">Lower end.</param>
/// <param name="RangeToRev">Upper end.</param>
/// <param name="HasMore">More changes above <see cref="RangeToRev"/>.</param>
/// <param name="MyReactions">M3: as <see cref="HistoryPage.MyReactions"/>.</param>
public sealed record ChangesPage(
    IReadOnlyList<ChatMessageRecord> Changes,
    long RangeFromRev,
    long RangeToRev,
    bool HasMore,
    IReadOnlyDictionary<Guid, IReadOnlyList<string>>? MyReactions = null);
