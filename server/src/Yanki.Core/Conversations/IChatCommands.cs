using Yanki.Core.Data;

namespace Yanki.Core.Conversations;

/// <summary>
/// The chat use cases behind the WebSocket requests (docs/protocol.md "Gönderim", "Silme", "Okundu").
/// Implemented by m2-chat in <c>Yanki.Core/Chat</c>; called by m2-hub-inbound from the per-connection
/// request queue. Singleton, thread-safe.
/// </summary>
/// <remarks>
/// <para>Split of the evaluation order between the two packages: the caller (hub-inbound) has already done
/// the frame check (<c>INVALID_FRAME</c>: valid non-zero ids, non-empty body, metadata empty or a JSON
/// object), the size check (<c>LIMIT_EXCEEDED</c>: <c>ChatOptions.MaxBodyLength</c>,
/// <c>MaxMetadataBytes</c>, the encoded event within <c>MaxFrameBytes</c>) and the per-user budget and
/// request queue (<c>RATE_LIMITED</c>). The use case does everything after that: duplicate, conflict,
/// membership, the per-conversation budget, the write, and publishing the events to
/// <see cref="IChatEventSink"/> before it returns. Publishing only enqueues (see <see cref="IChatEventSink"/>),
/// so the outcome never waits for a delivery-side member-cache reload or any other delivery I/O.</para>
/// <para>Transient backend failures surface as <c>Yanki.Core.Data.DataUnavailableException</c> (the caller
/// answers <c>UNAVAILABLE</c>); any other exception is a bug (<c>INTERNAL</c>). Outcomes are never
/// exceptions.</para>
/// </remarks>
public interface IChatCommands
{
    /// <summary>Steps 4 to 6 of "Gönderim".</summary>
    ValueTask<SendOutcome> SendAsync(SendCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// "Silme (M3)" after the per-user budget: membership, per-conversation budget, message, sender or moderator,
    /// already deleted, archive, delete. K5: <c>ChatOptions.AllowDeleteOwnMessage</c> applies only to a caller who is
    /// not a moderator, and only after the message check; then the outcome is
    /// <see cref="ChatCommandStatus.Forbidden"/> with <see cref="DeleteOutcome.DeletionDisabled"/> set. A caller of
    /// this method never short-circuits on the option: a moderator's delete and the answer a non-member gets depend
    /// on the order above.
    /// </summary>
    ValueTask<DeleteOutcome> DeleteAsync(DeleteCommand command, CancellationToken cancellationToken);

    /// <summary>"Okundu" after the per-user budget: membership, then the monotonic, clamped cursor move.</summary>
    ValueTask<MarkReadOutcome> MarkReadAsync(MarkReadCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// M3 (T2, docs/protocol.md "Düzenleme"): steps 4 to 12 after the caller's frame, size and per-user send budget
    /// checks: membership, per-conversation budget, message, sender, no change, archive, edit window, mention of
    /// everyone, fit, write; publishes <see cref="MessageChangedEvent"/> when a new rev was taken. Implemented by
    /// m3-chat; the default refuses loudly until then.
    /// </summary>
    ValueTask<EditOutcome> EditAsync(EditCommand command, CancellationToken cancellationToken) =>
        throw new NotSupportedException("EditMessage is not implemented yet (m3-chat).");

    /// <summary>
    /// M3 (T3, docs/protocol.md "Reaksiyon"): steps 3 to 9 of <c>AddReaction</c> / <c>RemoveReaction</c> after the
    /// caller's frame check (emoji in the standard set) and per-user reaction budget: membership, per-conversation
    /// budget, message, no change, archive, limit (add only), fit, write; publishes <see cref="MessageChangedEvent"/>
    /// and <see cref="OwnReactionsUpdatedEvent"/> when a new rev was taken. Implemented by m3-chat.
    /// </summary>
    ValueTask<ReactionOutcome> ReactAsync(ReactionCommand command, CancellationToken cancellationToken) =>
        throw new NotSupportedException("AddReaction and RemoveReaction are not implemented yet (m3-chat).");

    /// <summary>
    /// M3 (K10): the org admin removes a message from the admin panel. The same result on the wire as a moderator
    /// delete (<c>deletedByModerator</c>, a new rev, <see cref="MessageChangedEvent"/>), with the
    /// <c>message.moderator_delete</c> audit row in the same transaction; the admin needs no membership and reads no
    /// content; it works in an archived channel too (P20 l). The audit row carries the admin's id and client address
    /// (<paramref name="admin"/>, P20 d). The caller (the admin endpoint) has checked <c>AuthzAction.TeamsModerate</c>.
    /// Implemented by m3-chat.
    /// </summary>
    ValueTask<DeleteOutcome> RemoveAsOrgAdminAsync(ModerationActor admin, Guid conversationId, Guid messageId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The admin message removal is not implemented yet (m3-chat).");
}

/// <summary>A validated <c>SendMessage</c>.</summary>
/// <param name="SenderId">The connection's user.</param>
/// <param name="ConversationId">Target conversation.</param>
/// <param name="ClientMsgId">The sender's idempotency key.</param>
/// <param name="Body">Non-empty text within <c>MaxBodyLength</c>.</param>
/// <param name="Metadata">A JSON object text within <c>MaxMetadataBytes</c>, or null.</param>
/// <param name="ParentId">M3 (T1): the thread root when the message is a reply (a valid, non-zero id); null for a root.</param>
/// <param name="Mentions">M3 (T4): the typed list, distinct ids within <c>MaxMentionsPerMessage</c>; null when it mentions nobody.</param>
/// <param name="AttachmentIds">
/// M4 (T10): the uploads the message binds, 1 to <c>FileContract.MaxAttachmentsPerMessage</c> distinct non-zero ids in
/// the request's order (the caller's frame check); null for a message without attachments. With attachments
/// <paramref name="Body"/> may be empty (an optional caption).
/// </param>
/// <remarks>
/// A send with neither <paramref name="ParentId"/> nor <paramref name="Mentions"/> is an M2 send and runs no extra
/// statement (docs/protocol.md "Gönderim (M3)"); M4: nor does one without <paramref name="AttachmentIds"/>.
/// </remarks>
public sealed record SendCommand(
    Guid SenderId,
    Guid ConversationId,
    Guid ClientMsgId,
    string Body,
    string? Metadata,
    Guid? ParentId = null,
    MessageMentions? Mentions = null,
    IReadOnlyList<Guid>? AttachmentIds = null)
{
    /// <summary>Never the body or the metadata.</summary>
    public override string ToString() => $"SendCommand {{ ConversationId = {ConversationId}, ClientMsgId = {ClientMsgId} }}";
}

/// <summary>A validated <c>DeleteMessage</c>.</summary>
/// <param name="ActorId">Who deletes.</param>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MessageId">The message.</param>
/// <param name="ActorAddress">
/// The client address of the connection the request came on, for a moderator delete's audit row (P20 d, bt); null when
/// unknown. Never logged.
/// </param>
public sealed record DeleteCommand(Guid ActorId, Guid ConversationId, Guid MessageId, string? ActorAddress = null)
{
    /// <summary>Never the address.</summary>
    public override string ToString() => $"DeleteCommand {{ ConversationId = {ConversationId}, MessageId = {MessageId} }}";
}

/// <summary>A validated <c>MarkRead</c> (<paramref name="Seq"/> ≥ 0).</summary>
public sealed record MarkReadCommand(Guid ReaderId, Guid ConversationId, long Seq);

/// <summary>How a chat command ended; maps one to one onto the WebSocket reply.</summary>
public enum ChatCommandStatus
{
    /// <summary><c>Ack</c>.</summary>
    Ok = 0,

    /// <summary><c>Error{NOT_FOUND}</c>: no such conversation, not a member, or (delete) no such visible message.</summary>
    NotFound = 1,

    /// <summary><c>Error{CONFLICT}</c>: the client message id was used in another conversation.</summary>
    Conflict = 2,

    /// <summary><c>Error{FORBIDDEN}</c>: a member without the right (another user's message, or deletion disabled).</summary>
    Forbidden = 3,

    /// <summary><c>Error{RATE_LIMITED, retryAfterMs}</c>: the per-conversation budget.</summary>
    RateLimited = 4,

    /// <summary>
    /// M3: <c>Error{LIMIT_EXCEEDED}</c>: a limit only the stored state can show (the edited or reacted state does not fit
    /// <c>MaxFrameBytes</c>, or a new emoji above <c>MaxReactionsPerMessage</c>). No rev was spent.
    /// </summary>
    LimitExceeded = 5,

    /// <summary>M4 (T10): <c>Error{ATTACHMENT_REJECTED}</c>: an attachment of the send failed its check; permanent, no seq spent.</summary>
    AttachmentRejected = 6,

    /// <summary>
    /// M4: <c>Error{INVALID_FRAME}</c> that only the stored message can show: an empty-bodied edit of a message that is not
    /// a file message (docs/protocol.md "Düzenleme (M4)" step 5b).
    /// </summary>
    InvalidFrame = 7,
}

/// <summary>
/// M3: why a <see cref="ChatCommandStatus.Forbidden"/> was answered, when the protocol gives the <c>Error</c> a fixed
/// <c>message</c> (docs/protocol.md "Gönderim (M3)", "Düzenleme", "Mention ve sayaçlar"). The hub writes the text;
/// <see cref="None"/> means the plain <c>FORBIDDEN</c>.
/// </summary>
public enum ChatRefusal
{
    /// <summary>No fixed text (another user's message, no moderator right).</summary>
    None = 0,

    /// <summary>"Deleting messages is not enabled." (K5, <c>AllowDeleteOwnMessage</c> false).</summary>
    DeletionDisabled = 1,

    /// <summary>"The conversation is archived."</summary>
    Archived = 2,

    /// <summary>"The edit window has passed."</summary>
    EditWindowPassed = 3,

    /// <summary>"Mentioning everyone is not allowed here."</summary>
    EveryoneNotAllowed = 4,
}

/// <summary>Result of <see cref="IChatCommands.SendAsync"/>.</summary>
/// <param name="Status">The reply kind.</param>
/// <param name="MessageId">On <see cref="ChatCommandStatus.Ok"/>: the message id (the original one for a duplicate).</param>
/// <param name="Seq">On Ok: the message seq (the original one for a duplicate).</param>
/// <param name="CreatedAt">On Ok: the stored creation time.</param>
/// <param name="Duplicate">On Ok: the send was a retry of a stored message (re-broadcast when the sender is still a member).</param>
/// <param name="RetryAfter">On <see cref="ChatCommandStatus.RateLimited"/>: when a retry can succeed.</param>
/// <param name="Refusal">M3: on <see cref="ChatCommandStatus.Forbidden"/>, archived or mention of everyone refused.</param>
public sealed record SendOutcome(
    ChatCommandStatus Status,
    Guid MessageId = default,
    long Seq = 0,
    DateTime CreatedAt = default,
    bool Duplicate = false,
    TimeSpan RetryAfter = default,
    ChatRefusal Refusal = ChatRefusal.None);

/// <summary>Result of <see cref="IChatCommands.DeleteAsync"/> (M3: also the moderator delete).</summary>
/// <param name="Status">The reply kind.</param>
/// <param name="MessageId">On Ok: the deleted message.</param>
/// <param name="Rev">On Ok: the deletion's rev (the existing one when it was already deleted).</param>
/// <param name="DeletionDisabled">On Forbidden: K5 answered no (message "Deleting messages is not enabled.").</param>
/// <param name="RetryAfter">On RateLimited.</param>
/// <param name="Refusal">M3: on Forbidden, <see cref="ChatRefusal.Archived"/> (and <see cref="ChatRefusal.DeletionDisabled"/> with <paramref name="DeletionDisabled"/>).</param>
/// <param name="DeletedByModerator">M3: on Ok, the caller is not the sender (K5): the state built from the ack carries <c>deletedByModerator</c>.</param>
public sealed record DeleteOutcome(
    ChatCommandStatus Status,
    Guid MessageId = default,
    long Rev = 0,
    bool DeletionDisabled = false,
    TimeSpan RetryAfter = default,
    ChatRefusal Refusal = ChatRefusal.None,
    bool DeletedByModerator = false);

/// <summary>Result of <see cref="IChatCommands.MarkReadAsync"/>.</summary>
/// <param name="Status"><see cref="ChatCommandStatus.Ok"/> or <see cref="ChatCommandStatus.NotFound"/>.</param>
/// <param name="LastReadSeq">On Ok: the cursor after the request.</param>
/// <param name="Advanced">On Ok: the cursor moved (then a <see cref="ReadAdvancedEvent"/> was published).</param>
public sealed record MarkReadOutcome(ChatCommandStatus Status, long LastReadSeq = 0, bool Advanced = false);

/// <summary>
/// M3 (T2): a validated <c>EditMessage</c> (ids valid, body within <c>MaxBodyLength</c>, mentions distinct within
/// <c>MaxMentionsPerMessage</c>). The body is non-empty, except (M4, "Düzenleme (M4)") on a node announcing level 4: an empty
/// body is then a file message's emptied caption, refused under the lock for any other message (step 5b).
/// </summary>
/// <param name="EditorId">The connection's user.</param>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MessageId">The message.</param>
/// <param name="Body">The complete new body.</param>
/// <param name="Mentions">The complete new list; null = no mentions (the list is emptied).</param>
/// <param name="MaxFrameBytes">
/// The hub's <c>Yanki:Realtime:MaxFrameBytes</c> (m3-hub sets it from <c>RealtimeOptions</c>, which Core cannot read); the
/// use case turns it into the batch's bound with <see cref="MessageStateSize.MaxTextUnits"/> (step 11).
/// </param>
public sealed record EditCommand(Guid EditorId, Guid ConversationId, Guid MessageId, string Body, MessageMentions? Mentions, int MaxFrameBytes)
{
    /// <summary>Never the body.</summary>
    public override string ToString() => $"EditCommand {{ ConversationId = {ConversationId}, MessageId = {MessageId} }}";
}

/// <summary>M3 (T3): a validated <c>AddReaction</c> or <c>RemoveReaction</c> (the emoji is in the standard set, K8).</summary>
/// <param name="UserId">The connection's user.</param>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MessageId">The message.</param>
/// <param name="Emoji">The emoji, compared byte for byte.</param>
/// <param name="Add">True for <c>AddReaction</c>, false for <c>RemoveReaction</c>.</param>
/// <param name="MaxFrameBytes">As <see cref="EditCommand.MaxFrameBytes"/> (step 8).</param>
public sealed record ReactionCommand(Guid UserId, Guid ConversationId, Guid MessageId, string Emoji, bool Add, int MaxFrameBytes);

/// <summary>M3: result of <see cref="IChatCommands.EditAsync"/>.</summary>
/// <param name="Status">The reply kind.</param>
/// <param name="MessageId">On Ok: the message.</param>
/// <param name="Rev">On Ok: the edit's rev, or the current rev when nothing changed (0 for a never-changed message).</param>
/// <param name="Refusal">On Forbidden: the fixed text, if any.</param>
/// <param name="RetryAfter">On RateLimited.</param>
public sealed record EditOutcome(
    ChatCommandStatus Status,
    Guid MessageId = default,
    long Rev = 0,
    ChatRefusal Refusal = ChatRefusal.None,
    TimeSpan RetryAfter = default);

/// <summary>M3: result of <see cref="IChatCommands.ReactAsync"/>.</summary>
/// <param name="Status">The reply kind.</param>
/// <param name="MessageId">On Ok: the message.</param>
/// <param name="Rev">On Ok: the write's rev, or the current rev when nothing changed.</param>
/// <param name="Refusal">On Forbidden: <see cref="ChatRefusal.Archived"/>.</param>
/// <param name="RetryAfter">On RateLimited.</param>
public sealed record ReactionOutcome(
    ChatCommandStatus Status,
    Guid MessageId = default,
    long Rev = 0,
    ChatRefusal Refusal = ChatRefusal.None,
    TimeSpan RetryAfter = default);
