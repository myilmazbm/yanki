using System.Text.Json.Serialization;
using Yanki.Core.Domain;
using Yanki.Server.Endpoints.Chat;
using Yanki.Server.Endpoints.Teams;

namespace Yanki.Server.Endpoints.Admin;

// The wire shapes of the M3 admin panel endpoints (K10, K11; docs/admin-api.md, which m3-admin-api completes). Frozen
// by m3-contracts-seams with the OpenAPI document. Times are RFC 3339 with Z; int64 counters are strings, as in the chat
// API; pages carry an opaque nextCursor.

/// <summary>One live node (<c>cluster_nodes</c>).</summary>
/// <param name="NodeId">The node.</param>
/// <param name="HostName">The host name it registered.</param>
/// <param name="Version">yanki.exe version.</param>
/// <param name="Roles">Its roles (<c>api</c>, <c>worker</c>, <c>search</c>, <c>push-relay</c>).</param>
/// <param name="StartedAt">Process start.</param>
/// <param name="LastSeenAt">Last heartbeat.</param>
public sealed record AdminNodeDto(
    string NodeId,
    string HostName,
    string Version,
    IReadOnlyList<string> Roles,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset StartedAt,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset LastSeenAt);

/// <summary>Response of <c>GET /api/v1/admin/nodes</c>.</summary>
public sealed record AdminNodesResponse(IReadOnlyList<AdminNodeDto> Nodes);

/// <summary>One search node's index state (<c>search_nodes</c>); optional fields are omitted when unknown.</summary>
public sealed record AdminSearchNodeDto(
    string NodeId,
    bool Ready,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long DocumentCount,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long ChangeCursor,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? MessageCursor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FeedLagMs = null,
    [property: JsonNumberHandling(ChatJson.LongAsString), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? IndexBytes = null,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RebuildStartedAt = null,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RebuildCompletedAt = null,
    [property: JsonNumberHandling(ChatJson.LongAsString), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RebuildDocumentCount = null);

/// <summary>Response of <c>GET /api/v1/admin/search/status</c>.</summary>
public sealed record AdminSearchStatusResponse(IReadOnlyList<AdminSearchNodeDto> Nodes);

/// <summary>One minute row of a series.</summary>
public sealed record AdminMetricRowDto(
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset Bucket,
    string NodeId,
    string Name,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Count,
    double Sum,
    double Min,
    double Max,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? P50 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? P95 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? P99 = null);

/// <summary>Response of <c>GET /api/v1/admin/metrics</c>.</summary>
public sealed record AdminMetricsResponse(IReadOnlyList<AdminMetricRowDto> Rows);

/// <summary>Response of <c>GET /api/v1/admin/metrics/names</c>.</summary>
public sealed record AdminMetricNamesResponse(IReadOnlyList<string> Names);

/// <summary>One stored client error report.</summary>
public sealed record AdminClientErrorDto(
    Guid Id,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset OccurredAt,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset ReceivedAt,
    [property: JsonConverter(typeof(ChatEnumConverter<DevicePlatform>))] DevicePlatform Platform,
    string Kind,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UserId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stack = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Context = null)
{
    /// <summary>Never the message, the stack or the context.</summary>
    public override string ToString() => $"AdminClientErrorDto {{ Id = {Id}, Kind = {Kind} }}";
}

/// <summary>Response of <c>GET /api/v1/admin/client-errors</c>.</summary>
public sealed record AdminClientErrorsResponse(
    IReadOnlyList<AdminClientErrorDto> Errors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>One (UTC day, session) row of the loss audit (P17 c, P18 a).</summary>
/// <param name="SessionId">The session.</param>
/// <param name="UserId">Its user.</param>
/// <param name="Platform">The platform the completion report named; <c>unknown</c> before one.</param>
/// <param name="FirstSeenAt">The session's first successful <c>/sync</c> that day.</param>
/// <param name="LastSeenAtLeast">The latest write the row shows: a lower bound of the last sighting.</param>
/// <param name="Requests">Digest requests that day.</param>
/// <param name="AuditsCompleted">Completion reports that day.</param>
/// <param name="ConversationsChecked">Conversations compared (sum of the reports).</param>
/// <param name="Mismatches">Mismatches (sum of the reports).</param>
/// <param name="FailedOperations">Sends held in a permanent failure (latest report; a failed edit, delete or reaction leaves the queue).</param>
/// <param name="Complete">At least one completed audit and no mismatch (exit criterion 8).</param>
/// <param name="AppVersion">The client version, when reported.</param>
/// <param name="LastCompletedAt">The last completion report; omitted before one.</param>
public sealed record AdminLossAuditRowDto(
    Guid SessionId,
    Guid UserId,
    [property: JsonConverter(typeof(ChatEnumConverter<DevicePlatform>))] DevicePlatform Platform,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset FirstSeenAt,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset LastSeenAtLeast,
    int Requests,
    int AuditsCompleted,
    int ConversationsChecked,
    int Mismatches,
    int FailedOperations,
    bool Complete,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppVersion = null,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastCompletedAt = null);

/// <summary>Response of <c>GET /api/v1/admin/loss-audit?day=YYYY-MM-DD&amp;limit=&amp;cursor=</c>.</summary>
/// <param name="Day">The UTC day.</param>
/// <param name="Enabled">Whether the loss audit is on on the answering node.</param>
/// <param name="Rows">One per session seen that day, by session id; one page of them.</param>
/// <param name="NextCursor">The next page's cursor (P20 a); absent on the last page.</param>
public sealed record AdminLossAuditResponse(
    string Day,
    bool Enabled,
    IReadOnlyList<AdminLossAuditRowDto> Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>One audit log row.</summary>
public sealed record AdminAuditLogDto(
    Guid Id,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset At,
    string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ActorId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActorName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Data = null)
{
    /// <summary>Never the actor name or the data.</summary>
    public override string ToString() => $"AdminAuditLogDto {{ Id = {Id}, Action = {Action} }}";
}

/// <summary>Response of <c>GET /api/v1/admin/audit-log</c>.</summary>
public sealed record AdminAuditLogResponse(
    IReadOnlyList<AdminAuditLogDto> Rows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>One job (never its payload).</summary>
public sealed record AdminJobDto(
    Guid Id,
    string Type,
    [property: JsonConverter(typeof(ChatEnumConverter<JobState>))] JobState State,
    int Attempts,
    int MaxAttempts,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset RunAt,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset CreatedAt,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CompletedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastError = null);

/// <summary>Response of <c>GET /api/v1/admin/jobs</c>.</summary>
public sealed record AdminJobsResponse(
    IReadOnlyList<AdminJobDto> Jobs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>A team as the admin panel lists it.</summary>
/// <param name="Id">The team.</param>
/// <param name="Name">Its name.</param>
/// <param name="OwnerCount">Owners; 0 marks an ownerless team (an owner can be assigned).</param>
/// <param name="MemberCount">Members.</param>
/// <param name="GeneralChannelId">The General channel.</param>
public sealed record AdminTeamDto(Guid Id, string Name, int OwnerCount, int MemberCount, Guid GeneralChannelId)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"AdminTeamDto {{ Id = {Id}, Owners = {OwnerCount} }}";
}

/// <summary>Response of <c>GET /api/v1/admin/teams</c>.</summary>
public sealed record AdminTeamsResponse(
    IReadOnlyList<AdminTeamDto> Teams,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>One member in the administrator's member list (P20 b).</summary>
/// <param name="UserId">The member.</param>
/// <param name="Role">In a team's list the team role (<c>owner</c> or <c>member</c>); in a channel's the stored channel role (<c>owner</c>, <c>admin</c> or <c>member</c>).</param>
public sealed record AdminMemberDto(Guid UserId, [property: JsonConverter(typeof(ChatEnumConverter<ConversationRole>))] ConversationRole Role);

/// <summary>Response of <c>GET /api/v1/admin/teams/{teamId}/members?channelId=&amp;limit=&amp;cursor=</c>: a team's or a public channel's members, by the canonical user id string.</summary>
public sealed record AdminMembersResponse(
    IReadOnlyList<AdminMemberDto> Members,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>Body of <c>PUT /api/v1/admin/channels/{id}/archived</c>.</summary>
public sealed record AdminSetArchivedRequest(bool Archived);

/// <summary>Body of <c>PUT /api/v1/admin/teams/{teamId}/owner</c>.</summary>
public sealed record AdminAssignOwnerRequest(Guid UserId);

/// <summary>Response of <c>DELETE /api/v1/admin/conversations/{id}/messages/{messageId}</c>.</summary>
/// <param name="Rev">The removal's rev (the existing one when the message was already deleted).</param>
public sealed record AdminMessageRemovedResponse([property: JsonNumberHandling(ChatJson.LongAsString)] long Rev);

/// <summary>Response of <c>GET /api/v1/admin/teams/{teamId}/channels</c>: every channel, private ones included (never content).</summary>
public sealed record AdminChannelsResponse(
    IReadOnlyList<ChannelDto> Channels,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);
