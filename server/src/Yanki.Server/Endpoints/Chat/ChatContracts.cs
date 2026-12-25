using System.Text.Json;
using System.Text.Json.Serialization;
using Yanki.Core.Domain;

namespace Yanki.Server.Endpoints.Chat;

// The wire shapes of the M2 HTTP API (docs/protocol.md "HTTP API (M2)", normative). Frozen by
// m2-contracts-seams together with the OpenAPI document: field names, types, optionality and the
// int64-as-string rule change only through the lead. Ids are canonical lower-case UUIDs, times the proto3
// JSON of a Timestamp (ChatTimestampConverter: UTC, "Z", 0/3/6/9 fractional digits, the same text as on the
// WebSocket), every int64 a JSON string ("42") that readers also accept as a number.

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
/// <param name="ParentId">M3 (T1): the thread root of a reply; omitted on a root.</param>
/// <param name="Kind">M3 (T6): omitted for a text message (the only kind M3 produces).</param>
/// <param name="EditedAt">M3 (T2): time of the latest edit; omitted when never edited and once deleted.</param>
/// <param name="Mentions">M3 (T4): the typed mention list; omitted when it mentions nobody and once deleted.</param>
/// <param name="Reactions">M3 (T3): the bounded reaction summary; omitted when empty (no reaction, deleted).</param>
/// <param name="Thread">M3 (T1, P8): the root's thread summary; <c>{}</c> on a root without replies read from SQL; omitted on a reply and when not carried.</param>
/// <param name="DeletedByModerator">M3 (K5): deleted by someone other than the sender; omitted when false.</param>
/// <param name="Attachments">M4 (T10): the files of a file message, in send order; omitted when none and once deleted.</param>
/// <param name="Call">M5 (T10): the card of a call message (<c>MESSAGE_KIND_CALL</c>); omitted on other messages and once deleted.</param>
/// <remarks>
/// The M3 fields are absent when empty (a proto3 default), so a message with M2 data has exactly its M2 bytes
/// (<c>ChatMessageParityTests</c> pins the field names against the proto message).
/// </remarks>
public sealed record ChatMessageDto(
    Guid Id,
    Guid ConversationId,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Seq,
    Guid SenderId,
    Guid ClientMsgId,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset CreatedAt,
    [property: JsonNumberHandling(ChatJson.LongAsString), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long Rev = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Body = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Metadata = null,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ParentId = null,
    [property: JsonConverter(typeof(ChatMessageKindConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ChatMessageKind Kind = ChatMessageKind.Text,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EditedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MentionsDto? Mentions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ReactionGroupDto>? Reactions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ThreadSummaryDto? Thread = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DeletedByModerator = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Files.AttachmentDto>? Attachments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Calls.CallCardDto? Call = null)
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
/// <param name="VisibleFromSeq">The caller's visibility frontier: no seq below it is ever visible to them (K7).</param>
/// <param name="MembersRev">Version of the member set.</param>
/// <param name="Role"><c>member</c>, <c>admin</c> or <c>owner</c>.</param>
/// <param name="Title">Group or channel title; omitted for a DM or an untitled group.</param>
/// <param name="DmPeerId">For a DM, the other member; omitted otherwise.</param>
/// <param name="LastMessageAt">Time of the newest message; omitted when there is none.</param>
/// <param name="TeamId">M3 (T6): the channel's team; omitted when not a team channel.</param>
/// <param name="Visibility">M3: <c>public</c> or <c>private</c>; team channels only.</param>
/// <param name="General">M3 (K4 b): the team's General channel (it has no <c>title</c>); omitted when false.</param>
/// <param name="Topic">M3: the channel topic; omitted when none.</param>
/// <param name="Archived">M3: archived (no write is accepted); omitted when false.</param>
/// <param name="MentionCount">M3 (T4): the caller's mention counter (a JSON number); omitted when 0.</param>
/// <param name="LastEveryoneSeq">M3 (T4, K6): seq of the latest mention of everyone; omitted when there was none.</param>
/// <param name="Muted">M3: the caller muted the conversation; omitted when false.</param>
/// <param name="NotifyLevel">M3: <c>all</c>, <c>mentions</c> or <c>none</c>; omitted when <c>all</c>.</param>
/// <param name="JoinedAt">
/// M4 (T16): when the caller's current membership began (the server's clock, <c>conversation_members.joined_at</c>);
/// omitted until m4-contract-list writes it, and by a node of a level below 4.
/// </param>
/// <remarks>The M3 fields are absent at their "Yoksa" value (docs/protocol.md "HTTP API (M3)"), so an M2 row has its M2 bytes.</remarks>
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
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastMessageAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? TeamId = null,
    [property: JsonConverter(typeof(ChatEnumConverter<ChannelVisibility>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChannelVisibility? Visibility = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool General = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Archived = false,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int MentionCount = 0,
    [property: JsonNumberHandling(ChatJson.LongAsString), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? LastEveryoneSeq = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Muted = false,
    [property: JsonConverter(typeof(ChatEnumConverter<NotifyLevel>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] NotifyLevel NotifyLevel = NotifyLevel.All,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? JoinedAt = null)
{
    /// <summary>Never the title.</summary>
    public override string ToString() => $"SyncConversationDto {{ Id = {Id}, Type = {Type}, LastSeq = {LastSeq} }}";
}

/// <summary>Response of <c>GET /api/v1/sync</c>: every current membership of the caller, unpaged.</summary>
/// <param name="Conversations">Order undefined; a conversation not listed is not the caller's.</param>
/// <param name="ServerTime">Server clock.</param>
/// <param name="Lineage">
/// The line of history the node serves (opaque, at most 64 characters): another value than the last one means that the
/// store went back or was replaced, and the client drops the conversations it holds. Omitted while the node does not know it.
/// </param>
public sealed record SyncResponse(
    IReadOnlyList<SyncConversationDto> Conversations,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset ServerTime,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lineage = null);

/// <summary>Response of <c>GET /api/v1/conversations/{id}/messages</c>: a page with its authoritative range.</summary>
/// <param name="Messages">Seq ascending.</param>
/// <param name="RangeFrom">Every visible message with <c>rangeFrom ≤ seq ≤ rangeTo</c> is in <c>messages</c>.</param>
/// <param name="RangeTo">Upper end of the range; <c>rangeFrom &gt; rangeTo</c> is an empty range.</param>
/// <param name="HasMore">More messages beyond the page in the reading direction.</param>
/// <param name="MyReactions">
/// M3 (T3, docs/protocol.md "<c>myReactions</c> zarfı"): for every message of the page whose reaction summary has an
/// incomplete entry, the caller's complete emoji set on it, keyed by message id. Omitted while the reader returns null
/// (the M2 bytes); written, <c>{}</c> when no key applies, when it returns a map. The reader returns a map from the commit
/// that fills it, independent of the announced feature level (docs/m3-plan.md P19 a); m3-message-data re-pins the byte
/// test in that commit and m3-integration adds the byte check over seeded M2 data.
/// </param>
public sealed record MessagePageResponse(
    IReadOnlyList<ChatMessageDto> Messages,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeFrom,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeTo,
    bool HasMore,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<Guid, IReadOnlyList<string>>? MyReactions = null);

/// <summary>Response of <c>GET /api/v1/conversations/{id}/changes</c>: changed messages with the authoritative rev range.</summary>
/// <param name="Changes">Current state, rev ascending; a message that changed twice appears once.</param>
/// <param name="RangeFromRev"><c>sinceRev + 1</c>.</param>
/// <param name="RangeToRev">Last returned rev when <c>hasMore</c>, else <c>lastRev</c>.</param>
/// <param name="HasMore">More changes above <c>rangeToRev</c>.</param>
/// <param name="MyReactions">M3: as <see cref="MessagePageResponse.MyReactions"/>.</param>
public sealed record ChangesPageResponse(
    IReadOnlyList<ChatMessageDto> Changes,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeFromRev,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeToRev,
    bool HasMore,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<Guid, IReadOnlyList<string>>? MyReactions = null);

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
/// <param name="IncludeHistory">Whether the added users see earlier messages, at most those the adder can read (K7). Default false.</param>
public sealed record AddMembersRequest(IReadOnlyList<Guid> UserIds, bool IncludeHistory = false);

/// <summary>Response of <c>POST /api/v1/conversations/{id}/members</c>.</summary>
/// <param name="MembersRev">Version after the request (unchanged when nobody was added).</param>
/// <param name="Added">Users that became members.</param>
public sealed record AddMembersResponse([property: JsonNumberHandling(ChatJson.LongAsString)] long MembersRev, IReadOnlyList<Guid> Added);

/// <summary>Response of <c>DELETE /api/v1/conversations/{id}/members/{userId}</c>.</summary>
/// <param name="MembersRev">Version after the request.</param>
public sealed record RemoveMemberResponse([property: JsonNumberHandling(ChatJson.LongAsString)] long MembersRev);

/// <summary>M3 (T4): the typed mention list (<c>yanki.v1.Mentions</c>).</summary>
/// <param name="UserIds">Mentioned users as the sender listed them; omitted when empty.</param>
/// <param name="Everyone">Mention of every member (K6); omitted when false.</param>
public sealed record MentionsDto(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? UserIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Everyone = false);

/// <summary>M3 (T3, P7): one emoji of the reaction summary (<c>yanki.v1.ReactionGroup</c>).</summary>
/// <param name="Emoji">One fully-qualified standard emoji (K8).</param>
/// <param name="Count">Users who reacted with it (a JSON number).</param>
/// <param name="UserIds">At most 5 of them in the order they reacted; complete exactly when its length equals <c>count</c>; omitted when empty.</param>
public sealed record ReactionGroupDto(
    string Emoji,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Count,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? UserIds = null);

/// <summary>M3 (T1): a root's thread summary (<c>yanki.v1.ThreadSummary</c>); <c>{}</c> = no replies.</summary>
/// <param name="ReplyCount">Replies, deleted ones included (a JSON number); omitted when 0.</param>
/// <param name="LastReplySeq">The highest reply seq, the merge key; omitted when 0.</param>
/// <param name="LastReplyAt">That reply's creation time; omitted when there is no reply.</param>
public sealed record ThreadSummaryDto(
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ReplyCount = 0,
    [property: JsonNumberHandling(ChatJson.LongAsString), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long LastReplySeq = 0,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastReplyAt = null);

/// <summary>M3 (T6): <c>yanki.v1.MessageKind</c>, written with its proto3 JSON names; the text message is omitted.</summary>
public enum ChatMessageKind
{
    /// <summary>A text message (<c>MESSAGE_KIND_UNSPECIFIED</c>, never written).</summary>
    [JsonStringEnumMemberName("MESSAGE_KIND_UNSPECIFIED")]
    Text = 0,

    /// <summary>A system message (not produced in M3).</summary>
    [JsonStringEnumMemberName("MESSAGE_KIND_SYSTEM")]
    System = 1,

    /// <summary>A file message (M4).</summary>
    [JsonStringEnumMemberName("MESSAGE_KIND_FILE")]
    File = 2,

    /// <summary>A call summary (M5).</summary>
    [JsonStringEnumMemberName("MESSAGE_KIND_CALL")]
    Call = 3,
}

/// <summary>The proto3 JSON names of <see cref="ChatMessageKind"/>; integers are refused.</summary>
public sealed class ChatMessageKindConverter() : JsonStringEnumConverter<ChatMessageKind>(namingPolicy: null, allowIntegerValues: false);

/// <summary>M3 (T1): response of <c>GET /api/v1/conversations/{id}/threads/{rootId}</c>.</summary>
/// <param name="Replies">Visible replies of the root, seq ascending.</param>
/// <param name="RangeFrom">Authoritative for this root's replies only, as the history page's range.</param>
/// <param name="RangeTo">Upper end.</param>
/// <param name="HasMore">More replies beyond the page in the reading direction.</param>
/// <param name="MyReactions">As <see cref="MessagePageResponse.MyReactions"/>, always written (<c>{}</c> when no key applies).</param>
/// <param name="Root">The root with its summary when visible to the caller; omitted otherwise (the client shows a placeholder).</param>
public sealed record ThreadPageResponse(
    IReadOnlyList<ChatMessageDto> Replies,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeFrom,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long RangeTo,
    bool HasMore,
    IReadOnlyDictionary<Guid, IReadOnlyList<string>> MyReactions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatMessageDto? Root = null);

/// <summary>M3 (T3): response of <c>GET /api/v1/conversations/{id}/messages/{messageId}/reactions</c>.</summary>
/// <param name="Emoji">The emoji asked for.</param>
/// <param name="UserIds">Users who reacted with it, a page in reaction order (empty for a deleted message).</param>
/// <param name="NextCursor">The next page's cursor; omitted on the last page.</param>
public sealed record ReactionUsersResponse(
    string Emoji,
    IReadOnlyList<Guid> UserIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>M3 (T12): response of <c>GET /api/v1/conversations/{id}/audit</c>.</summary>
/// <param name="FromSeq">The asked lower end.</param>
/// <param name="ToSeq"><c>min(toSeq, lastSeq)</c>.</param>
/// <param name="LastRev">The conversation's <c>lastRev</c> (<c>"0"</c> when nothing changed).</param>
/// <param name="Count">Visible messages in the range (a JSON number).</param>
/// <param name="Digest">64 lower-case hex digits (<c>LossAuditDigest</c>).</param>
public sealed record AuditDigestResponse(
    [property: JsonNumberHandling(ChatJson.LongAsString)] long FromSeq,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long ToSeq,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long LastRev,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Count,
    string Digest);

/// <summary>M3: the empty object some writes answer with (<c>200 {}</c>).</summary>
public sealed record EmptyResponse;

/// <summary>JSON conventions of the chat API.</summary>
public static class ChatJson
{
    /// <summary>int64 on the wire: written as a string, read from a string or a number (docs/protocol.md "Kimlikler ve sayılar").</summary>
    public const JsonNumberHandling LongAsString = JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString;
}

/// <summary>
/// The chat problem body as documented in the OpenAPI document (docs/protocol.md "Hata eşlemesi"). The
/// handlers write it through <see cref="ChatProblems"/>; this record only gives generated clients the
/// shape of the field they branch on.
/// </summary>
/// <param name="Title">Fixed English text, diagnostics only.</param>
/// <param name="Status">HTTP status.</param>
/// <param name="Code">What the client branches on.</param>
/// <param name="RetryAfterMs">On 429 only: when a retry can succeed, in milliseconds (a JSON number).</param>
public sealed record ChatProblem(
    string Title,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Status,
    [property: JsonConverter(typeof(ChatProblemCodeConverter))] ChatProblemCode Code,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long RetryAfterMs = 0);

/// <summary>The <c>code</c> of a chat problem; on the wire the snake_case names of <see cref="ChatProblems.Codes"/>.</summary>
public enum ChatProblemCode
{
    /// <summary>401: no session, or it ended.</summary>
    Unauthenticated,

    /// <summary>400: malformed request.</summary>
    BadRequest,

    /// <summary>403: a member without the right.</summary>
    Forbidden,

    /// <summary>404: no such conversation or not a member, no such visible message, no such user.</summary>
    NotFound,

    /// <summary>409: conflict.</summary>
    Conflict,

    /// <summary>422: a static limit.</summary>
    LimitExceeded,

    /// <summary>429: a rate budget; see <c>retryAfterMs</c>.</summary>
    RateLimited,

    /// <summary>503: a transient backend problem or a drain.</summary>
    Unavailable,

    /// <summary>500: unexpected error.</summary>
    Internal,

    /// <summary>M4 (K7), 422: the upload's name has an extension the file policy blocks.</summary>
    FileTypeBlocked,

    /// <summary>M4 (T8), 422: a part's bytes do not match its <c>Content-Digest</c>; send the part again.</summary>
    PartDigestMismatch,

    /// <summary>M4 (T8), 409: a complete before every part was recorded; read the upload and send the missing parts.</summary>
    PartsMissing,

    /// <summary>M4 (T8), 410: the upload ended (24 h after the open, 7 days after the completion while unbound); add the file again.</summary>
    UploadExpired,

    /// <summary>M4 (T11, K5), 409: the file's state does not allow a download now (scanning, harmful, could not be scanned, not scanned and not allowed).</summary>
    FileUnavailable,
}

/// <summary>Problem codes as snake_case strings (<c>not_found</c>); integers are refused.</summary>
public sealed class ChatProblemCodeConverter() : JsonStringEnumConverter<ChatProblemCode>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false);

/// <summary>
/// A chat API time as the proto3 JSON of <c>google.protobuf.Timestamp</c>, the same text as on the
/// WebSocket: UTC with <c>Z</c> and 0, 3, 6 or 9 fractional digits (<c>2026-11-28T09:00:00.123Z</c>).
/// Reads any RFC 3339 form with <c>Z</c> or an explicit offset; a time without either is refused (body
/// binding answers <c>400 bad_request</c>), never read as local time.
/// </summary>
public sealed class ChatTimestampConverter : JsonConverter<DateTimeOffset>
{
    /// <inheritdoc />
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !TryParse(reader.GetString(), out DateTimeOffset value))
        {
            throw new JsonException("Expected an RFC 3339 time string with Z or an offset.");
        }

        return value;
    }

    /// <summary>
    /// Parses a time that names its offset (<c>Z</c> or <c>±hh:mm</c>). A string without one is refused
    /// rather than read as local time (lead decision N2).
    /// </summary>
    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;

        // RoundtripKind leaves the kind Unspecified exactly when the text carries neither Z nor an offset.
        if (string.IsNullOrEmpty(text)
            || !DateTime.TryParse(text, invariant, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsed)
            || parsed.Kind == DateTimeKind.Unspecified)
        {
            return false;
        }

        return DateTimeOffset.TryParse(text, invariant, System.Globalization.DateTimeStyles.None, out value);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(Format(value));
    }

    /// <summary>The Timestamp JSON text of <paramref name="value"/>.</summary>
    public static string Format(DateTimeOffset value)
    {
        DateTime utc = value.UtcDateTime;
        string seconds = utc.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss", System.Globalization.CultureInfo.InvariantCulture);
        long nanos = utc.Ticks % TimeSpan.TicksPerSecond * 100;
        string fraction = nanos switch
        {
            0 => string.Empty,
            _ when nanos % 1_000_000 == 0 => "." + (nanos / 1_000_000).ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
            _ when nanos % 1_000 == 0 => "." + (nanos / 1_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture),
            _ => "." + nanos.ToString("D9", System.Globalization.CultureInfo.InvariantCulture),
        };
        return seconds + fraction + "Z";
    }
}

/// <summary>Enum values as lower-case strings (<c>dm</c>, <c>owner</c>); integers are refused.</summary>
/// <typeparam name="TEnum">The enum.</typeparam>
public sealed class ChatEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false)
    where TEnum : struct, Enum;
