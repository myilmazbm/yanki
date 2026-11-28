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
/// <param name="Metadata">JSON object text, or null when none or once deleted.</param>
/// <param name="CreatedAt">Stored creation time (UTC, the writing node's clock); advisory only, order is <paramref name="Seq"/>.</param>
/// <param name="DeletedAt">Set once deleted (K5).</param>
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
    DateTime? DeletedAt)
{
    /// <summary>True once the message is deleted.</summary>
    public bool IsDeleted => DeletedAt is not null;

    /// <summary>Ids and counters only; never the body or the metadata.</summary>
    public override string ToString() =>
        $"ChatMessageRecord {{ Id = {Id}, ConversationId = {ConversationId}, Seq = {Seq}, Rev = {Rev}, Deleted = {IsDeleted} }}";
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
    DateTime? LastMessageAt)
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
