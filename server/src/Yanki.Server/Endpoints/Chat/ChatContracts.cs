using System.Text.Json;
using System.Text.Json.Serialization;
using Yanki.Core.Domain;

namespace Yanki.Server.Endpoints.Chat;

// The wire shapes of the M2 HTTP API (docs/protocol.md "HTTP API (M2)", normative). Frozen by
// m2-contracts-seams together with the OpenAPI document: field names, types, optionality and the
// int64-as-string rule change only through the lead. Ids are canonical lower-case UUIDs, times RFC 3339
// UTC, every int64 a JSON string ("42") that readers also accept as a number.

/// <summary>
/// A message in its current state: the proto3 JSON of <c>yanki.v1.ChatMessage</c>, the same object as on
/// the WebSocket. Empty fields are omitted (<c>rev</c> 0, no body or metadata, not deleted).
/// </summary>
/// <param name="Id">Message id.</param>
/// <param name="ConversationId">Conversation.</param>
/// <param name="Seq">Gapless per-conversation sequence.</param>
/// <param name="SenderId">Author.</param>
/// <param name="ClientMsgId">The sender's idempotency key.</param>
/// <param name="CreatedAt">Creation time.</param>
/// <param name="Rev">Rev of the latest change; omitted when 0.</param>
/// <param name="Body">Text; omitted once deleted.</param>
/// <param name="Metadata">JSON object text; omitted when none or once deleted.</param>
/// <param name="DeletedAt">Deletion time; omitted unless deleted.</param>
public sealed record ChatMessageDto(
    Guid Id,
    Guid ConversationId,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Seq,
    Guid SenderId,
    Guid ClientMsgId,
    DateTimeOffset CreatedAt,
    [property: JsonNumberHandling(ChatJson.LongAsString), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Rev = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Body = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Metadata = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null)
{
    /// <summary>Never the body or the metadata.</summary>
    public override string ToString() => $"ChatMessageDto {{ Id = {Id}, Seq = {Seq}, Rev = {Rev} }}";
}

/// <summary>One conversation as the caller sees it: a row of <c>GET /api/v1/sync</c>.</summary>
/// <param name="Id">Conversation id.</param>
/// <param name="Type"><c>dm</c>, <c>group</c> or <c>channel</c>.</param>
/// <param name="LastSeq">Highest message seq.</param>
/// <param name="LastRev">Highest change rev.</param>
/// <param name="LastReadSeq">The caller's read cursor; unread = <c>lastSeq − lastReadSeq</c>.</param>
/// <param name="VisibleFromSeq">The caller's visibility frontier: no seq below it is ever visible to them (owner decision pending: K7).</param>
/// <param name="MembersRev">Version of the member set.</param>
/// <param name="Role"><c>member</c>, <c>admin</c> or <c>owner</c>.</param>
/// <param name="Title">Group or channel title; omitted for a DM or an untitled group.</param>
/// <param name="DmPeerId">For a DM, the other member; omitted otherwise.</param>
/// <param name="LastMessageAt">Time of the newest message; omitted when there is none.</param>
public sealed record SyncConversationDto(
    Guid Id,
    [property: JsonConverter(typeof(ChatEnumConverter<ConversationType>))] ConversationType Type,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long LastSeq,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long LastRev,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long LastReadSeq,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long VisibleFromSeq,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long MembersRev,
    [property: JsonConverter(typeof(ChatEnumConverter<ConversationRole>))] ConversationRole Role,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DmPeerId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastMessageAt = null)
{
    /// <summary>Never the title.</summary>
    public override string ToString() => $"SyncConversationDto {{ Id = {Id}, Type = {Type}, LastSeq = {LastSeq} }}";
}

/// <summary>Response of <c>GET /api/v1/sync</c>: every current membership of the caller, unpaged.</summary>
/// <param name="Conversations">Order undefined; a conversation not listed is not the caller's.</param>
/// <param name="ServerTime">Server clock.</param>
public sealed record SyncResponse(IReadOnlyList<SyncConversationDto> Conversations, DateTimeOffset ServerTime);

/// <summary>Response of <c>GET /api/v1/conversations/{id}/messages</c>: a page with its authoritative range.</summary>
/// <param name="Messages">Seq ascending.</param>
/// <param name="RangeFrom">Every visible message with <c>rangeFrom ≤ seq ≤ rangeTo</c> is in <c>messages</c>.</param>
/// <param name="RangeTo">Upper end of the range; <c>rangeFrom &gt; rangeTo</c> is an empty range.</param>
/// <param name="HasMore">More messages beyond the page in the reading direction.</param>
public sealed record MessagePageResponse(
    IReadOnlyList<ChatMessageDto> Messages,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeFrom,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeTo,
    bool HasMore);

/// <summary>Response of <c>GET /api/v1/conversations/{id}/changes</c>: changed messages with the authoritative rev range.</summary>
/// <param name="Changes">Current state, rev ascending; a message that changed twice appears once.</param>
/// <param name="RangeFromRev"><c>sinceRev + 1</c>.</param>
/// <param name="RangeToRev">Last returned rev when <c>hasMore</c>, else <c>lastRev</c>.</param>
/// <param name="HasMore">More changes above <c>rangeToRev</c>.</param>
public sealed record ChangesPageResponse(
    IReadOnlyList<ChatMessageDto> Changes,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeFromRev,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeToRev,
    bool HasMore);

/// <summary>One member.</summary>
/// <param name="UserId">The member.</param>
/// <param name="Role"><c>member</c>, <c>admin</c> or <c>owner</c>.</param>
public sealed record MemberDto(Guid UserId, [property: JsonConverter(typeof(ChatEnumConverter<ConversationRole>))] ConversationRole Role);

/// <summary>Response of <c>GET /api/v1/conversations/{id}/members</c>: the list and its version, from one statement.</summary>
/// <param name="MembersRev">Version of the list.</param>
/// <param name="Members">Order undefined.</param>
public sealed record MembersResponse([property: JsonNumberHandling(ChatJson.LongAsString)] long MembersRev, IReadOnlyList<MemberDto> Members);

/// <summary>Response of the DM and group creation endpoints (<c>201</c> created, <c>200</c> existing).</summary>
/// <param name="Conversation">The caller's sync row of the conversation.</param>
public sealed record ConversationResponse(SyncConversationDto Conversation);

/// <summary>Body of <c>POST /api/v1/conversations/dm</c>.</summary>
/// <param name="UserId">The other user.</param>
public sealed record CreateDmRequest(Guid UserId);

/// <summary>Body of <c>POST /api/v1/conversations/group</c>.</summary>
/// <param name="RequestId">Client-chosen idempotency key (UUID, UUIDv7 recommended), the same on every retry.</param>
/// <param name="MemberUserIds">Initial members besides the creator; duplicates count once.</param>
/// <param name="Title">Optional, non-empty, at most 200 code points.</param>
public sealed record CreateGroupRequest(
    Guid RequestId,
    IReadOnlyList<Guid> MemberUserIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null);

/// <summary>Body of <c>POST /api/v1/conversations/{id}/members</c>.</summary>
/// <param name="UserIds">Users to add; current members are ignored.</param>
/// <param name="IncludeHistory">Whether the added users see earlier messages (owner decision pending: K7). Default false.</param>
public sealed record AddMembersRequest(IReadOnlyList<Guid> UserIds, bool IncludeHistory = false);

/// <summary>Response of <c>POST /api/v1/conversations/{id}/members</c>.</summary>
/// <param name="MembersRev">Version after the request (unchanged when nobody was added).</param>
/// <param name="Added">Users that became members.</param>
public sealed record AddMembersResponse([property: JsonNumberHandling(ChatJson.LongAsString)] long MembersRev, IReadOnlyList<Guid> Added);

/// <summary>Response of <c>DELETE /api/v1/conversations/{id}/members/{userId}</c>.</summary>
/// <param name="MembersRev">Version after the request.</param>
public sealed record RemoveMemberResponse([property: JsonNumberHandling(ChatJson.LongAsString)] long MembersRev);

/// <summary>JSON conventions of the chat API.</summary>
public static class ChatJson
{
    /// <summary>int64 on the wire: written as a string, read from a string or a number (docs/protocol.md "Kimlikler ve sayılar").</summary>
    public const JsonNumberHandling LongAsString = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString;
}

/// <summary>Enum values as lower-case strings (<c>dm</c>, <c>owner</c>); integers are refused.</summary>
/// <typeparam name="TEnum">The enum.</typeparam>
public sealed class ChatEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false)
    where TEnum : struct, Enum;
