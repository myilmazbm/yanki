using Yanki.Core.Conversations;

namespace Yanki.Core.Data;

/// <summary>
/// The SQL reads behind delivery to other users: the sequencer's gap fill (T2), server-side catch-up
/// (T3 i) and resume replay (T8). Implemented by m2-data; singleton, thread-safe, callable without a DI
/// scope; no EF change tracking. Transient failures throw <see cref="DataUnavailableException"/>.
/// </summary>
/// <remarks>
/// T4: every read here returns <c>members_rev</c> from the same statement as the rows. The gap-fill and
/// catch-up reads are not user-scoped: the hub applies membership and each recipient's visibility frontier
/// through <see cref="IConversationMembership.GetAtLeastAsync"/> with that <c>members_rev</c>, so a member
/// removed while their connection was away never receives a row read here. The replay read is user-scoped
/// and applies membership and visibility in the statement itself.
/// </remarks>
public interface IDeliveryReader
{
    /// <summary>
    /// Messages of one conversation with <c>afterSeq &lt; seq ≤ throughSeq</c> (or ≤ <c>last_seq</c> when
    /// <paramref name="throughSeq"/> is null), seq ascending, current state, at most
    /// <paramref name="limit"/>, all of them regardless of visibility. Null when the conversation does not
    /// exist. Used by the sequencer to fill a gap the bus did not close (T2).
    /// </summary>
    Task<ForwardPage?> ReadForwardAsync(Guid conversationId, long afterSeq, long? throughSeq, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Messages of every conversation written since a time (T3 i): the time component of the time-ordered
    /// message id (the writing node's clock, T13) is at or after <paramref name="fromUtc"/>. The window has
    /// no upper bound (docs/protocol.md "Mesh (M2)"): the pages run to the newest committed message. Ordered
    /// by the stored id (time order), current state, each with its conversation's <c>members_rev</c> from
    /// the same statement. Paged by <paramref name="afterId"/> (exclusive; null for the first page). Uses
    /// the time-ordered unique index on the id; never scans <c>messages</c>.
    /// </summary>
    /// <remarks>
    /// Rule for runs (decision S9; no extra read): the upper bound a catch-up run records is the moment the
    /// run started (its first page). A row that commits while the run is paging and falls behind a page
    /// boundary is not missed: its publish follows its commit, so it reaches the node through the link,
    /// through the <c>Restored</c> run (which starts from the dropped link's bound), or through the next
    /// periodic run (which starts from the previous run's start minus the margin, and the margin exceeds the
    /// time between making the row's id and committing it).
    /// </remarks>
    Task<RecentPage> ReadRecentAsync(DateTime fromUtc, Guid? afterId, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The resume replay read for one user, for any number of conversations, in one round trip (T8). Each
    /// request yields one result when the user is a member, none otherwise (not a member, no such
    /// conversation: silently skipped, docs/protocol.md "Resume (M2)"). See <see cref="ReplayRead"/> and
    /// <see cref="ReplayReadResult"/> for the semantics of bounds and pages.
    /// </summary>
    Task<IReadOnlyList<ReplayReadResult>> ReadReplayAsync(Guid userId, IReadOnlyList<ReplayRead> reads, CancellationToken cancellationToken);
}

/// <summary>Result of <see cref="IDeliveryReader.ReadForwardAsync"/>.</summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="Messages">The rows, seq ascending.</param>
/// <param name="LastSeq"><c>last_seq</c> of the same statement.</param>
/// <param name="MembersRev"><c>members_rev</c> of the same statement.</param>
public sealed record ForwardPage(Guid ConversationId, IReadOnlyList<ChatMessageRecord> Messages, long LastSeq, long MembersRev);

/// <summary>A message read by catch-up, with its conversation's <c>members_rev</c> from the same statement.</summary>
public sealed record RecentMessage(ChatMessageRecord Message, long MembersRev);

/// <summary>Result of <see cref="IDeliveryReader.ReadRecentAsync"/>.</summary>
/// <param name="Messages">In stored-id (time) order.</param>
/// <param name="NextAfterId">The id to pass as <c>afterId</c> for the next page; null when no committed message was left above the page when it was read.</param>
public sealed record RecentPage(IReadOnlyList<RecentMessage> Messages, Guid? NextAfterId);

/// <summary>
/// One conversation of a replay read. A stream is read when its <c>After*</c> value is given.
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="AfterSeq">Read visible messages with <c>max(AfterSeq, V − 1) &lt; seq ≤ throughSeq</c>, seq ascending
/// (<c>V</c> = the user's visibility frontier); null: no seq stream.</param>
/// <param name="ThroughSeq">Upper seq bound; null: <c>last_seq</c>, read in the same statement and returned.</param>
/// <param name="AfterRev">Read visible messages with <c>AfterRev &lt; rev ≤ throughRev</c>, rev ascending; null: no rev stream.</param>
/// <param name="ThroughRev">Upper rev bound; null: <c>last_rev</c> of the same statement.</param>
/// <param name="Limit">Most rows per stream; 0 reads the bounds only (the plan step).</param>
public sealed record ReplayRead(Guid ConversationId, long? AfterSeq, long? ThroughSeq, long? AfterRev, long? ThroughRev, int Limit);

/// <summary>
/// One conversation's replay page. Bounds, membership, visibility and rows come from one snapshot; the
/// bounds are those the replay must report in <c>ReplayComplete</c> (the protocol reads them once, when the
/// conversation's replay starts: pass null bounds on the first page and the returned bounds afterwards).
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="ThroughSeq">The seq bound used (the given one, or <c>last_seq</c>).</param>
/// <param name="ThroughRev">The rev bound used (the given one, or <c>last_rev</c>).</param>
/// <param name="LastSeq"><c>last_seq</c> now (the plan compares <c>since</c> with it).</param>
/// <param name="LastRev"><c>last_rev</c> now.</param>
/// <param name="VisibleFromSeq">The user's visibility frontier <c>V</c>.</param>
/// <param name="MembersRev"><c>members_rev</c> of the same statement.</param>
/// <param name="Appended">The seq stream page (empty when not requested).</param>
/// <param name="Changed">The rev stream page (empty when not requested).</param>
/// <param name="AppendedComplete">No visible message is left in the seq range above the page (true when not requested).</param>
/// <param name="ChangedComplete">No visible change is left in the rev range above the page (true when not requested).</param>
public sealed record ReplayReadResult(
    Guid ConversationId,
    long ThroughSeq,
    long ThroughRev,
    long LastSeq,
    long LastRev,
    long VisibleFromSeq,
    long MembersRev,
    IReadOnlyList<ChatMessageRecord> Appended,
    IReadOnlyList<ChatMessageRecord> Changed,
    bool AppendedComplete,
    bool ChangedComplete);
