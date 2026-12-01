namespace Yanki.Core.Search;

/// <summary>
/// M3 (T9): the SQL reads a search node feeds and rebuilds its index from. Implemented by m3-search-node in
/// <c>Yanki.Data/Search</c>; called by its feed and rebuild (<c>Yanki.Search/{Feed,Rebuild}</c>). Nothing here is on the
/// send path: new messages are read by the time-ordered message id like M2's catch-up read, with the window's upper
/// bound from SQL Server's clock (the search node takes no part in the mesh clock). Singleton, thread-safe. Transient
/// failures throw <c>Yanki.Core.Data.DataUnavailableException</c>.
/// </summary>
public interface ISearchFeedReader
{
    /// <summary>
    /// New messages after <paramref name="afterMessageId"/> (exclusive; null from the beginning of time) whose id time
    /// is at most SQL Server's clock minus <paramref name="settleMargin"/>, in stored-id (time) order, at most
    /// <paramref name="limit"/>, in their current state (a deleted message comes as a deletion). The margin covers ids
    /// made before their commit; a row the window still missed is found by the repair path (gapless seq makes it
    /// detectable, T9).
    /// </summary>
    Task<SearchFeedPage> ReadNewMessagesAsync(Guid? afterMessageId, TimeSpan settleMargin, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The search feed is not implemented yet (m3-search-node).");

    /// <summary>
    /// Edits and deletions from <c>message_changes</c> after <paramref name="afterChangeId"/> in id order, each with the
    /// message's current state, at most <paramref name="limit"/>. The returned cursor never passes the first missing id
    /// until it is older than <paramref name="gapMargin"/> on SQL Server's clock (docs/data-model.md: identity order is
    /// not commit order); rows beyond that id may be returned and are applied at once.
    /// </summary>
    Task<SearchChangePage> ReadChangesAsync(long afterChangeId, TimeSpan gapMargin, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The search feed is not implemented yet (m3-search-node).");

    /// <summary>
    /// The rebuild scan: every message after <paramref name="afterMessageId"/> in time order, at most
    /// <paramref name="limit"/> (P18 e: a rebuild adds in time order too); a deleted one comes as a deletion (P20 (dz):
    /// the rebuild writes its placeholder).
    /// </summary>
    Task<SearchFeedPage> ReadForRebuildAsync(Guid? afterMessageId, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The search rebuild is not implemented yet (m3-search-node).");
}

/// <summary>A page of the new-message feed or the rebuild scan.</summary>
/// <param name="Documents">Live messages to add, in time order.</param>
/// <param name="Deletions">Messages read in the window that are already deleted.</param>
/// <param name="LastMessageId">The id the next page starts after; null when the page is empty.</param>
public sealed record SearchFeedPage(IReadOnlyList<SearchDocument> Documents, IReadOnlyList<SearchDeletion> Deletions, Guid? LastMessageId);

/// <summary>A page of the change feed.</summary>
/// <param name="Upserts">Current state of edited messages that are not deleted.</param>
/// <param name="Deletions">Deleted messages (and messages whose row is gone: their time is their id's time).</param>
/// <param name="LastChangeId">The change id the next page starts after (the input when nothing could be read).</param>
public sealed record SearchChangePage(IReadOnlyList<SearchDocument> Upserts, IReadOnlyList<SearchDeletion> Deletions, long LastChangeId);

/// <summary>
/// M3 (T9): the <c>search_nodes</c> rows. Each search node writes its own row (m3-search-node); <c>api</c> nodes read the
/// ready ones to pick a target (m3-search-query), the admin panel and <c>yanki search status</c> read them all
/// (m3-admin-api, m3-search-node). Implemented by m3-search-node in <c>Yanki.Data/Search</c>. Singleton, thread-safe.
/// </summary>
public interface ISearchNodeStatusStore
{
    /// <summary>Inserts or replaces this node's row; <c>updated_at</c> is SQL Server's clock.</summary>
    Task WriteAsync(SearchNodeStatus status, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The search node status is not implemented yet (m3-search-node).");

    /// <summary>Every row, by node id.</summary>
    Task<IReadOnlyList<SearchNodeStatus>> ReadAllAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("The search node status is not implemented yet (m3-search-node).");
}

/// <summary>One search node's index state (<c>search_nodes</c>, docs/data-model.md).</summary>
/// <param name="NodeId">The node (<c>cluster_nodes.node_id</c>).</param>
/// <param name="Ready">The node takes queries.</param>
/// <param name="DocumentCount">Documents in the serving index.</param>
/// <param name="Position">The serving index's feed position.</param>
/// <param name="FeedLagMs">The last measured commit-to-searchable delay; null before the first.</param>
/// <param name="IndexBytes">Size of the serving index on disk; null when unknown.</param>
/// <param name="RebuildStartedAt">Start of the last (or running) rebuild, UTC.</param>
/// <param name="RebuildCompletedAt">End of the last completed rebuild, UTC.</param>
/// <param name="RebuildDocumentCount">Documents of the last rebuild.</param>
/// <param name="UpdatedAt">When the row was written (SQL Server's clock; set by the store on write).</param>
public sealed record SearchNodeStatus(
    string NodeId,
    bool Ready,
    long DocumentCount,
    SearchFeedPosition Position,
    int? FeedLagMs,
    long? IndexBytes,
    DateTime? RebuildStartedAt,
    DateTime? RebuildCompletedAt,
    long? RebuildDocumentCount,
    DateTime UpdatedAt);

/// <summary>
/// M3 (T10, P10, P18 f): the authorization read of a search, made by the <c>api</c> node for every query and every page:
/// the user's current memberships with their visibility frontiers and <c>last_seq</c>, from the index <c>/sync</c> reads
/// (no cached membership, no <c>messages</c> row). Implemented by m3-search-query (<c>Yanki.Data/SearchScopes</c>);
/// called by the search endpoint (<c>Yanki.Server/Endpoints/Search</c>). Singleton, thread-safe.
/// </summary>
public interface ISearchScopeReader
{
    /// <summary>
    /// The scopes of <paramref name="userId"/>: with <paramref name="conversationId"/> (the HTTP <c>in</c> filter) that one
    /// conversation, or nothing when the user is not a member (the caller answers 404); without it every membership.
    /// Scopes with nothing visible (<c>last_seq &lt; visible_from_seq</c>) are left out. When there are more than
    /// <paramref name="maxScopes"/> the result says so and carries none (the caller answers 422, P10).
    /// </summary>
    Task<SearchScopeRead> ReadScopesAsync(Guid userId, Guid? conversationId, int maxScopes, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The search authorization read is not implemented yet (m3-search-query).");
}

/// <summary>Result of <see cref="ISearchScopeReader.ReadScopesAsync"/>.</summary>
/// <param name="Scopes">The scopes (empty when too many, when not a member of <c>in</c>, or when nothing is visible).</param>
/// <param name="IsMember">With <c>in</c>: the user is a member of it (else 404). Without <c>in</c>: true.</param>
/// <param name="TooMany">Without <c>in</c>: the memberships exceed the maximum (422).</param>
public sealed record SearchScopeRead(IReadOnlyList<SearchScope> Scopes, bool IsMember, bool TooMany);
