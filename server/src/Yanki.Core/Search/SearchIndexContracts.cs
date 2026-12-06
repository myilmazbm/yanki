namespace Yanki.Core.Search;

// M3 search seams (T9, T10, P10, P18 e–g; docs/m3-measurements.md §1.9). Three packages meet here:
//   m3-search-index  implements ISearchIndexEngine (Yanki.Search, outside Feed/Hosting/Rebuild): the Lucene.NET index,
//                    the analyzer chain, the query parser, the authorization filter and its three forms, the cursor;
//   m3-search-node   implements ISearchIndexProvider, ISearchFeedReader and ISearchNodeStatusStore (Yanki.Search/
//                    {Feed,Hosting,Rebuild}, Yanki.Data/Search): feeds and rebuilds the index, serves the current one;
//   m3-search-query  calls ISearchIndexProvider from the mesh SearchService and implements ISearchScopeReader.
// The query seam is deliberately narrow (P18 g): a query and its scopes go in, a page and an opaque cursor come out.
// How the index walks postings, which of the three filter forms it picks and what the cursor holds stay inside
// m3-search-index: multi-term queries, phrases and typo tolerance are not measured yet.

/// <summary>
/// Opens the search index of one directory (m3-search-index). Singleton, thread-safe. A directory has at most one open
/// handle in the process; the live index and a rebuild target are two directories (T9: the old index serves while the
/// new one is built, then the provider swaps them).
/// </summary>
public interface ISearchIndexEngine
{
    /// <summary>
    /// Opens the index in <paramref name="directory"/>, creating an empty one when there is none. The handle reads the
    /// directory's last commit (its <see cref="ISearchIndexHandle.CommittedPosition"/>) and is ready to apply batches
    /// and answer queries.
    /// </summary>
    /// <param name="directory">A fully qualified directory the service account owns (the node checks its ACL, T9).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    ValueTask<ISearchIndexHandle> OpenAsync(string directory, CancellationToken cancellationToken);
}

/// <summary>
/// One open index (m3-search-index). Writes come from one feed at a time (the caller serializes
/// <see cref="ApplyAsync"/> and <see cref="CommitAsync"/>); <see cref="SearchAsync"/> may run concurrently with them
/// and with itself and sees what was applied up to its last refresh (the refresh policy is the index's).
/// Disposing waits for running queries, closes the directory and keeps the last commit.
/// </summary>
public interface ISearchIndexHandle : IAsyncDisposable
{
    /// <summary>The directory this handle serves.</summary>
    string Directory { get; }

    /// <summary>Live documents (deleted ones excluded once merged; an estimate between merges).</summary>
    long DocumentCount { get; }

    /// <summary>The feed position stored with the last commit; null for a new, empty index.</summary>
    SearchFeedPosition? CommittedPosition { get; }

    /// <summary>
    /// Applies a batch: each document replaces any document with the same message id (an edit is a replacement), each
    /// deletion replaces it with a placeholder that holds no text and is never a result (docs/m3-plan.md P20 (dz): every
    /// seq of a conversation keeps exactly one document). Documents are added in the order given (time order,
    /// docs/m3-measurements.md §1.9 item 2). Nothing is durable before <see cref="CommitAsync"/>; when a query sees it
    /// is the index's refresh policy.
    /// </summary>
    ValueTask ApplyAsync(SearchIndexBatch batch, CancellationToken cancellationToken);

    /// <summary>Makes every applied batch durable together with <paramref name="position"/> (one commit; a crash returns to the previous one).</summary>
    ValueTask CommitAsync(SearchFeedPosition position, CancellationToken cancellationToken);

    /// <summary>
    /// Answers one query page. Every hit lies in a scope of <paramref name="query"/> at or above its
    /// <see cref="SearchScope.VisibleFromSeq"/>; nothing outside the scopes is ever returned, whatever the cursor says.
    /// </summary>
    ValueTask<SearchIndexPage> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// The index a search node serves now (m3-search-node, <c>Yanki.Search/Hosting</c>), read by the mesh
/// <c>SearchService</c> (m3-search-query) for every request. Singleton, thread-safe.
/// </summary>
public interface ISearchIndexProvider
{
    /// <summary>
    /// The serving index when this node is ready (T9: an index exists and the feed cursor is within the change table's
    /// retention), else null: the service then answers <c>UNAVAILABLE</c>. The reference may change between calls (a
    /// rebuild's swap); a handle obtained here stays usable for the query it was obtained for.
    /// </summary>
    ISearchIndexHandle? Current { get; }
}

/// <summary>
/// Where a feed is: the last applied new message (by the time-ordered message id) and the last applied change row
/// (<c>message_changes.id</c>). Stored with every commit, written to <c>search_nodes</c>, and where a restart resumes.
/// </summary>
/// <param name="MessageId">The last applied new message; null before the first.</param>
/// <param name="ChangeId">The last applied <c>message_changes</c> row; 0 before the first.</param>
public sealed record SearchFeedPosition(Guid? MessageId, long ChangeId);

/// <summary>One message as the index holds it.</summary>
/// <param name="MessageId">The message id (the index key; an edit replaces the document with this id).</param>
/// <param name="ConversationId">The conversation (the authorization filter's key).</param>
/// <param name="Seq">The message seq (the visibility frontier's key).</param>
/// <param name="SenderId">The author (<c>from</c>).</param>
/// <param name="CreatedAt">The stored creation time, UTC (order, <c>after</c>/<c>before</c>, and the early stop).</param>
/// <param name="ParentId">The thread root of a reply; null on a root.</param>
/// <param name="Body">The current raw body text (never rendered; snippets come from it); a file message's caption.</param>
/// <param name="Attachments">
/// M4 (m4-search-files): a file message's attachments in position order (their names are found like the body, a hit
/// carries them); null or empty for every other message. Name, type and size never change after the upload.
/// </param>
public sealed record SearchDocument(Guid MessageId, Guid ConversationId, long Seq, Guid SenderId, DateTime CreatedAt, Guid? ParentId, string Body, IReadOnlyList<SearchAttachment>? Attachments = null)
{
    /// <summary>Never the body.</summary>
    public override string ToString() => $"SearchDocument {{ MessageId = {MessageId}, ConversationId = {ConversationId}, Seq = {Seq} }}";
}

/// <summary>
/// A deleted message as the index keeps it (P20 (dz)): its key, conversation, seq and creation time, nothing of its text
/// or author. The index holds a placeholder document for it so that every seq keeps one document.
/// </summary>
/// <param name="MessageId">The message id (the index key: the placeholder replaces the message's document).</param>
/// <param name="ConversationId">Its conversation.</param>
/// <param name="Seq">Its seq.</param>
/// <param name="CreatedAt">Its stored creation time, UTC (the placeholder keeps the segment's time order).</param>
public readonly record struct SearchDeletion(Guid MessageId, Guid ConversationId, long Seq, DateTime CreatedAt);

/// <summary>What one <see cref="ISearchIndexHandle.ApplyAsync"/> changes.</summary>
/// <param name="Upserts">New and edited messages, in time order.</param>
/// <param name="Deletions">Deleted messages; applied after the upserts, so a deletion in the same batch wins.</param>
public sealed record SearchIndexBatch(IReadOnlyList<SearchDocument> Upserts, IReadOnlyList<SearchDeletion> Deletions);

/// <summary>One conversation the caller may search (T10, P18 f; mesh <c>SearchScope</c>).</summary>
/// <param name="ConversationId">A conversation the user is a member of now.</param>
/// <param name="VisibleFromSeq">The user's visibility frontier there (K7): no hit below it.</param>
/// <param name="LastSeq">
/// <c>conversations.last_seq</c> of the same statement: the upper bound of the request's visibility (a message with a
/// larger seq was sent after the read and is not visible to this request, P20 (ea)), and <c>LastSeq − VisibleFromSeq + 1</c>
/// is the scope's visible documents, which picks the filter form and lets the conversation-driven walk stop by counting
/// (P20 (dz)). Never widens the scope; 0 = unknown: no upper bound and no counting.
/// </param>
public readonly record struct SearchScope(Guid ConversationId, long VisibleFromSeq, long LastSeq);

/// <summary>
/// One query as the search node receives it (the mesh <c>SearchRequest</c> without its transport fields). The api
/// node built it from the HTTP request and the user's scopes read from SQL for this query.
/// </summary>
/// <param name="Text">
/// The free text (<c>q</c>) as the user sent it: plain terms and double-quoted phrases (P10). The api node checked it
/// with <see cref="SearchQueryText.TryParse"/> (<see cref="SearchQueryTextStatus.Ok"/>, or <see cref="SearchQueryTextStatus.Empty"/>
/// when a filter is given); the index reads its terms with the same method and never counts them another way.
/// </param>
/// <param name="Scopes">At most 20,000 (<c>SearchOptions.MaxScopes</c>); never empty (the api node answers without asking when nothing is visible).</param>
/// <param name="SenderIds"><c>from</c>: only these senders; empty = any.</param>
/// <param name="After"><c>after ≤ createdAt</c>, UTC; null = no bound.</param>
/// <param name="Before"><c>createdAt &lt; before</c>, UTC; null = no bound.</param>
/// <param name="Limit">1 to 50.</param>
/// <param name="Cursor">The previous page's <see cref="SearchIndexPage.NextCursor"/> for the same query; empty for the first page. Untrusted.</param>
/// <param name="HasFile">M4 (m4-search-files), HTTP <c>has=file</c>: only messages with attachments. A filter like <c>from</c>.</param>
public sealed record SearchIndexQuery(
    string Text,
    IReadOnlyList<SearchScope> Scopes,
    IReadOnlyList<Guid> SenderIds,
    DateTime? After,
    DateTime? Before,
    int Limit,
    ReadOnlyMemory<byte> Cursor,
    bool HasFile = false)
{
    /// <summary>Never the text.</summary>
    public override string ToString() => $"SearchIndexQuery {{ Scopes = {Scopes.Count}, Senders = {SenderIds.Count}, HasFile = {HasFile}, Limit = {Limit} }}";
}

/// <summary>Outcome of <see cref="ISearchIndexHandle.SearchAsync"/>.</summary>
public enum SearchIndexStatus
{
    /// <summary>A page (possibly empty).</summary>
    Ok = 0,

    /// <summary>The cursor cannot be parsed, exceeds its bounds or belongs to another query (mesh <c>INVALID_ARGUMENT</c>, HTTP 400).</summary>
    InvalidCursor = 1,

    /// <summary>
    /// The request is outside the bounds above, or its text is not <see cref="SearchQueryTextStatus.Ok"/>/<see cref="SearchQueryTextStatus.Empty"/>
    /// by <see cref="SearchQueryText.TryParse"/> (mesh <c>INVALID_ARGUMENT</c>; the api node answers <c>400 bad_request</c>
    /// as mesh.proto says). Both sides check with the same code, so it is a defect or a version skew, never a user's
    /// query the endpoint accepted.
    /// </summary>
    InvalidQuery = 2,
}

/// <summary>A page of hits in result order (K9 (a): newest first; the K9 box of docs/protocol.md decides the rest).</summary>
/// <param name="Status">Ok, or why there is no page.</param>
/// <param name="Hits">The hits (empty unless Ok).</param>
/// <param name="NextCursor">Opaque continuation; empty when there is no further page.</param>
public sealed record SearchIndexPage(SearchIndexStatus Status, IReadOnlyList<SearchHitRecord> Hits, ReadOnlyMemory<byte> NextCursor);

/// <summary>One hit (mesh <c>SearchHit</c>, HTTP result).</summary>
/// <param name="MessageId">The message.</param>
/// <param name="ConversationId">Its conversation (one of the scopes).</param>
/// <param name="Seq">Its seq (at or above the scope's frontier).</param>
/// <param name="SenderId">Its author.</param>
/// <param name="CreatedAt">Its stored creation time, UTC.</param>
/// <param name="ParentId">The thread root of a reply; null on a root.</param>
/// <param name="Snippet">A fragment of the indexed raw body, at most 200 UTF-16 units (provisional until the spike's second step).</param>
/// <param name="Highlights">[start, end) ranges in UTF-16 units of <paramref name="Snippet"/>, ascending, not overlapping.</param>
/// <param name="Attachments">
/// M4 (m4-search-files): the message's attachments in position order, each with the ranges of its name that matched
/// (<see cref="SearchAttachment.Highlights"/>); null or empty when the message has none. No scan state: the timeline shows it.
/// </param>
public sealed record SearchHitRecord(
    Guid MessageId,
    Guid ConversationId,
    long Seq,
    Guid SenderId,
    DateTime CreatedAt,
    Guid? ParentId,
    string Snippet,
    IReadOnlyList<SearchHighlight> Highlights,
    IReadOnlyList<SearchAttachment>? Attachments = null)
{
    /// <summary>Never the snippet.</summary>
    public override string ToString() => $"SearchHitRecord {{ MessageId = {MessageId}, ConversationId = {ConversationId}, Seq = {Seq} }}";
}

/// <summary>A highlight range: [<paramref name="Start"/>, <paramref name="End"/>) in UTF-16 units.</summary>
public readonly record struct SearchHighlight(int Start, int End);

/// <summary>M4 (m4-search-files): one attachment of a file message as search holds it and returns it.</summary>
/// <param name="Name">The name the sender gave (1–100 UTF-16 units, no control character).</param>
/// <param name="MediaType">Its media type.</param>
/// <param name="Size">Bytes.</param>
/// <param name="Highlights">
/// On a hit: [start, end) ranges in UTF-16 units of <paramref name="Name"/> that matched the query (the snippet's rule),
/// ascending, not overlapping; null or empty otherwise (and always in a <see cref="SearchDocument"/>).
/// </param>
public sealed record SearchAttachment(string Name, string MediaType, long Size, IReadOnlyList<SearchHighlight>? Highlights = null)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"SearchAttachment {{ MediaType = {MediaType}, Size = {Size} }}";
}
