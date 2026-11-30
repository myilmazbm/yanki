using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Teams;

/// <summary>
/// The M3 team and channel API (docs/protocol.md "HTTP API (M3)", the table; T5, T6, K4, P3–P6, P13, P15) and the
/// member's conversation settings. Ownership: the routes, handler signatures, result unions and endpoint metadata
/// below are frozen by m3-contracts-seams (they produce the committed OpenAPI document); the handler bodies and
/// <see cref="TeamEndpointServices"/> are m3-teams'. Every body answers <c>501 not_implemented</c> until then.
/// </summary>
/// <remarks>
/// <para>As in the M2 chat API: path ids are bound as strings (a malformed id answers like a well-formed unknown one,
/// <c>404 not_found</c>); query values are parsed in the body (<c>400 bad_request</c>); request bodies are read from
/// <see cref="HttpContext.Request"/> with <c>ChatHttp.ReadObjectAsync</c>, so that every malformed body is the
/// protocol's 400 at the step the protocol orders. The <c>Accepts</c> metadata documents the body shapes. Errors are
/// chat problems (<c>ChatProblems</c>); a transient backend failure is <c>503 unavailable</c>.</para>
/// <para>Buckets (<see cref="ChatRateLimitMetadata"/>): creations draw from M2's conversation creation bucket
/// (<see cref="ChatRateBucket.ConversationCreate"/>, <c>201</c> only); every other write from the management bucket
/// (<see cref="ChatRateBucket.Management"/>, P6) at the step the protocol orders.</para>
/// </remarks>
public static class TeamEndpoints
{
    /// <summary>OpenAPI tag of every team and channel endpoint.</summary>
    public const string Tag = "teams";

    /// <summary>Maps the team and channel endpoints. Every endpoint requires a session.</summary>
    public static RouteGroupBuilder MapYankiTeams(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(ChatEndpoints.RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapGet("/teams", ListTeamsAsync)
            .WithName("TeamsList")
            .WithSummary("M3: the caller's teams with the caller's role.")
            .ChatProblemResponses();

        group.MapPost("/teams", CreateTeamAsync)
            .WithName("TeamsCreate")
            .WithSummary("M3: creates a team with its General channel, idempotent per (creator, requestId).")
            .Accepts<CreateTeamRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.ConversationCreate))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

        group.MapGet("/teams/{teamId}", GetTeamAsync)
            .WithName("TeamsGet")
            .WithSummary("M3: one team the caller is a member of.")
            .ChatProblemResponses(StatusCodes.Status404NotFound);

        group.MapPatch("/teams/{teamId}", UpdateTeamAsync)
            .WithName("TeamsUpdate")
            .WithSummary("M3: changes the team's name or description (team owner).")
            .Accepts<UpdateTeamRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

        group.MapGet("/teams/{teamId}/members", ListTeamMembersAsync)
            .WithName("TeamsListMembers")
            .WithSummary("M3: the team's members with their roles, paged.")
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapPost("/teams/{teamId}/members", AddTeamMembersAsync)
            .WithName("TeamsAddMembers")
            .WithSummary("M3: adds users to the team and its General channel (team owner).")
            .Accepts<AddUsersRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

        group.MapDelete("/teams/{teamId}/members/{userId}", RemoveTeamMemberAsync)
            .WithName("TeamsRemoveMember")
            .WithSummary("M3: removes a member from the team and every channel of it, or leaves when the target is the caller.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPut("/teams/{teamId}/members/{userId}/role", SetTeamRoleAsync)
            .WithName("TeamsSetRole")
            .WithSummary("M3: gives or takes the team owner role (team owner).")
            .Accepts<SetTeamRoleRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapGet("/teams/{teamId}/channels", ListChannelsAsync)
            .WithName("TeamsListChannels")
            .WithSummary("M3: the team's channel list: public channels and the caller's private ones, General first, paged.")
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapPost("/teams/{teamId}/channels", CreateChannelAsync)
            .WithName("TeamsCreateChannel")
            .WithSummary("M3: creates a channel in the team, idempotent per (creator, requestId).")
            .Accepts<CreateChannelRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.ConversationCreate))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

        group.MapPost("/channels/{id}/join", JoinChannelAsync)
            .WithName("ChannelsJoin")
            .WithSummary("M3: joins a public channel of one of the caller's teams.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPost("/channels/{id}/leave", LeaveChannelAsync)
            .WithName("ChannelsLeave")
            .WithSummary("M3: leaves a channel (not General).")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPost("/channels/{id}/members", AddChannelMembersAsync)
            .WithName("ChannelsAddMembers")
            .WithSummary("M3: adds team members to a channel (a channel owner or admin who is a member).")
            .Accepts<AddUsersRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

        group.MapDelete("/channels/{id}/members/{userId}", RemoveChannelMemberAsync)
            .WithName("ChannelsRemoveMember")
            .WithSummary("M3: removes a member from a channel, or leaves when the target is the caller.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPut("/channels/{id}/members/{userId}/role", SetChannelRoleAsync)
            .WithName("ChannelsSetRole")
            .WithSummary("M3: makes a channel member an admin or a member again (a channel owner who is a member).")
            .Accepts<SetChannelRoleRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPatch("/channels/{id}", UpdateChannelAsync)
            .WithName("ChannelsUpdate")
            .WithSummary("M3: changes a channel's title, topic or archive state.")
            .Accepts<UpdateChannelRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

        group.MapPut("/conversations/{id}/settings", UpdateSettingsAsync)
            .WithName("ConversationsUpdateSettings")
            .WithSummary("M3: the caller's own muted and notification level in any conversation.")
            .Accepts<ConversationSettingsRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        return group;
    }

    /// <summary>The caller's teams.</summary>
    internal static Task<Results<Ok<TeamsResponse>, ProblemHttpResult>> ListTeamsAsync(
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<TeamsResponse>>();

    /// <summary>Creates a team (<c>201</c>), or answers the same key again (<c>200</c>).</summary>
    internal static Task<Results<Created<CreateTeamResponse>, Ok<CreateTeamResponse>, ProblemHttpResult>> CreateTeamAsync(
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Created<CreateTeamResponse>, Ok<CreateTeamResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());

    /// <summary>One team.</summary>
    internal static Task<Results<Ok<TeamResponse>, ProblemHttpResult>> GetTeamAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<TeamResponse>>();

    /// <summary>Name and description (team owner).</summary>
    internal static Task<Results<Ok<TeamResponse>, ProblemHttpResult>> UpdateTeamAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<TeamResponse>>();

    /// <summary>The team's members. Query: <c>limit</c> (1–1,000, default 500), <c>cursor</c>.</summary>
    internal static Task<Results<Ok<TeamMembersResponse>, ProblemHttpResult>> ListTeamMembersAsync(
        string teamId,
        string? limit,
        string? cursor,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<TeamMembersResponse>>();

    /// <summary>Adds users to the team.</summary>
    internal static Task<Results<Ok<TeamMembersAddedResponse>, ProblemHttpResult>> AddTeamMembersAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<TeamMembersAddedResponse>>();

    /// <summary>Removes a member, or leaves.</summary>
    internal static Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> RemoveTeamMemberAsync(
        string teamId,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<EmptyResponse>>();

    /// <summary>Gives or takes the team owner role.</summary>
    internal static Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> SetTeamRoleAsync(
        string teamId,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<EmptyResponse>>();

    /// <summary>The team's channel list. Query: <c>limit</c> (1–200, default 100), <c>cursor</c>.</summary>
    internal static Task<Results<Ok<ChannelsResponse>, ProblemHttpResult>> ListChannelsAsync(
        string teamId,
        string? limit,
        string? cursor,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<ChannelsResponse>>();

    /// <summary>Creates a channel (<c>201</c>), or answers the same key again (<c>200</c>).</summary>
    internal static Task<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>> CreateChannelAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());

    /// <summary>Joins a public channel.</summary>
    internal static Task<Results<Ok<ConversationResponse>, ProblemHttpResult>> JoinChannelAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<ConversationResponse>>();

    /// <summary>Leaves a channel.</summary>
    internal static Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> LeaveChannelAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<EmptyResponse>>();

    /// <summary>Adds team members to a channel.</summary>
    internal static Task<Results<Ok<AddMembersResponse>, ProblemHttpResult>> AddChannelMembersAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AddMembersResponse>>();

    /// <summary>Removes a channel member, or leaves.</summary>
    internal static Task<Results<Ok<MembersRevResponse>, ProblemHttpResult>> RemoveChannelMemberAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<MembersRevResponse>>();

    /// <summary>Sets a channel member's role.</summary>
    internal static Task<Results<Ok<MembersRevResponse>, ProblemHttpResult>> SetChannelRoleAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<MembersRevResponse>>();

    /// <summary>Title, topic, archive state.</summary>
    internal static Task<Results<Ok<ChannelResponse>, ProblemHttpResult>> UpdateChannelAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<ChannelResponse>>();

    /// <summary>The caller's own conversation settings.</summary>
    internal static Task<Results<Ok<ConversationResponse>, ProblemHttpResult>> UpdateSettingsAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<ConversationResponse>>();

    /// <summary>The wave-0 answer of a body m3-teams has not written yet.</summary>
    private static Task<Results<TOk, ProblemHttpResult>> Pending<TOk>()
        where TOk : IResult =>
        Task.FromResult<Results<TOk, ProblemHttpResult>>(ChatProblems.NotImplemented());
}
