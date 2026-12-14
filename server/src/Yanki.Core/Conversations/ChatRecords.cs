using Yanki.Core.Domain;

namespace Yanki.Core.Conversations;

// The records every M2 seam exchanges (plan T14: frozen interfaces return DTO records, never EF
// entities). Times are UTC (DateTimeKind.Utc). Ids are the .NET Guid of the UUID that goes on the wire;
// how a message id is stored (time-ordered binary(16), plan T13) is the data layer's business and never
// visible here. None of these types may be logged with their text: ToString leaves out bodies, metadata
// and titles (docs/m2-plan.md section 4, common rules on logs).

/// <summary>
/// A message in its current state: the server side of <c>yanki.v1.ChatMessage</c>, the same object on the
/// WebSocket and in the HTTP pages.
/// </summary>
/// <param name="Id">Message id (a UUIDv7 on the wire).</param>
/// <param name="ConversationId">Conversation of the message.</param>
/// <param name="Seq">Gapless per-conversation sequence, from 1; never changes.</param>
/// <param name="Rev">Rev of the latest change (M2: the deletion); 0 when the message never changed.</param>
/// <param name="SenderId">Author.</param>
/// <param name="ClientMsgId">The sender's idempotency key.</param>
/// <param name="Body">Text; null once deleted.</param>
/// <param name="Metadata">
/// JSON object text, or null when none or once deleted. M5: a <see cref="MessageKind.Call"/> message stores its card here
/// in <see cref="Calls.CallCardForm"/>'s form (read it as <see cref="Call"/>); the wire mappings never send it.
/// </param>
/// <param name="CreatedAt">Stored creation time (UTC, the writing node's clock); advisory only, order is <paramref name="Seq"/>.</param>
/// <param name="DeletedAt">Set once deleted (K5).</param>
/// <param name="ParentId">M3 (T1): the thread root when the message is a reply; null on a root. Never changes.</param>
/// <param name="Kind">M3 (T6): the message kind; M3 writes <see cref="MessageKind.Text"/> only.</param>
/// <param name="EditedAt">M3 (T2): time of the latest edit; null when never edited and once deleted.</param>
/// <param name="Mentions">M3 (T4): the mention list as the sender wrote it; null when none and once deleted.</param>
/// <param name="Reactions">M3 (T3, P7): the bounded reaction summary in summary order; null when none and once deleted.</param>
/// <param name="Thread">
/// M3 (T1, P8): the thread summary of a root. Null means "not carried" (a reply, or a live frame that does not carry
/// it), never "no replies": every root read from SQL carries a summary, <see cref="ThreadSummaryRecord.Empty"/> when it
/// has no reply. That holds from the commit whose code fills it, independent of the announced feature level (docs/m3-plan.md
/// P19 a): M2 data then answers <c>"thread":{}</c> on its roots, so the answer bytes of M2 data change once.
/// m3-message-data re-pins the byte test (<c>M2AnswerBytesTests</c>) in that commit; m3-integration adds the byte check
/// of the SQL reader over seeded M2 data. Until then (this package) it stays absent.
/// </param>
/// <param name="DeletedByModerator">M3 (K5): deleted by someone other than the sender.</param>
/// <param name="Attachments">
/// M4 (T10): the files of a <see cref="MessageKind.File"/> message in send order, at most
/// <c>FileContract.MaxAttachmentsPerMessage</c>; null when none and once deleted (a deleted message carries no
/// attachment). Part of the rev state: a scan result or a preview of a bound file stamps a new rev.
/// </param>
/// <remarks>
/// The M3 parameters are optional and default to "absent": a record built the M2 way is an M2 message, and every
/// mapping writes nothing for a default (docs/protocol.md "Mesaj nesnesinin M3 alanları"), so M2 data gives the same
/// bytes on every path. The defaults allocate nothing.
/// </remarks>
public sealed record ChatMessageRecord(
    Guid Id,
    Guid ConversationId,
    long Seq,
    long Rev,
    Guid SenderId,
    Guid ClientMsgId,
    string? Body,
    string? Metadata,
    DateTime CreatedAt,
    DateTime? DeletedAt,
    Guid? ParentId = null,
    MessageKind Kind = MessageKind.Text,
    DateTime? EditedAt = null,
    MessageMentions? Mentions = null,
    IReadOnlyList<ReactionGroupRecord>? Reactions = null,
    ThreadSummaryRecord? Thread = null,
    bool DeletedByModerator = false,
    IReadOnlyList<AttachmentRecord>? Attachments = null)
{
    /// <summary>True once the message is deleted.</summary>
    public bool IsDeleted => DeletedAt is not null;

    /// <summary>
    /// M5 (T10): the card of a <see cref="MessageKind.Call"/> message, decoded from its stored form in
    /// <see cref="Metadata"/> (<see cref="Calls.CallCardForm"/>); null on any other message, once deleted (the delete
    /// empties the metadata, so the card goes with it), and when the stored text is not a card. Computed on each read, and
    /// only for a call message: every reader and writer of message rows carries it without knowing about cards.
    /// </summary>
    public Calls.CallCardRecord? Call => Kind == MessageKind.Call && !IsDeleted ? Calls.CallCardForm.Decode(Metadata) : null;

    /// <summary>Ids and counters only; never the body or the metadata.</summary>
    public override string ToString() =>
        $"ChatMessageRecord {{ Id = {Id}, ConversationId = {ConversationId}, Seq = {Seq}, Rev = {Rev}, Deleted = {IsDeleted} }}";
}

/// <summary>
/// The typed mention list of a message (M3, T4; <c>yanki.v1.Mentions</c>). Stored and returned as the sender wrote it:
/// the server does not filter it (non-members and unknown ids stay). Counters follow this list, never the body.
/// </summary>
/// <param name="UserIds">Distinct canonical user ids, at most <c>ChatOptions.MaxMentionsPerMessage</c>; may be empty when only <paramref name="Everyone"/> is set.</param>
/// <param name="Everyone">Mention of every member (K6).</param>
public sealed record MessageMentions(IReadOnlyList<Guid> UserIds, bool Everyone)
{
    /// <summary>True when the list mentions nobody (then the message has no mention list at all).</summary>
    public bool IsEmpty => UserIds.Count == 0 && !Everyone;

    /// <summary>Counts only.</summary>
    public override string ToString() => $"MessageMentions {{ Users = {UserIds.Count}, Everyone = {Everyone} }}";
}

/// <summary>
/// One emoji of a message's reaction summary (M3, T3, P7; <c>yanki.v1.ReactionGroup</c>). The summary carries no
/// recipient-specific field.
/// </summary>
/// <param name="Emoji">One fully-qualified standard emoji sequence (K8, P11).</param>
/// <param name="Count">Users who reacted with it; greater than 0.</param>
/// <param name="UserIds">
/// A subset of those users in the order they were added (at most 5 per entry, 20 over the whole summary). The entry
/// is complete exactly when <c>UserIds.Count == Count</c>.
/// </param>
public sealed record ReactionGroupRecord(string Emoji, int Count, IReadOnlyList<Guid> UserIds)
{
    /// <summary>Whether <see cref="UserIds"/> lists every user of this emoji.</summary>
    public bool IsComplete => UserIds.Count == Count;
}

/// <summary>
/// M4 (T10): one file of a message, the server side of <c>yanki.v1.Attachment</c>. Every field but
/// <paramref name="State"/> and <paramref name="HasPreview"/> is fixed when the upload is opened; the bounds of the text
/// fields are <c>Yanki.Core.Files.FileContract</c>'s.
/// </summary>
/// <param name="Id">The upload's id, also the attachment's.</param>
/// <param name="Name">The name the sender gave (never logged).</param>
/// <param name="MediaType"><c>type/subtype</c>, lower case, no parameters.</param>
/// <param name="Size">Bytes.</param>
/// <param name="Width">An image's width in pixels as the sender read it; null for other files.</param>
/// <param name="Height">An image's height; null when <paramref name="Width"/> is.</param>
/// <param name="Placeholder">The sender's blurhash; null when none.</param>
/// <param name="State">The check after completion: pending, clean, harmful (infected), could not be scanned (failed), not scanned (skipped).</param>
/// <param name="HasPreview">A thumbnail of the file ended clean or not scanned, and the file is neither harmful nor failed
/// (the preview route serves a not-scanned thumbnail only while unscanned downloads are allowed, K5).</param>
public sealed record AttachmentRecord(
    Guid Id,
    string Name,
    string MediaType,
    long Size,
    int? Width,
    int? Height,
    string? Placeholder,
    ScanStatus State,
    bool HasPreview)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"AttachmentRecord {{ Id = {Id}, Size = {Size}, State = {State} }}";
}

/// <summary>
/// The thread summary of a root (M3, T1; <c>thread_meta</c>, <c>yanki.v1.ThreadSummary</c>). Not part of the rev rule;
/// merged on its own (higher <see cref="LastReplySeq"/> wins). A deleted reply still counts.
/// </summary>
/// <param name="ReplyCount">Replies, deleted ones included.</param>
/// <param name="LastReplySeq">The highest reply seq; 0 when there is no reply.</param>
/// <param name="LastReplyAt">The <c>createdAt</c> of that reply (UTC); null when there is no reply.</param>
public sealed record ThreadSummaryRecord(int ReplyCount, long LastReplySeq, DateTime? LastReplyAt)
{
    /// <summary>The summary of a root without replies: carried as <c>thread: {}</c> (P8).</summary>
    public static ThreadSummaryRecord Empty { get; } = new(0, 0, null);
}

/// <summary>
/// One row of <c>GET /api/v1/sync</c>: a conversation as one member sees it (docs/protocol.md "GET
/// /api/v1/sync"). Every counter comes from the same statement.
/// </summary>
/// <param name="Id">Conversation id.</param>
/// <param name="Type">DM, group or channel.</param>
/// <param name="Title">Group or channel title; null for a DM (and for a group without a title).</param>
/// <param name="DmPeerId">For a DM, the other member; null otherwise.</param>
/// <param name="LastSeq"><c>conversations.last_seq</c>: the highest message seq (0 when empty).</param>
/// <param name="LastRev"><c>conversations.last_rev</c>: the highest change rev (0 when nothing changed).</param>
/// <param name="LastReadSeq">The member's read cursor. Unread = <c>LastSeq − LastReadSeq</c>.</param>
/// <param name="VisibleFromSeq">The member's visibility frontier (K7): seq below it is never visible to them.</param>
/// <param name="MembersRev"><c>conversations.members_rev</c> (T4).</param>
/// <param name="Role">The member's role.</param>
/// <param name="LastMessageAt">Time of the newest message; null when there is none.</param>
/// <param name="TeamId">M3 (T6): the channel's team; null for a DM, a group and a team-less channel.</param>
/// <param name="Visibility">M3 (T6): public or private, channels of a team only; null otherwise.</param>
/// <param name="General">M3 (K4 b): the team's General channel (which has no stored title).</param>
/// <param name="Topic">M3 (T6): the channel topic; null when none.</param>
/// <param name="Archived">M3 (T6): archived; no write is accepted.</param>
/// <param name="MentionCount">M3 (T4): <c>conversation_members.mention_count</c>.</param>
/// <param name="LastEveryoneSeq">M3 (T4, K6): seq of the latest mention of everyone; null when there was none.</param>
/// <param name="Muted">M3 (T6): the member muted the conversation.</param>
/// <param name="NotifyLevel">M3 (T6): the member's notification level.</param>
/// <param name="JoinedAt">
/// M4 (T16): <c>conversation_members.joined_at</c>, when the member's current membership began (UTC; a member removed and
/// added again has the time of the new row); null when the source does not read it (docs/protocol.md "<c>/sync</c>
/// satırının M4 alanı (T16)").
/// </param>
/// <remarks>
/// The M3 and M4 parameters are optional and default to the value the protocol writes nothing for (docs/protocol.md "HTTP
/// API (M3)", the "Yoksa" column): a row built the M2 way serializes byte for byte as in M2.
/// </remarks>
public sealed record SyncConversationRecord(
    Guid Id,
    ConversationType Type,
    string? Title,
    Guid? DmPeerId,
    long LastSeq,
    long LastRev,
    long LastReadSeq,
    long VisibleFromSeq,
    long MembersRev,
    ConversationRole Role,
    DateTime? LastMessageAt,
    Guid? TeamId = null,
    ChannelVisibility? Visibility = null,
    bool General = false,
    string? Topic = null,
    bool Archived = false,
    int MentionCount = 0,
    long? LastEveryoneSeq = null,
    bool Muted = false,
    NotifyLevel NotifyLevel = NotifyLevel.All,
    DateTime? JoinedAt = null)
{
    /// <summary>Ids and counters only; never the title.</summary>
    public override string ToString() =>
        $"SyncConversationRecord {{ Id = {Id}, Type = {Type}, LastSeq = {LastSeq}, LastRev = {LastRev}, MembersRev = {MembersRev} }}";
}

/// <summary>One member of a conversation.</summary>
/// <param name="UserId">The member.</param>
/// <param name="Role">Member, admin or owner (M2: admin has the rights of a member).</param>
/// <param name="VisibleFromSeq">The member's visibility frontier (K7); 1 for full history.</param>
/// <param name="JoinedAt">When the member was added (UTC); the oldest member inherits ownership (K9).</param>
public sealed record MemberRecord(Guid UserId, ConversationRole Role, long VisibleFromSeq, DateTime JoinedAt);

/// <summary>
/// A conversation's member list and <c>members_rev</c>, read in one statement (T4): the list is exactly
/// the member set of that version.
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="Type">DM, group or channel.</param>
/// <param name="MembersRev">The version the list belongs to.</param>
/// <param name="Members">Every current member; empty for a group whose last member left.</param>
public sealed record ConversationMembersSnapshot(
    Guid ConversationId,
    ConversationType Type,
    long MembersRev,
    IReadOnlyList<MemberRecord> Members);
