using Yanki.Core.Search;

namespace Yanki.Data.Search;

/// <summary>
/// The SQL a search node needs beyond <see cref="ISearchFeedReader"/> (m3-search-node's own seam between
/// <c>Yanki.Data/Search</c> and <c>Yanki.Search/{Feed,Hosting,Rebuild}</c>; not a Core contract): the settle read of the
/// new-message window, the repair reads, the change table's start for a rebuild, the retention state and the sweep. Every
/// statement is a read under RCSI (no shared locks) except the sweep, which deletes at most one small batch per call.
/// Singleton, thread-safe. Transient failures throw <c>Yanki.Core.Data.DataUnavailableException</c>.
/// </summary>
public interface ISearchNodeSql
{
    /// <summary>
    /// The keys of committed messages after <paramref name="afterId"/> whose id time is at most SQL Server's clock minus
    /// <paramref name="margin"/>, in stored-id order, at most <paramref name="limit"/>. Read from the unique index on the id
    /// alone (it holds the clustered key): no key lookup, no body.
    /// </summary>
    Task<SettledKeysPage> ReadSettledKeysAsync(Guid? afterId, TimeSpan margin, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// The current state of the messages in <paramref name="ranges"/> (clustered seeks), in range order then seq. A seq
    /// with no row (purged) is absent. At most 1,000 seqs per range are read.
    /// </summary>
    Task<IReadOnlyList<SearchRow>> ReadMessagesAsync(IReadOnlyList<SeqRange> ranges, CancellationToken cancellationToken);

    /// <summary><c>conversations.last_seq</c> of each existing conversation in <paramref name="conversationIds"/>, and SQL Server's clock after the read.</summary>
    Task<LastSeqRead> ReadLastSeqsAsync(IReadOnlyList<Guid> conversationIds, CancellationToken cancellationToken);

    /// <summary>
    /// Where a rebuild starts the change feed: the largest <c>message_changes.id</c> whose row is older than
    /// <paramref name="age"/> on SQL Server's clock (0 when there is none). Every change at or below it was committed or
    /// rolled back before the rebuild's scan begins, so the scan reads its result; every later one is replayed.
    /// </summary>
    Task<long> ReadChangeStartAsync(TimeSpan age, CancellationToken cancellationToken);

    /// <summary>
    /// The facts the retention rule needs for one node: SQL Server's clock, the node's <c>search_nodes.updated_at</c> (null
    /// without a row), and the <c>changed_at</c> of the first change row after <paramref name="changeId"/> (null when none).
    /// </summary>
    Task<RetentionState> ReadRetentionStateAsync(string nodeId, long changeId, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes one batch (at most <paramref name="batchSize"/>) from the start of <c>message_changes</c>: rows older than
    /// <paramref name="retention"/> and not past what the slowest counting search node has read (docs/data-model.md).
    /// </summary>
    /// <returns>The rows deleted.</returns>
    Task<int> SweepChangesAsync(TimeSpan retention, int batchSize, CancellationToken cancellationToken);

    /// <summary>SQL Server's clock (UTC).</summary>
    Task<DateTime> ReadClockAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the <c>search_nodes</c> row of <paramref name="nodeId"/> (a node id this index was reported under by an
    /// earlier process). False when there was none.
    /// </summary>
    Task<bool> DeleteStatusAsync(string nodeId, CancellationToken cancellationToken);
}

/// <summary>A message's key as the unique index on the id holds it.</summary>
public readonly record struct MessageKey(Guid MessageId, Guid ConversationId, long Seq);

/// <summary>Result of <see cref="ISearchNodeSql.ReadSettledKeysAsync"/>.</summary>
/// <param name="Keys">The keys, in stored-id order.</param>
/// <param name="BoundNow">SQL Server's clock the window bound was computed from (bound = this − margin).</param>
/// <param name="ReadAt">SQL Server's clock after the read: every row the read saw committed before it.</param>
public sealed record SettledKeysPage(IReadOnlyList<MessageKey> Keys, DateTime BoundNow, DateTime ReadAt);

/// <summary>A seq range of one conversation, both ends included.</summary>
public readonly record struct SeqRange(Guid ConversationId, long FromSeq, long ThroughSeq);

/// <summary>One message as the search node reads it: its document, or null when it is deleted.</summary>
public sealed record SearchRow(Guid MessageId, Guid ConversationId, long Seq, DateTime CreatedAt, SearchDocument? Document)
{
    /// <summary>The message is deleted (soft deleted; its text is gone).</summary>
    public bool Deleted => Document is null;

    /// <summary>The message as a deletion: what its placeholder document keeps (P20 (dz)).</summary>
    public SearchDeletion AsDeletion() => new(MessageId, ConversationId, Seq, CreatedAt);
}

/// <summary>Result of <see cref="ISearchNodeSql.ReadLastSeqsAsync"/>.</summary>
public sealed record LastSeqRead(IReadOnlyDictionary<Guid, long> LastSeqs, DateTime ReadAt);

/// <summary>Result of <see cref="ISearchNodeSql.ReadRetentionStateAsync"/>.</summary>
public sealed record RetentionState(DateTime Now, DateTime? StatusUpdatedAt, DateTime? FirstUnreadChangeAt);
