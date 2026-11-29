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
}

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

/// <summary>A validated history query (<c>Cursor ≥ 0</c>, <c>1 ≤ Limit ≤ 100</c>).</summary>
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
public sealed record HistoryPage(IReadOnlyList<ChatMessageRecord> Messages, long RangeFrom, long RangeTo, bool HasMore);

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
public sealed record ChangesPage(IReadOnlyList<ChatMessageRecord> Changes, long RangeFromRev, long RangeToRev, bool HasMore);
