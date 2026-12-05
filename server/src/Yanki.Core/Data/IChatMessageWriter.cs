using Yanki.Core.Conversations;
using Yanki.Core.Identity;

namespace Yanki.Core.Data;

/// <summary>
/// The message write hot path of M2 (plan T4, T13; docs/protocol.md "Gönderim", "Silme"). Implemented by
/// m2-data; singleton, thread-safe, callable without a DI scope. Supersedes the M0 message appender (removed in M2).
/// </summary>
/// <remarks>
/// <para><b>Append</b> is one round trip and one transaction: <c>UPDATE conversations SET last_seq =
/// last_seq + 1 … OUTPUT</c> takes the conversation row lock (the total order); inside that lock a single
/// <c>UPDATE conversation_members</c> both proves the sender is a member and moves the sender's read
/// cursor to the new seq; when it touches no row the transaction rolls back and no seq is spent. The
/// message row is inserted under the same lock, and <c>members_rev</c> is returned by the same statement
/// that allocated the seq. Membership changes update the conversation row too, so they serialize with
/// sends on the same lock.</para>
/// <para>Duplicates are detected on <c>(sender_id, client_msg_id)</c> before anything is written, in the
/// same batch.</para>
/// <para>No method retries. Transient failures throw <see cref="DataUnavailableException"/>.</para>
/// <para>The per-conversation budget (T7) sits between the membership check and the write, in node memory,
/// so it cannot run inside the batch. The rule the caller (m2-chat) follows, for sends and deletes alike:
/// when the conversation has a budget, take a token first and call the write; if the write answers
/// <see cref="AppendStatus.NotMember"/>, <see cref="AppendStatus.Conflict"/>, a <see cref="AppendStatus.Duplicate"/>
/// whose sender is no longer a member, or <see cref="DeleteStatus.NotMember"/>, give the token back. When no
/// token is available, do not write: classify with <see cref="ClassifyAppendAsync"/> (send) or
/// <see cref="IConversationReader.IsMemberAsync"/> (delete) and answer from that. A non-member therefore
/// never sees <c>RATE_LIMITED</c> and never spends a seq.</para>
/// </remarks>
public interface IChatMessageWriter
{
    /// <summary>
    /// Appends a message, or reports why it was not appended. See <see cref="AppendStatus"/> for what each
    /// outcome carries.
    /// </summary>
    Task<AppendResult> AppendAsync(ChatAppendRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the duplicate, conflict and membership checks of <see cref="AppendAsync"/> without writing
    /// anything and without taking the conversation row lock for write. Returns
    /// <see cref="AppendStatus.WouldAppend"/> where <see cref="AppendAsync"/> would have appended. Used when
    /// the per-conversation budget is exhausted, so the caller can still answer exactly as the protocol
    /// orders (duplicate of a non-member → Ack; conflict → CONFLICT; non-member → NOT_FOUND; otherwise
    /// RATE_LIMITED) without spending a seq.
    /// </summary>
    Task<AppendResult> ClassifyAppendAsync(ChatAppendRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the caller's own message (K5): assigns the next per-conversation
    /// <c>rev</c> under the conversation row lock, clears body and metadata, sets <c>deleted_at</c>; the row
    /// stays. One round trip; the checks run in the protocol order and stop at the first failure.
    /// </summary>
    Task<DeleteResult> DeleteAsync(Guid conversationId, Guid messageId, Guid actorId, CancellationToken cancellationToken);

    /// <summary>
    /// M3 (docs/protocol.md "Silme (M3)"): the delete with the moderator rule. Same batch shape as the M2 delete
    /// (conversation row lock, <c>last_rev + 1</c>, no table variable, temporary table or <c>OUTPUT … INTO</c>, plan §3
    /// "Mesaj başına koşan partiler"); the checks run in the protocol order and stop at the first failure. A delete by
    /// someone other than the sender sets <c>deleted_by</c>, makes the state carry <c>deletedByModerator</c> and writes
    /// the <c>message.moderator_delete</c> audit row in the same transaction. Every delete writes its
    /// <c>message_changes</c> row (T9) in the same transaction and empties the reaction summary and mention list.
    /// Implemented by m3-message-data; the default refuses loudly until then.
    /// </summary>
    Task<DeleteResult> DeleteAsync(MessageDeleteRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The M3 delete is not implemented yet (m3-message-data).");

    /// <summary>
    /// M3 (T2, docs/protocol.md "Düzenleme" steps 4 to 12 after the per-conversation budget, which the caller holds):
    /// one round trip under the conversation row lock: member, message (exists, visible, not deleted), sender, no
    /// change (returns the current rev, nothing written), archive, edit window, mention of everyone, fit, then the
    /// write: next rev, body, mention list, <c>edited_at</c>, the <c>message_changes</c> row. Mention counters and
    /// <c>last_everyone_seq</c> are never touched. No table variable, temporary table or <c>OUTPUT … INTO</c>.
    /// Implemented by m3-message-data.
    /// </summary>
    Task<MessageWriteResult> EditAsync(MessageEditRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("EditMessage is not implemented yet (m3-message-data).");

    /// <summary>
    /// M3 (T3, docs/protocol.md "Reaksiyon" steps 3 to 9 after the per-conversation budget): one round trip under the
    /// conversation row lock: member, message, no change (the user already has, or has not, that reaction: current
    /// rev, nothing written), archive, limit (add only), fit, then the write: next rev, the <c>reactions</c> row, the
    /// summary updated from the stored summary and the change alone (P7; never by counting the message's reactions).
    /// Returns the user's complete emoji set on the message at the new rev (<see cref="OwnReactionsUpdatedEvent"/>).
    /// No <c>message_changes</c> row (a reaction does not change the indexed text). Implemented by m3-message-data.
    /// </summary>
    Task<MessageWriteResult> ReactAsync(ReactionWriteRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Reactions are not implemented yet (m3-message-data).");
}

/// <summary>What <see cref="IChatMessageWriter.AppendAsync"/> persists (the kind is <c>text</c> in M2).</summary>
/// <param name="ConversationId">Target conversation.</param>
/// <param name="SenderId">Author.</param>
/// <param name="ClientMsgId">Idempotency key, unique per sender across all conversations.</param>
/// <param name="Body">Non-empty, at most <c>ChatOptions.MaxBodyLength</c> UTF-16 units (validated by the caller).</param>
/// <param name="Metadata">JSON object text or null (validated by the caller).</param>
/// <param name="ParentId">
/// M3 (T1): the thread root. When set, the batch checks it under the lock (a message of this conversation, not itself a
/// reply, <c>seq ≥</c> the sender's <c>visible_from_seq</c>; a deleted root is accepted), updates the root's
/// <c>thread_meta</c> in the transaction, and moves neither the sender's read cursor nor their mention counter.
/// </param>
/// <param name="Mentions">
/// M3 (T4): stored as written. When it lists users, the counters of those who are members now (the sender excluded)
/// rise by one in the transaction; when it mentions everyone, <c>last_everyone_seq</c> takes the new seq in the
/// <c>UPDATE</c> that allocates it, after the right check of <paramref name="Everyone"/>.
/// </param>
/// <param name="Everyone">
/// M3 (T4, T5, K6): who may mention everyone, from <c>IAuthz.RequiredRoles(ConversationAction.MentionEveryone)</c> and
/// <c>ChatOptions.EveryoneMaxMembers</c>; read only when <paramref name="Mentions"/> mentions everyone.
/// </param>
/// <param name="AttachmentIds">
/// M4 (T10, docs/protocol.md "Gönderim (M4)"): the completed uploads the message binds, in order, 1 to
/// <c>FileContract.MaxAttachmentsPerMessage</c> distinct non-zero ids (validated by the caller); null for a message
/// without attachments. When set, the message's kind is <c>File</c>, <paramref name="Body"/> may be empty, and the batch
/// checks every attachment under its row lock after the conversation lock (the sender's file upload of this
/// conversation, stored, bound to no message, not found harmful, not expired); one that fails refuses the whole send
/// (<see cref="AppendStatus.AttachmentRejected"/>, no seq spent). A duplicate ignores the list (the original wins).
/// </param>
/// <remarks>
/// A root send without mentions (both null) is the M2 batch: no extra statement, no extra branch in SQL (plan §8
/// item 2). On a root send the batch also sets the sender's <c>mention_count</c> to 0 in the statement that moves
/// their cursor (T4). The archive check sits in the condition of the <c>UPDATE</c> that allocates the seq. M4: a send
/// without <paramref name="AttachmentIds"/> runs no statement more than in M3.
/// </remarks>
public sealed record ChatAppendRequest(
    Guid ConversationId,
    Guid SenderId,
    Guid ClientMsgId,
    string Body,
    string? Metadata,
    Guid? ParentId = null,
    MessageMentions? Mentions = null,
    EveryoneMentionRule? Everyone = null,
    IReadOnlyList<Guid>? AttachmentIds = null)
{
    /// <summary>Never the body or the metadata.</summary>
    public override string ToString() => $"ChatAppendRequest {{ ConversationId = {ConversationId}, ClientMsgId = {ClientMsgId} }}";
}

/// <summary>Outcome kind of an append (or of its classification).</summary>
public enum AppendStatus
{
    /// <summary>
    /// Written. <see cref="AppendResult.Message"/> is the new message (<c>Rev = 0</c>),
    /// <see cref="AppendResult.MembersRev"/> was read in the same statement that allocated the seq, the
    /// sender's <c>last_read_seq</c> is now the new seq, <see cref="AppendResult.SenderIsMember"/> is true.
    /// </summary>
    Appended = 0,

    /// <summary>
    /// The sender already stored a message with this client message id in this conversation; nothing was
    /// written. <see cref="AppendResult.Message"/> is the stored message in its current state (it may be
    /// deleted), <see cref="AppendResult.SenderIsMember"/> tells whether the sender is still a member,
    /// <see cref="AppendResult.MembersRev"/> comes from the same statement. The caller acks with the
    /// original id and seq and re-broadcasts only when the sender is still a member.
    /// </summary>
    Duplicate = 1,

    /// <summary>The sender used this client message id in another conversation. Nothing else is reported.</summary>
    Conflict = 2,

    /// <summary>The conversation does not exist or the sender is not (or no longer) a member. No seq was spent.</summary>
    NotMember = 3,

    /// <summary>Only from <see cref="IChatMessageWriter.ClassifyAppendAsync"/>: an append would be written.</summary>
    WouldAppend = 4,

    /// <summary>M3 (T1): <c>ParentId</c> is not a root of this conversation visible to the sender. No seq was spent (<c>NOT_FOUND</c>).</summary>
    RootNotFound = 5,

    /// <summary>M3 (T4): the sender may not mention everyone here. No seq was spent (<c>FORBIDDEN</c>).</summary>
    EveryoneNotAllowed = 6,

    /// <summary>M3 (T6): the conversation is archived. No seq was spent (<c>FORBIDDEN</c>, "The conversation is archived.").</summary>
    Archived = 7,

    /// <summary>
    /// M4 (T10): an attachment of <see cref="ChatAppendRequest.AttachmentIds"/> failed its check (step 8 of "Gönderim
    /// (M4)"). No seq was spent, nothing was bound (<c>ATTACHMENT_REJECTED</c>).
    /// </summary>
    AttachmentRejected = 8,
}

/// <summary>
/// M3 (T4, T5, K6): the rule for a mention of everyone, passed into the write batch so that SQL decides under the lock
/// with the committed member count and role while the rule itself lives once, in <c>IAuthz</c>.
/// </summary>
/// <param name="MaxMembersForAnyone">Up to this member count (<c>conversations.member_count</c>; P9: counted once under the lock when null) every member may.</param>
/// <param name="AboveThreshold">Above it, the least effective role per conversation type (in a channel the team owner counts as <c>owner</c>, read without lock, P3).</param>
public sealed record EveryoneMentionRule(int MaxMembersForAnyone, ConversationRoleRequirement AboveThreshold);

/// <summary>Result of an append or of its classification.</summary>
/// <param name="Status">The outcome kind.</param>
/// <param name="Message">See <see cref="AppendStatus"/>; null for Conflict, NotMember and WouldAppend.</param>
/// <param name="MembersRev">See <see cref="AppendStatus"/>; 0 when not reported.</param>
/// <param name="SenderIsMember">See <see cref="AppendStatus"/>.</param>
public sealed record AppendResult(AppendStatus Status, ChatMessageRecord? Message, long MembersRev, bool SenderIsMember);

/// <summary>Outcome kind of both <c>IChatMessageWriter.DeleteAsync</c> overloads, in the order the checks run.</summary>
public enum DeleteStatus
{
    /// <summary>Deleted now: <see cref="DeleteResult.Message"/> is the current state with the new rev; <see cref="DeleteResult.MembersRev"/> from the same statement.</summary>
    Deleted = 0,

    /// <summary>The conversation does not exist or the actor is not a member (first check).</summary>
    NotMember = 1,

    /// <summary>No message with that id in this conversation, or it lies outside the actor's visibility (K7).</summary>
    MessageNotFound = 2,

    /// <summary>The message exists and is visible but its sender is someone else.</summary>
    NotSender = 3,

    /// <summary>Already deleted: nothing written, no new rev; <see cref="DeleteResult.Message"/> is the stored state with its existing rev.</summary>
    AlreadyDeleted = 4,

    /// <summary>M3 (T6): the conversation is archived; nothing written (<c>FORBIDDEN</c>).</summary>
    Archived = 5,

    /// <summary>
    /// M3 (K5): the caller is the sender but deleting one's own message is disabled
    /// (<c>ChatOptions.AllowDeleteOwnMessage</c> false) and the caller is no moderator; nothing written.
    /// </summary>
    OwnDeletionDisabled = 6,
}

/// <summary>M3: what <see cref="IChatMessageWriter.DeleteAsync(MessageDeleteRequest, CancellationToken)"/> deletes.</summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MessageId">The message.</param>
/// <param name="ActorId">Who deletes.</param>
/// <param name="AllowOwn">K5: <c>ChatOptions.AllowDeleteOwnMessage</c>.</param>
/// <param name="Moderator">
/// Who may delete another member's message, from <c>IAuthz.RequiredRoles(ConversationAction.DeleteOthersMessage)</c>:
/// in a channel the effective role (stored role, or <c>owner</c> for the team's owner, read under the conversation lock
/// without locking <c>teams</c>, P3); a type the requirement leaves null has no moderator delete.
/// </param>
/// <param name="ByOrgAdmin">
/// K10: the org admin's removal from the admin panel (docs/protocol.md "Silme (M3)": "telde aynı sonucu üretir"):
/// membership and role checks are skipped (the admin need not be a member and never reads the content), the result
/// is a moderator delete with its audit row; the archive refuses nobody's removal then (P20 l). Set only by the admin
/// endpoint after <c>AuthzAction.TeamsModerate</c>.
/// </param>
/// <param name="ActorAddress">The client address for the audit row (P20 d; at most 45 characters are stored, never logged); null when unknown.</param>
public sealed record MessageDeleteRequest(
    Guid ConversationId,
    Guid MessageId,
    Guid ActorId,
    bool AllowOwn,
    ConversationRoleRequirement Moderator,
    bool ByOrgAdmin = false,
    string? ActorAddress = null)
{
    /// <summary>Never the address.</summary>
    public override string ToString() => $"MessageDeleteRequest {{ ConversationId = {ConversationId}, MessageId = {MessageId}, ByOrgAdmin = {ByOrgAdmin} }}";
}

/// <summary>M3 (T2): what <see cref="IChatMessageWriter.EditAsync"/> writes.</summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MessageId">The message.</param>
/// <param name="EditorId">Who edits (must be the sender).</param>
/// <param name="Body">The complete new body.</param>
/// <param name="Mentions">The complete new list; null empties it.</param>
/// <param name="Now">The server clock (<c>TimeProvider</c>) for the edit window and <c>edited_at</c>.</param>
/// <param name="EditWindowSeconds"><c>ChatOptions.EditWindowSeconds</c>; 0 = no window.</param>
/// <param name="Everyone">Checked only when <paramref name="Mentions"/> mentions everyone.</param>
/// <param name="MaxTextUnits">
/// The fit check (step 11): <see cref="MessageStateSize.MaxTextUnits"/> of the hub's <c>MaxFrameBytes</c> and the
/// mention and reaction limits, computed by the caller. The batch compares the new body's length plus the stored
/// metadata's UTF-16 units (<c>ISNULL(DATALENGTH(metadata), 0) / 2</c>), plus <see cref="MessageStateSize.AttachmentUnits"/>
/// of a file message's attachments (M4), with it and nothing else (the formula's remarks); above it the result is
/// <see cref="MessageWriteStatus.TooLarge"/>. M4: <paramref name="Body"/> may be empty; the batch then answers
/// <see cref="MessageWriteStatus.BodyRequired"/> unless the message is a file message (step 5b).
/// </param>
public sealed record MessageEditRequest(
    Guid ConversationId,
    Guid MessageId,
    Guid EditorId,
    string Body,
    MessageMentions? Mentions,
    DateTime Now,
    int EditWindowSeconds,
    EveryoneMentionRule Everyone,
    int MaxTextUnits)
{
    /// <summary>Never the body.</summary>
    public override string ToString() => $"MessageEditRequest {{ ConversationId = {ConversationId}, MessageId = {MessageId} }}";
}

/// <summary>M3 (T3): what <see cref="IChatMessageWriter.ReactAsync"/> writes.</summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MessageId">The message.</param>
/// <param name="UserId">The reacting user.</param>
/// <param name="Emoji">A member of the standard set (validated by the caller), compared byte for byte.</param>
/// <param name="Add">True adds, false removes.</param>
/// <param name="MaxReactionsPerMessage"><c>ChatOptions.MaxReactionsPerMessage</c>: distinct emojis a summary may hold.</param>
/// <param name="MaxTextUnits">
/// The fit check (step 8), as for <see cref="MessageEditRequest.MaxTextUnits"/>: the stored body's and metadata's UTF-16
/// units (<c>DATALENGTH / 2</c> each, NULL as 0) against it; a removal is checked the same way.
/// </param>
/// <param name="Now">The server clock for <c>reactions.created_at</c>.</param>
public sealed record ReactionWriteRequest(
    Guid ConversationId,
    Guid MessageId,
    Guid UserId,
    string Emoji,
    bool Add,
    int MaxReactionsPerMessage,
    int MaxTextUnits,
    DateTime Now);

/// <summary>M3: outcome kind of an edit or a reaction write, in the order the checks run.</summary>
public enum MessageWriteStatus
{
    /// <summary>Written: <see cref="MessageWriteResult.Message"/> is the current state with the new rev; <see cref="MessageWriteResult.MembersRev"/> from the same statement.</summary>
    Written = 0,

    /// <summary>The conversation does not exist or the caller is not a member.</summary>
    NotMember = 1,

    /// <summary>No such message, outside the caller's visibility, or deleted.</summary>
    MessageNotFound = 2,

    /// <summary>Edit only: the caller is not the sender.</summary>
    NotSender = 3,

    /// <summary>Nothing to change: nothing written; <see cref="MessageWriteResult.Message"/> is the stored state (its rev is the ack's).</summary>
    NoChange = 4,

    /// <summary>The conversation is archived.</summary>
    Archived = 5,

    /// <summary>Edit only: the edit window has passed.</summary>
    EditWindowPassed = 6,

    /// <summary>Edit only: the new list mentions everyone and the caller may not.</summary>
    EveryoneNotAllowed = 7,

    /// <summary>Add only: the emoji is new to the summary and it already holds <c>MaxReactionsPerMessage</c> emojis.</summary>
    TooManyReactions = 8,

    /// <summary>The new state would not fit (<c>MaxTextUnits</c>, <see cref="MessageStateSize"/>); no rev was spent.</summary>
    TooLarge = 9,

    /// <summary>
    /// M4 (docs/protocol.md "Düzenleme (M4)" step 5b): edit only: the new body is empty and the message is not a file
    /// message (<c>INVALID_FRAME</c>); nothing written.
    /// </summary>
    BodyRequired = 10,
}

/// <summary>M3: result of an edit or a reaction write.</summary>
/// <param name="Status">The outcome kind.</param>
/// <param name="Message">Current state for Written and NoChange; null otherwise.</param>
/// <param name="MembersRev">For Written; 0 otherwise.</param>
/// <param name="OwnEmojis">Reactions, Written and NoChange: the user's complete emoji set on the message at <c>Message.Rev</c>; null for edits.</param>
public sealed record MessageWriteResult(MessageWriteStatus Status, ChatMessageRecord? Message, long MembersRev, IReadOnlyList<string>? OwnEmojis = null);

/// <summary>Result of a delete.</summary>
/// <param name="Status">The outcome kind.</param>
/// <param name="Message">Current state for Deleted and AlreadyDeleted; null otherwise.</param>
/// <param name="MembersRev">For Deleted; 0 otherwise.</param>
public sealed record DeleteResult(DeleteStatus Status, ChatMessageRecord? Message, long MembersRev);
