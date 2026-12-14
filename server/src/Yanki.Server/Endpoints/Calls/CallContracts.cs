using System.Text.Json.Serialization;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Calls;

// The wire shapes of the M5 call and meeting routes (docs/protocol.md "M5: aramalar, toplantılar, push", normative).
// Frozen by m5-contracts together with the OpenAPI document: field names, types, optionality and the int64-as-string rule
// change only through the lead. Ids are canonical lower-case UUIDs, times the proto3 JSON of a Timestamp, every int64 a
// JSON string. The sets that the proto also carries (kind, state, outcome, participant state) are written with their
// proto3 JSON names, so a client holds one spelling for the hint, the card and the reads (CallContractParityTests);
// the HTTP-only sets (role, start mode) are lower-case words like the conversation's type and role.

/// <summary>
/// M5 (T3, T9, T11): a call or a meeting as the caller may see it. Empty fields are omitted. The participant list is
/// carried only by <c>GET /api/v1/calls/{id}</c>; the list read is cheap on purpose (it runs after every Welcome).
/// </summary>
/// <param name="Id">The call's id; also the LiveKit room's name (canonical text).</param>
/// <param name="Kind">Direct, group or meeting.</param>
/// <param name="State">Ringing, active or ended.</param>
/// <param name="Version">Raised by every transition of the call or of one of its participants (an int64 string); a client keeps the highest.</param>
/// <param name="StartedBy">The caller, or the meeting's creator (its first host).</param>
/// <param name="StartedAt">When the call was started.</param>
/// <param name="ConversationId">The conversation; omitted for a meeting opened by a link.</param>
/// <param name="Outcome">Written once when the call ends; omitted while it lives.</param>
/// <param name="AnsweredAt">When it became active (a meeting: when it started); omitted while it rings and when it never became active.</param>
/// <param name="EndedAt">When it ended; omitted while it lives.</param>
/// <param name="RingDeadline">While a participant row rings (a ringing call, or an active group call whose other members still ring): the instant the ring ends, set by the server (remaining = this − <c>serverTime</c> of the same answer); omitted otherwise.</param>
/// <param name="Webinar">A meeting in webinar mode (T9: only hosts and cohosts publish); fixed at creation; omitted when false.</param>
/// <param name="Title">A link meeting's optional title; omitted when none.</param>
/// <param name="Secret">A link meeting's secret (base64url, 43 characters): only to a person with a participant row in it that is not removed (P4); omitted otherwise.</param>
/// <param name="Seat">The caller's own place in the call; omitted when the caller has no participant row.</param>
/// <param name="Participants">Only in <c>GET /api/v1/calls/{id}</c>: every participant row; never another person's seat request.</param>
public sealed record CallDto(
    Guid Id,
    [property: JsonConverter(typeof(CallKindConverter))] CallKindDto Kind,
    [property: JsonConverter(typeof(CallStateConverter))] CallStateDto State,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Version,
    Guid StartedBy,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset StartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId = null,
    [property: JsonConverter(typeof(CallOutcomeConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] CallOutcomeDto Outcome = CallOutcomeDto.None,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AnsweredAt = null,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndedAt = null,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RingDeadline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Webinar = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Secret = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallSeatDto? Seat = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CallParticipantDto>? Participants = null)
{
    /// <summary>Ids and states only; never the title or the secret.</summary>
    public override string ToString() => $"CallDto {{ Id = {Id}, Kind = {Kind}, State = {State}, Version = {Version} }}";
}

/// <summary>M5 (T5, P2): the caller's own place in a call. Only ever in an answer to that person.</summary>
/// <param name="State">The caller's participant state.</param>
/// <param name="Role">The caller's role.</param>
/// <param name="RequestId">The client-made request id that holds the caller's seat; omitted when no request holds it (rung, declined, left…). A device whose own request it is not shows "continued on another device".</param>
public sealed record CallSeatDto(
    [property: JsonConverter(typeof(CallParticipantStateConverter))] CallParticipantStateDto State,
    [property: JsonConverter(typeof(ChatEnumConverter<CallRoleDto>))] CallRoleDto Role,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RequestId = null);

/// <summary>M5 (T5, T9): one participant row as anybody who may read the call sees it.</summary>
/// <param name="UserId">The person.</param>
/// <param name="State">Their participant state (<c>…_REMOVED</c>: kept out by a host).</param>
/// <param name="Role">Their role.</param>
public sealed record CallParticipantDto(
    Guid UserId,
    [property: JsonConverter(typeof(CallParticipantStateConverter))] CallParticipantStateDto State,
    [property: JsonConverter(typeof(ChatEnumConverter<CallRoleDto>))] CallRoleDto Role);

/// <summary>
/// M5 (T5, T6, T7): what a client connects to the call's room with: used at once. A new pair comes from
/// <c>POST /api/v1/calls/{id}/locate</c> with the request id that holds the seat.
/// </summary>
/// <param name="Url">The signalling address on this node's own origin (<c>wss://…</c>); opaque to the client (its shape is the proxy's).</param>
/// <param name="Token">The media token for the seat, valid for a short time; never logged, never stored by the client beyond the connection.</param>
public sealed record CallMediaDto(string Url, string Token)
{
    /// <summary>Never the address's path or the token.</summary>
    public override string ToString() => "CallMediaDto { }";
}

/// <summary>The answer of a call write and of <c>GET /api/v1/calls/{id}</c>.</summary>
/// <param name="Call">The call as it stands after the request.</param>
/// <param name="ServerTime">The server's clock when the answer was made (a ring's remaining time is <c>ringDeadline − serverTime</c>).</param>
public sealed record CallResponse(
    CallDto Call,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset ServerTime);

/// <summary>The answer of a request that hands out a seat's media pair (start, meeting creation, accept, join, locate).</summary>
/// <param name="Call">The call as it stands after the request, with the caller's <c>seat</c>.</param>
/// <param name="Media">Where and with what the client connects; used at once.</param>
/// <param name="ServerTime">The server's clock when the answer was made.</param>
public sealed record CallJoinResponse(
    CallDto Call,
    CallMediaDto Media,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset ServerTime);

/// <summary>M5 (T1, T11): the answer of <c>GET /api/v1/calls</c>.</summary>
/// <param name="Calls">The caller's ringing and live calls, and the live calls of every conversation the caller is a member of; each at most once, without participants.</param>
/// <param name="ServerTime">The server's clock when the list was read.</param>
public sealed record CallListResponse(
    IReadOnlyList<CallDto> Calls,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset ServerTime);

/// <summary>M5 (T3, K8, P3): body of <c>POST /api/v1/conversations/{id}/calls</c>.</summary>
/// <param name="RequestId">Client-made UUID, the same on every retry; it also holds the starter's seat.</param>
/// <param name="Mode"><c>ring</c> (1:1 and small groups) or <c>meeting</c>.</param>
/// <param name="Webinar">Only with <c>meeting</c>: a webinar (fixed for the meeting's life).</param>
public sealed record StartCallRequest(
    Guid RequestId,
    [property: JsonConverter(typeof(ChatEnumConverter<CallStartMode>))] CallStartMode Mode,
    bool? Webinar = null);

/// <summary>M5 (T9, K9, P4): body of <c>POST /api/v1/meetings</c> (a meeting opened by a link, bound to no conversation).</summary>
/// <param name="RequestId">Client-made UUID, the same on every retry; it also holds the creator's seat.</param>
/// <param name="Title">Optional; bounded like a group's title (<c>Yanki:Chat:MaxGroupTitleLength</c>).</param>
/// <param name="Webinar">A webinar (fixed for the meeting's life).</param>
public sealed record CreateMeetingRequest(Guid RequestId, string? Title = null, bool? Webinar = null);

/// <summary>M5 (T5, P2): body of accept and locate: the client-made request id that takes or holds the seat.</summary>
/// <param name="RequestId">A UUID the client made for this seat on this device; the same on every retry and on every locate of the seat.</param>
public sealed record CallSeatRequest(Guid RequestId);

/// <summary>M5 (T9): body of <c>POST /api/v1/calls/{id}/join</c>.</summary>
/// <param name="RequestId">A UUID the client made for this seat on this device; a new one takes the seat over from another device.</param>
/// <param name="Secret">A link meeting's secret from its link (base64url, 43 characters); not needed for a call of a conversation the caller is a member of, nor for a person already in the meeting.</param>
public sealed record JoinCallRequest(Guid RequestId, string? Secret = null);

/// <summary>M5 (T9): body of <c>PUT /api/v1/calls/{id}/participants/{userId}/cohost</c>.</summary>
/// <param name="Cohost"><c>true</c> makes the participant a cohost; <c>false</c> takes it back (a webinar's former cohost becomes a viewer).</param>
public sealed record CallCohostRequest(bool Cohost);

/// <summary>
/// M5 (T10): the card of a <c>MESSAGE_KIND_CALL</c> message, the proto3 JSON of <c>yanki.v1.CallCard</c> (the same
/// object as on the WebSocket). Who took part is not in it.
/// </summary>
/// <param name="CallId">The call.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="StartedAt">When it was started.</param>
/// <param name="DurationSeconds">Seconds it was active (a JSON number); omitted when 0 (it never became active).</param>
public sealed record CallCardDto(
    Guid CallId,
    [property: JsonConverter(typeof(CallKindConverter))] CallKindDto Kind,
    [property: JsonConverter(typeof(CallOutcomeConverter))] CallOutcomeDto Outcome,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset StartedAt,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int DurationSeconds = 0);

/// <summary>M5 (T3): <c>yanki.v1.CallKind</c>, written with its proto3 JSON names.</summary>
public enum CallKindDto
{
    /// <summary>Never written.</summary>
    [JsonStringEnumMemberName("CALL_KIND_UNSPECIFIED")]
    Unspecified = 0,

    /// <summary>A ringing call in a 1:1 conversation.</summary>
    [JsonStringEnumMemberName("CALL_KIND_DIRECT")]
    Direct = 1,

    /// <summary>A ringing call in a small group.</summary>
    [JsonStringEnumMemberName("CALL_KIND_GROUP")]
    Group = 2,

    /// <summary>A meeting (never rings).</summary>
    [JsonStringEnumMemberName("CALL_KIND_MEETING")]
    Meeting = 3,
}

/// <summary>M5 (T3): <c>yanki.v1.CallState</c>, written with its proto3 JSON names.</summary>
public enum CallStateDto
{
    /// <summary>Never written.</summary>
    [JsonStringEnumMemberName("CALL_STATE_UNSPECIFIED")]
    Unspecified = 0,

    /// <summary>It rings.</summary>
    [JsonStringEnumMemberName("CALL_STATE_RINGING")]
    Ringing = 1,

    /// <summary>Someone answered (a meeting starts here).</summary>
    [JsonStringEnumMemberName("CALL_STATE_ACTIVE")]
    Active = 2,

    /// <summary>Over; its outcome is written.</summary>
    [JsonStringEnumMemberName("CALL_STATE_ENDED")]
    Ended = 3,
}

/// <summary>M5 (T3): <c>yanki.v1.CallOutcome</c>, written with its proto3 JSON names; omitted while the call lives.</summary>
public enum CallOutcomeDto
{
    /// <summary>The call lives (<c>CALL_OUTCOME_UNSPECIFIED</c>, never written).</summary>
    [JsonStringEnumMemberName("CALL_OUTCOME_UNSPECIFIED")]
    None = 0,

    /// <summary>It was active and ended normally.</summary>
    [JsonStringEnumMemberName("CALL_OUTCOME_COMPLETED")]
    Completed = 1,

    /// <summary>The ring ran out.</summary>
    [JsonStringEnumMemberName("CALL_OUTCOME_MISSED")]
    Missed = 2,

    /// <summary>Declined (1:1: the other person; group: every rung member).</summary>
    [JsonStringEnumMemberName("CALL_OUTCOME_DECLINED")]
    Declined = 3,

    /// <summary>The caller gave up while it rang.</summary>
    [JsonStringEnumMemberName("CALL_OUTCOME_CANCELLED")]
    Cancelled = 4,

    /// <summary>No media node, or the media side ended it abnormally.</summary>
    [JsonStringEnumMemberName("CALL_OUTCOME_FAILED")]
    Failed = 5,
}

/// <summary>M5 (T3, T5): <c>yanki.v1.CallParticipantState</c>, written with its proto3 JSON names.</summary>
public enum CallParticipantStateDto
{
    /// <summary>Never written.</summary>
    [JsonStringEnumMemberName("CALL_PARTICIPANT_STATE_UNSPECIFIED")]
    Unspecified = 0,

    /// <summary>Rung, not answered yet.</summary>
    [JsonStringEnumMemberName("CALL_PARTICIPANT_STATE_RINGING")]
    Ringing = 1,

    /// <summary>Holds a seat in the call.</summary>
    [JsonStringEnumMemberName("CALL_PARTICIPANT_STATE_JOINED")]
    Joined = 2,

    /// <summary>Was in the call and left (or the server took them out when their session ended).</summary>
    [JsonStringEnumMemberName("CALL_PARTICIPANT_STATE_LEFT")]
    Left = 3,

    /// <summary>Declined the ring.</summary>
    [JsonStringEnumMemberName("CALL_PARTICIPANT_STATE_DECLINED")]
    Declined = 4,

    /// <summary>The ring ended without an answer (ran out, or the caller cancelled).</summary>
    [JsonStringEnumMemberName("CALL_PARTICIPANT_STATE_MISSED")]
    Missed = 5,

    /// <summary>Taken out by a host: kept out, no token for this call again.</summary>
    [JsonStringEnumMemberName("CALL_PARTICIPANT_STATE_REMOVED")]
    Removed = 6,
}

/// <summary>M5 (T9): a participant's role, a lower-case word.</summary>
public enum CallRoleDto
{
    /// <summary><c>participant</c>: everyone in a ringing call; a meeting's ordinary participant.</summary>
    Participant = 0,

    /// <summary><c>host</c>: the meeting's creator; holds the host controls.</summary>
    Host = 1,

    /// <summary><c>cohost</c>: made so by the host; holds the host controls but making or unmaking cohosts.</summary>
    Cohost = 2,

    /// <summary><c>viewer</c>: a webinar's audience: may not publish (its token does not allow it).</summary>
    Viewer = 3,
}

/// <summary>M5 (K8, P3): what a start asks for, a lower-case word.</summary>
public enum CallStartMode
{
    /// <summary><c>ring</c>: ring every member (1:1 and groups up to the ring limit).</summary>
    Ring = 0,

    /// <summary><c>meeting</c>: open a meeting in the conversation (no ring).</summary>
    Meeting = 1,
}

/// <summary>The proto3 JSON names of <see cref="CallKindDto"/>; integers are refused.</summary>
public sealed class CallKindConverter() : JsonStringEnumConverter<CallKindDto>(namingPolicy: null, allowIntegerValues: false);

/// <summary>The proto3 JSON names of <see cref="CallStateDto"/>; integers are refused.</summary>
public sealed class CallStateConverter() : JsonStringEnumConverter<CallStateDto>(namingPolicy: null, allowIntegerValues: false);

/// <summary>The proto3 JSON names of <see cref="CallOutcomeDto"/>; integers are refused.</summary>
public sealed class CallOutcomeConverter() : JsonStringEnumConverter<CallOutcomeDto>(namingPolicy: null, allowIntegerValues: false);

/// <summary>The proto3 JSON names of <see cref="CallParticipantStateDto"/>; integers are refused.</summary>
public sealed class CallParticipantStateConverter() : JsonStringEnumConverter<CallParticipantStateDto>(namingPolicy: null, allowIntegerValues: false);
