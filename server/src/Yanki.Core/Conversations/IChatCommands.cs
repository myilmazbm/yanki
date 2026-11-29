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
    /// "Silme" after the per-user budget: membership, per-conversation budget, message, sender, already
    /// deleted, delete. K5: the sender may delete their own message; with <c>ChatOptions.AllowDeleteOwnMessage</c> false the
    /// outcome is always <see cref="ChatCommandStatus.Forbidden"/> with
    /// <see cref="DeleteOutcome.DeletionDisabled"/> set.
    /// </summary>
    ValueTask<DeleteOutcome> DeleteAsync(DeleteCommand command, CancellationToken cancellationToken);

    /// <summary>"Okundu" after the per-user budget: membership, then the monotonic, clamped cursor move.</summary>
    ValueTask<MarkReadOutcome> MarkReadAsync(MarkReadCommand command, CancellationToken cancellationToken);
}

/// <summary>A validated <c>SendMessage</c>.</summary>
/// <param name="SenderId">The connection's user.</param>
/// <param name="ConversationId">Target conversation.</param>
/// <param name="ClientMsgId">The sender's idempotency key.</param>
/// <param name="Body">Non-empty text within <c>MaxBodyLength</c>.</param>
/// <param name="Metadata">A JSON object text within <c>MaxMetadataBytes</c>, or null.</param>
public sealed record SendCommand(Guid SenderId, Guid ConversationId, Guid ClientMsgId, string Body, string? Metadata)
{
    /// <summary>Never the body or the metadata.</summary>
    public override string ToString() => $"SendCommand {{ ConversationId = {ConversationId}, ClientMsgId = {ClientMsgId} }}";
}

/// <summary>A validated <c>DeleteMessage</c>.</summary>
public sealed record DeleteCommand(Guid ActorId, Guid ConversationId, Guid MessageId);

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
}

/// <summary>Result of <see cref="IChatCommands.SendAsync"/>.</summary>
/// <param name="Status">The reply kind.</param>
/// <param name="MessageId">On <see cref="ChatCommandStatus.Ok"/>: the message id (the original one for a duplicate).</param>
/// <param name="Seq">On Ok: the message seq (the original one for a duplicate).</param>
/// <param name="CreatedAt">On Ok: the stored creation time.</param>
/// <param name="Duplicate">On Ok: the send was a retry of a stored message (re-broadcast when the sender is still a member).</param>
/// <param name="RetryAfter">On <see cref="ChatCommandStatus.RateLimited"/>: when a retry can succeed.</param>
public sealed record SendOutcome(
    ChatCommandStatus Status,
    Guid MessageId = default,
    long Seq = 0,
    DateTime CreatedAt = default,
    bool Duplicate = false,
    TimeSpan RetryAfter = default);

/// <summary>Result of <see cref="IChatCommands.DeleteAsync"/>.</summary>
/// <param name="Status">The reply kind.</param>
/// <param name="MessageId">On Ok: the deleted message.</param>
/// <param name="Rev">On Ok: the deletion's rev (the existing one when it was already deleted).</param>
/// <param name="DeletionDisabled">On Forbidden: K5 answered no (message "Deleting messages is not enabled.").</param>
/// <param name="RetryAfter">On RateLimited.</param>
public sealed record DeleteOutcome(
    ChatCommandStatus Status,
    Guid MessageId = default,
    long Rev = 0,
    bool DeletionDisabled = false,
    TimeSpan RetryAfter = default);

/// <summary>Result of <see cref="IChatCommands.MarkReadAsync"/>.</summary>
/// <param name="Status"><see cref="ChatCommandStatus.Ok"/> or <see cref="ChatCommandStatus.NotFound"/>.</param>
/// <param name="LastReadSeq">On Ok: the cursor after the request.</param>
/// <param name="Advanced">On Ok: the cursor moved (then a <see cref="ReadAdvancedEvent"/> was published).</param>
public sealed record MarkReadOutcome(ChatCommandStatus Status, long LastReadSeq = 0, bool Advanced = false);
