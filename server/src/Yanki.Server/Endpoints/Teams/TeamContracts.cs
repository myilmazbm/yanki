using System.Text.Json.Serialization;
using Yanki.Core.Domain;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Teams;

// The wire shapes of the M3 team and channel API (docs/protocol.md "HTTP API (M3)", normative). Frozen by
// m3-contracts-seams with the OpenAPI document; the conventions are the chat API's (ChatJson, ChatEnumConverter,
// optional fields absent). Request records document the bodies; handlers read bodies through ChatHttp so that every
// malformed body is the protocol's 400.

/// <summary>A team as the caller sees it (the protocol's team object).</summary>
/// <param name="Id">The team.</param>
/// <param name="Name">1 to 100 code points.</param>
/// <param name="Role">The caller's team role: <c>member</c> or <c>owner</c>.</param>
/// <param name="GeneralChannelId">The team's General channel.</param>
/// <param name="Description">Omitted when none.</param>
public sealed record TeamDto(
    Guid Id,
    string Name,
    [property: JsonConverter(typeof(ChatEnumConverter<TeamMemberRole>))] TeamMemberRole Role,
    Guid GeneralChannelId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null)
{
    /// <summary>Never the name or the description.</summary>
    public override string ToString() => $"TeamDto {{ Id = {Id}, Role = {Role} }}";
}

/// <summary>A channel (the protocol's channel object); nothing specific to the caller's membership but <c>isMember</c>.</summary>
/// <param name="Id">The channel (a conversation).</param>
/// <param name="TeamId">Its team.</param>
/// <param name="Visibility"><c>public</c> or <c>private</c>.</param>
/// <param name="MemberCount">Members (a JSON number).</param>
/// <param name="IsMember">Whether the caller is a member; always written.</param>
/// <param name="Title">Omitted for General, present otherwise.</param>
/// <param name="Topic">Omitted when none.</param>
/// <param name="General">The team's General channel; omitted when false.</param>
/// <param name="Archived">Omitted when false.</param>
/// <param name="OwnerId">The stored owner; omitted for a memberless channel.</param>
public sealed record ChannelDto(
    Guid Id,
    Guid TeamId,
    [property: JsonConverter(typeof(ChatEnumConverter<ChannelVisibility>))] ChannelVisibility Visibility,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int MemberCount,
    bool IsMember,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool General = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Archived = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OwnerId = null)
{
    /// <summary>Never the title or the topic.</summary>
    public override string ToString() => $"ChannelDto {{ Id = {Id}, TeamId = {TeamId}, Visibility = {Visibility} }}";
}

/// <summary>Response of <c>GET /api/v1/teams</c>.</summary>
/// <param name="Teams">The caller's teams; order undefined.</param>
public sealed record TeamsResponse(IReadOnlyList<TeamDto> Teams);

/// <summary>Response of <c>GET</c> and <c>PATCH /api/v1/teams/{teamId}</c>.</summary>
public sealed record TeamResponse(TeamDto Team);

/// <summary>Body of <c>POST /api/v1/teams</c>.</summary>
/// <param name="RequestId">Client-chosen idempotency key (UUID), the same on every retry.</param>
/// <param name="Name">1 to 100 code points.</param>
/// <param name="Description">Optional, at most 1,000 code points.</param>
public sealed record CreateTeamRequest(
    Guid RequestId,
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);

/// <summary>Response of <c>POST /api/v1/teams</c> (<c>201</c> created, <c>200</c> the same key again).</summary>
/// <param name="Team">The team.</param>
/// <param name="General">The caller's sync row of the General channel.</param>
public sealed record CreateTeamResponse(TeamDto Team, SyncConversationDto General);

/// <summary>Body of <c>PATCH /api/v1/teams/{teamId}</c>; an empty <c>description</c> clears it.</summary>
public sealed record UpdateTeamRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);

/// <summary>One team member.</summary>
public sealed record TeamMemberDto(Guid UserId, [property: JsonConverter(typeof(ChatEnumConverter<TeamMemberRole>))] TeamMemberRole Role);

/// <summary>Response of <c>GET /api/v1/teams/{teamId}/members</c> (paged: <c>limit</c> 1–1,000, default 500; <c>cursor</c>).</summary>
public sealed record TeamMembersResponse(
    IReadOnlyList<TeamMemberDto> Members,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>Body of <c>POST /api/v1/teams/{teamId}/members</c> and <c>POST /api/v1/channels/{id}/members</c>.</summary>
/// <param name="UserIds">Users to add, at most 250 distinct; current members are ignored.</param>
public sealed record AddUsersRequest(IReadOnlyList<Guid> UserIds);

/// <summary>Response of <c>POST /api/v1/teams/{teamId}/members</c>.</summary>
/// <param name="Added">Users that became team members.</param>
public sealed record TeamMembersAddedResponse(IReadOnlyList<Guid> Added);

/// <summary>Body of <c>PUT /api/v1/teams/{teamId}/members/{userId}/role</c>.</summary>
/// <param name="Role"><c>owner</c> or <c>member</c>.</param>
public sealed record SetTeamRoleRequest([property: JsonConverter(typeof(ChatEnumConverter<TeamMemberRole>))] TeamMemberRole Role);

/// <summary>Response of <c>GET /api/v1/teams/{teamId}/channels</c> (paged: <c>limit</c> 1–200, default 100; <c>cursor</c>).</summary>
public sealed record ChannelsResponse(
    IReadOnlyList<ChannelDto> Channels,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>Body of <c>POST /api/v1/teams/{teamId}/channels</c>.</summary>
/// <param name="RequestId">Client-chosen idempotency key (UUID).</param>
/// <param name="Title">Within the group title limit (<c>Yanki:Chat:MaxGroupTitleLength</c> code points).</param>
/// <param name="Visibility"><c>public</c> or <c>private</c>; fixed for the channel's life in v1.</param>
/// <param name="Topic">Optional, at most 1,000 code points.</param>
public sealed record CreateChannelRequest(
    Guid RequestId,
    string Title,
    [property: JsonConverter(typeof(ChatEnumConverter<ChannelVisibility>))] ChannelVisibility Visibility,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null);

/// <summary>Body of <c>PUT /api/v1/channels/{id}/members/{userId}/role</c>.</summary>
/// <param name="Role"><c>admin</c> or <c>member</c> (<c>owner</c> is a 400: ownership is never handed over by hand).</param>
public sealed record SetChannelRoleRequest([property: JsonConverter(typeof(ChatEnumConverter<ConversationRole>))] ConversationRole Role);

/// <summary>Response of the channel member removal and role endpoints.</summary>
/// <param name="MembersRev">The channel's member set version after the request.</param>
public sealed record MembersRevResponse([property: JsonNumberHandling(ChatJson.LongAsString)] long MembersRev);

/// <summary>Body of <c>PATCH /api/v1/channels/{id}</c>; an empty <c>topic</c> clears it; <c>visibility</c> is a 400.</summary>
public sealed record UpdateChannelRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Archived = null);

/// <summary>Response of <c>PATCH /api/v1/channels/{id}</c>.</summary>
public sealed record ChannelResponse(ChannelDto Channel);

/// <summary>Body of <c>PUT /api/v1/conversations/{id}/settings</c>.</summary>
/// <param name="Muted">The caller mutes or unmutes the conversation.</param>
/// <param name="NotifyLevel"><c>all</c>, <c>mentions</c> or <c>none</c>.</param>
public sealed record ConversationSettingsRequest(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Muted = null,
    [property: JsonConverter(typeof(ChatEnumConverter<NotifyLevel>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NotifyLevel? NotifyLevel = null);
