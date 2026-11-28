using Yanki.Core.Conversations;

namespace Yanki.Core.Data;

/// <summary>
/// The message write hot path of M2 (plan T4, T13; docs/protocol.md "Gönderim", "Silme"). Implemented by
/// m2-data; singleton, thread-safe, callable without a DI scope. Supersedes the M0 <see cref="IMessageAppender"/>.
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
    /// Deletes the caller's own message (owner decision pending: K5): assigns the next per-conversation
    /// <c>rev</c> under the conversation row lock, clears body and metadata, sets <c>deleted_at</c>; the row
    /// stays. One round trip; the checks run in the protocol order and stop at the first failure.
    /// </summary>
    Task<DeleteResult> DeleteAsync(Guid conversationId, Guid messageId, Guid actorId, CancellationToken cancellationToken);
}

/// <summary>What <see cref="IChatMessageWriter.AppendAsync"/> persists (the kind is <c>text</c> in M2).</summary>
/// <param name="ConversationId">Target conversation.</param>
/// <param name="SenderId">Author.</param>
/// <param name="ClientMsgId">Idempotency key, unique per sender across all conversations.</param>
/// <param name="Body">Non-empty, at most <c>ChatOptions.MaxBodyLength</c> UTF-16 units (validated by the caller).</param>
/// <param name="Metadata">JSON object text or null (validated by the caller).</param>
public sealed record ChatAppendRequest(Guid ConversationId, Guid SenderId, Guid ClientMsgId, string Body, string? Metadata)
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
}

/// <summary>Result of an append or of its classification.</summary>
/// <param name="Status">The outcome kind.</param>
/// <param name="Message">See <see cref="AppendStatus"/>; null for Conflict, NotMember and WouldAppend.</param>
/// <param name="MembersRev">See <see cref="AppendStatus"/>; 0 when not reported.</param>
/// <param name="SenderIsMember">See <see cref="AppendStatus"/>.</param>
public sealed record AppendResult(AppendStatus Status, ChatMessageRecord? Message, long MembersRev, bool SenderIsMember);

/// <summary>Outcome kind of <see cref="IChatMessageWriter.DeleteAsync"/>, in the order the checks run.</summary>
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
}

/// <summary>Result of a delete.</summary>
/// <param name="Status">The outcome kind.</param>
/// <param name="Message">Current state for Deleted and AlreadyDeleted; null otherwise.</param>
/// <param name="MembersRev">For Deleted; 0 otherwise.</param>
public sealed record DeleteResult(DeleteStatus Status, ChatMessageRecord? Message, long MembersRev);
