using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Teams;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Teams;

/// <summary>
/// The M3 team and channel API (docs/protocol.md "HTTP API (M3)", the table; T5, T6, K4, P3–P6, P13, P15) and the
/// member's conversation settings. Ownership: the routes, handler signatures, result unions and endpoint metadata
/// below are frozen by m3-contracts-seams (they produce the committed OpenAPI document); the handler bodies and
/// <see cref="TeamEndpointServices"/> are m3-teams': each parses its request and hands it to <see cref="TeamCommands"/>,
/// which runs the protocol's checks in order; the body only maps the outcome.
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
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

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
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict, StatusCodes.Status422UnprocessableEntity, StatusCodes.Status429TooManyRequests);

        group.MapPut("/conversations/{id}/settings", UpdateSettingsAsync)
            .WithName("ConversationsUpdateSettings")
            .WithSummary("M3: the caller's own muted and notification level in any conversation.")
            .Accepts<ConversationSettingsRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        return group;
    }

    /// <summary>The caller's teams.</summary>
    internal static async Task<Results<Ok<TeamsResponse>, ProblemHttpResult>> ListTeamsAsync(
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        try
        {
            IReadOnlyList<TeamRecord> teams = await services.Commands.ListTeamsAsync(principal.UserId, cancellationToken);
            return TypedResults.Ok(new TeamsResponse([.. teams.Select(ToDto)]));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/teams", ex);
        }
    }

    /// <summary>Creates a team (<c>201</c>), or answers the same key again (<c>200</c>).</summary>
    internal static async Task<Results<Created<CreateTeamResponse>, Ok<CreateTeamResponse>, ProblemHttpResult>> CreateTeamAsync(
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        CreateTeamInput? input = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null
                && ChatHttp.TryGetId(body.RootElement, "requestId", out Guid requestId)
                && TryGetText(body.RootElement, "name", required: true, allowEmpty: false, out string? name)
                && TryGetText(body.RootElement, "description", required: false, allowEmpty: true, out string? description))
            {
                input = new CreateTeamInput(requestId, name!, description);
            }
        }

        try
        {
            TeamOutcome<TeamCreateResult> outcome = await services.Commands.CreateTeamAsync(principal, input, request.TooLarge, cancellationToken);
            return outcome.Status switch
            {
                ConversationOutcomeStatus.Created => TypedResults.Created((string?)null, ToResponse(outcome.Value!)),
                ConversationOutcomeStatus.Existing => TypedResults.Ok(ToResponse(outcome.Value!)),
                _ => Problem(context, outcome),
            };
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/teams", ex);
        }
    }

    /// <summary>One team.</summary>
    internal static async Task<Results<Ok<TeamResponse>, ProblemHttpResult>> GetTeamAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(teamId, out Guid team))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            TeamOutcome<TeamRecord> outcome = await services.Commands.GetTeamAsync(team, principal.UserId, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok ? TypedResults.Ok(new TeamResponse(ToDto(outcome.Value!))) : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/teams/{teamId}", ex);
        }
    }

    /// <summary>Name and description (team owner).</summary>
    internal static async Task<Results<Ok<TeamResponse>, ProblemHttpResult>> UpdateTeamAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        // A malformed id is a team that does not exist (the first step's answer); the body is judged after membership.
        Guid team = ChatHttp.TryParseId(teamId, out Guid parsed) ? parsed : Guid.Empty;
        TeamPatch? patch = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null
                && TryGetText(body.RootElement, "name", required: false, allowEmpty: false, out string? name)
                && TryGetText(body.RootElement, "description", required: false, allowEmpty: true, out string? description))
            {
                patch = new TeamPatch(name, description);
            }
        }

        try
        {
            TeamOutcome<TeamRecord> outcome = await services.Commands.UpdateTeamAsync(team, principal.UserId, patch, request.TooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok ? TypedResults.Ok(new TeamResponse(ToDto(outcome.Value!))) : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PATCH /api/v1/teams/{teamId}", ex);
        }
    }

    /// <summary>The team's members. Query: <c>limit</c> (1–1,000, default 500), <c>cursor</c>.</summary>
    internal static async Task<Results<Ok<TeamMembersResponse>, ProblemHttpResult>> ListTeamMembersAsync(
        string teamId,
        string? limit,
        string? cursor,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid team = ChatHttp.TryParseId(teamId, out Guid parsed) ? parsed : Guid.Empty;
        Guid after = Guid.Empty;
        bool valid = ChatHttp.TryParseLimit(limit, TeamsOptions.MemberPageDefaultLimit, TeamsOptions.MemberPageMaxLimit, out int pageSize)
            && (cursor is null || TeamCursors.TryDecodeMember(cursor, teamId, out after));

        try
        {
            TeamOutcome<TeamMembersPage> outcome = await services.Commands.ListTeamMembersAsync(team, principal.UserId, valid, pageSize, cursor is null ? null : after, cancellationToken);
            if (outcome.Status != ConversationOutcomeStatus.Ok)
            {
                return Problem(context, outcome);
            }

            TeamMembersPage page = outcome.Value!;
            return TypedResults.Ok(new TeamMembersResponse(
                [.. page.Members.Select(m => new TeamMemberDto(m.UserId, m.Role))],
                page.NextAfterUserId is { } next ? TeamCursors.EncodeMember(next, teamId) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/teams/{teamId}/members", ex);
        }
    }

    /// <summary>Adds users to the team.</summary>
    internal static async Task<Results<Ok<TeamMembersAddedResponse>, ProblemHttpResult>> AddTeamMembersAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid team = ChatHttp.TryParseId(teamId, out Guid parsed) ? parsed : Guid.Empty;
        (List<Guid>? userIds, bool tooLarge) = await ReadUserIdsAsync(context, cancellationToken);

        try
        {
            TeamOutcome<IReadOnlyList<Guid>> outcome = await services.Commands.AddTeamMembersAsync(team, principal.UserId, userIds, tooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok ? TypedResults.Ok(new TeamMembersAddedResponse(outcome.Value!)) : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/teams/{teamId}/members", ex);
        }
    }

    /// <summary>Removes a member, or leaves.</summary>
    internal static async Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> RemoveTeamMemberAsync(
        string teamId,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid team = ChatHttp.TryParseId(teamId, out Guid parsed) ? parsed : Guid.Empty;

        // A malformed target is a user that does not exist (docs/protocol.md "Kimlikler ve sayılar"): "not a member".
        Guid target = ChatHttp.TryParseId(userId, out Guid user) ? user : Guid.Empty;

        try
        {
            TeamOutcome<TeamMemberChangeResult> outcome = await services.Commands.RemoveTeamMemberAsync(team, principal.UserId, target, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok ? TypedResults.Ok(new EmptyResponse()) : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("DELETE /api/v1/teams/{teamId}/members/{userId}", ex);
        }
    }

    /// <summary>Gives or takes the team owner role.</summary>
    internal static async Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> SetTeamRoleAsync(
        string teamId,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid team = ChatHttp.TryParseId(teamId, out Guid parsed) ? parsed : Guid.Empty;
        Guid target = ChatHttp.TryParseId(userId, out Guid user) ? user : Guid.Empty;
        TeamMemberRole? role = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null && TryGetText(body.RootElement, "role", required: true, allowEmpty: false, out string? text))
            {
                role = text switch
                {
                    "owner" => TeamMemberRole.Owner,
                    "member" => TeamMemberRole.Member,
                    _ => null,
                };
            }
        }

        try
        {
            TeamOutcome<TeamMemberChangeResult> outcome = await services.Commands.SetTeamRoleAsync(team, principal.UserId, target, role, request.TooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok ? TypedResults.Ok(new EmptyResponse()) : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PUT /api/v1/teams/{teamId}/members/{userId}/role", ex);
        }
    }

    /// <summary>The team's channel list. Query: <c>limit</c> (1–200, default 100), <c>cursor</c>.</summary>
    internal static async Task<Results<Ok<ChannelsResponse>, ProblemHttpResult>> ListChannelsAsync(
        string teamId,
        string? limit,
        string? cursor,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid team = ChatHttp.TryParseId(teamId, out Guid parsed) ? parsed : Guid.Empty;
        ChannelListCursor? after = null;
        bool valid = ChatHttp.TryParseLimit(limit, TeamsOptions.ChannelPageDefaultLimit, TeamsOptions.ChannelPageMaxLimit, out int pageSize)
            && (cursor is null || TeamCursors.TryDecodeChannel(cursor, teamId, out after));

        try
        {
            TeamOutcome<ChannelPage> outcome = await services.Commands.ListChannelsAsync(team, principal.UserId, valid, pageSize, after, cancellationToken);
            if (outcome.Status != ConversationOutcomeStatus.Ok)
            {
                return Problem(context, outcome);
            }

            ChannelPage page = outcome.Value!;
            return TypedResults.Ok(new ChannelsResponse(
                [.. page.Channels.Select(ToDto)],
                page.Next is { } next ? TeamCursors.EncodeChannel(next, teamId) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/teams/{teamId}/channels", ex);
        }
    }

    /// <summary>Creates a channel (<c>201</c>), or answers the same key again (<c>200</c>).</summary>
    internal static async Task<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>> CreateChannelAsync(
        string teamId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid team = ChatHttp.TryParseId(teamId, out Guid parsed) ? parsed : Guid.Empty;
        CreateChannelInput? input = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null
                && ChatHttp.TryGetId(body.RootElement, "requestId", out Guid requestId)
                && TryGetText(body.RootElement, "title", required: true, allowEmpty: false, out string? title)
                && TryGetText(body.RootElement, "visibility", required: true, allowEmpty: false, out string? visibilityText)
                && TryGetText(body.RootElement, "topic", required: false, allowEmpty: true, out string? topic)
                && visibilityText is "public" or "private")
            {
                ChannelVisibility visibility = visibilityText == "public" ? ChannelVisibility.Public : ChannelVisibility.Private;
                input = new CreateChannelInput(requestId, title!, visibility, topic);
            }
        }

        try
        {
            TeamOutcome<SyncConversationRecord> outcome = await services.Commands.CreateChannelAsync(team, principal.UserId, input, request.TooLarge, cancellationToken);
            return outcome.Status switch
            {
                ConversationOutcomeStatus.Created => TypedResults.Created((string?)null, new ConversationResponse(ChatHttp.ToDto(outcome.Value!))),
                ConversationOutcomeStatus.Existing => TypedResults.Ok(new ConversationResponse(ChatHttp.ToDto(outcome.Value!))),
                _ => Problem(context, outcome),
            };
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/teams/{teamId}/channels", ex);
        }
    }

    /// <summary>Joins a public channel.</summary>
    internal static async Task<Results<Ok<ConversationResponse>, ProblemHttpResult>> JoinChannelAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid channel))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            TeamOutcome<SyncConversationRecord> outcome = await services.Commands.JoinChannelAsync(channel, principal.UserId, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok
                ? TypedResults.Ok(new ConversationResponse(ChatHttp.ToDto(outcome.Value!)))
                : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/channels/{id}/join", ex);
        }
    }

    /// <summary>Leaves a channel.</summary>
    internal static async Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> LeaveChannelAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid channel))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            TeamOutcome<ChannelMemberChangeResult> outcome = await services.Commands.LeaveChannelAsync(channel, principal.UserId, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok ? TypedResults.Ok(new EmptyResponse()) : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/channels/{id}/leave", ex);
        }
    }

    /// <summary>Adds team members to a channel.</summary>
    internal static async Task<Results<Ok<AddMembersResponse>, ProblemHttpResult>> AddChannelMembersAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid channel = ChatHttp.TryParseId(id, out Guid parsed) ? parsed : Guid.Empty;
        (List<Guid>? userIds, bool tooLarge) = await ReadUserIdsAsync(context, cancellationToken);

        try
        {
            TeamOutcome<ChannelMemberChangeResult> outcome = await services.Commands.AddChannelMembersAsync(channel, principal.UserId, userIds, tooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok
                ? TypedResults.Ok(new AddMembersResponse(outcome.Value!.MembersRev, outcome.Value.AddedUserIds))
                : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/channels/{id}/members", ex);
        }
    }

    /// <summary>Removes a channel member, or leaves.</summary>
    internal static async Task<Results<Ok<MembersRevResponse>, ProblemHttpResult>> RemoveChannelMemberAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid channel))
        {
            return ChatProblems.NotFound();
        }

        Guid target = ChatHttp.TryParseId(userId, out Guid user) ? user : Guid.Empty;

        try
        {
            TeamOutcome<ChannelMemberChangeResult> outcome = await services.Commands.RemoveChannelMemberAsync(channel, principal.UserId, target, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok
                ? TypedResults.Ok(new MembersRevResponse(outcome.Value!.MembersRev))
                : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("DELETE /api/v1/channels/{id}/members/{userId}", ex);
        }
    }

    /// <summary>Sets a channel member's role.</summary>
    internal static async Task<Results<Ok<MembersRevResponse>, ProblemHttpResult>> SetChannelRoleAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid channel = ChatHttp.TryParseId(id, out Guid parsed) ? parsed : Guid.Empty;
        Guid target = ChatHttp.TryParseId(userId, out Guid user) ? user : Guid.Empty;

        // "owner" is a format error (ownership is never handed over by hand): only admin and member parse.
        ConversationRole? role = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null && TryGetText(body.RootElement, "role", required: true, allowEmpty: false, out string? text))
            {
                role = text switch
                {
                    "admin" => ConversationRole.Admin,
                    "member" => ConversationRole.Member,
                    _ => null,
                };
            }
        }

        try
        {
            TeamOutcome<ChannelMemberChangeResult> outcome = await services.Commands.SetChannelRoleAsync(channel, principal.UserId, target, role, request.TooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok
                ? TypedResults.Ok(new MembersRevResponse(outcome.Value!.MembersRev))
                : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PUT /api/v1/channels/{id}/members/{userId}/role", ex);
        }
    }

    /// <summary>Title, topic, archive state.</summary>
    internal static async Task<Results<Ok<ChannelResponse>, ProblemHttpResult>> UpdateChannelAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid channel = ChatHttp.TryParseId(id, out Guid parsed) ? parsed : Guid.Empty;
        ChannelPatch? patch = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null
                && !body.RootElement.TryGetProperty("visibility", out _)
                && TryGetText(body.RootElement, "title", required: false, allowEmpty: false, out string? title)
                && TryGetText(body.RootElement, "topic", required: false, allowEmpty: true, out string? topic)
                && TryGetBoolean(body.RootElement, "archived", out bool? archived))
            {
                patch = new ChannelPatch(title, topic, archived);
            }
        }

        try
        {
            TeamOutcome<ChannelRecord> outcome = await services.Commands.UpdateChannelAsync(channel, principal.UserId, patch, request.TooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok ? TypedResults.Ok(new ChannelResponse(ToDto(outcome.Value!))) : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PATCH /api/v1/channels/{id}", ex);
        }
    }

    /// <summary>The caller's own conversation settings.</summary>
    internal static async Task<Results<Ok<ConversationResponse>, ProblemHttpResult>> UpdateSettingsAsync(
        string id,
        HttpContext context,
        [FromServices] TeamEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid conversation = ChatHttp.TryParseId(id, out Guid parsed) ? parsed : Guid.Empty;
        SettingsInput? input = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null
                && TryGetBoolean(body.RootElement, "muted", out bool? muted)
                && TryGetText(body.RootElement, "notifyLevel", required: false, allowEmpty: false, out string? levelText))
            {
                NotifyLevel? level = levelText switch
                {
                    null => null,
                    "all" => NotifyLevel.All,
                    "mentions" => NotifyLevel.Mentions,
                    "none" => NotifyLevel.None,
                    _ => (NotifyLevel)byte.MaxValue,
                };
                if (level != (NotifyLevel)byte.MaxValue)
                {
                    input = new SettingsInput(muted, level);
                }
            }
        }

        try
        {
            TeamOutcome<SyncConversationRecord> outcome = await services.Commands.UpdateSettingsAsync(conversation, principal.UserId, input, request.TooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok
                ? TypedResults.Ok(new ConversationResponse(ChatHttp.ToDto(outcome.Value!)))
                : Problem(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PUT /api/v1/conversations/{id}/settings", ex);
        }
    }

    private static TeamDto ToDto(TeamRecord team) => new(team.Id, team.Name, team.Role, team.GeneralChannelId, team.Description);

    private static ChannelDto ToDto(ChannelRecord channel) => new(
        channel.Id,
        channel.TeamId,
        channel.Visibility,
        channel.MemberCount,
        channel.IsMember,
        channel.General ? null : channel.Title,
        channel.Topic,
        channel.General,
        channel.Archived,
        channel.OwnerId);

    private static CreateTeamResponse ToResponse(TeamCreateResult result) =>
        new(ToDto(result.Team!), ChatHttp.ToDto(result.General!));

    /// <summary>The <c>userIds</c> list of an add body; null when the body is malformed (judged at the format step).</summary>
    private static async Task<(List<Guid>? UserIds, bool TooLarge)> ReadUserIdsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using JsonDocument? body = request.Document;
        return body is not null && ChatHttp.TryGetIdList(body.RootElement, "userIds", out List<Guid> ids)
            ? (ids, false)
            : (null, request.TooLarge);
    }

    /// <summary>
    /// An optional or required string property: absent or JSON null is "not given" (an error only when
    /// <paramref name="required"/>); anything but a string is a format error; <c>""</c> only where
    /// <paramref name="allowEmpty"/>.
    /// </summary>
    private static bool TryGetText(JsonElement body, string name, bool required, bool allowEmpty, out string? value)
    {
        value = null;
        if (!body.TryGetProperty(name, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return !required;
        }

        if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } text || (!allowEmpty && text.Length == 0))
        {
            return false;
        }

        value = text;
        return true;
    }

    /// <summary>An optional boolean property (absent or JSON null: not given).</summary>
    private static bool TryGetBoolean(JsonElement body, string name, out bool? value)
    {
        value = null;
        if (!body.TryGetProperty(name, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                value = true;
                return true;
            case JsonValueKind.False:
                value = false;
                return true;
            default:
                return false;
        }
    }

    /// <summary>The problem answer of a failed use case.</summary>
    private static ProblemHttpResult Problem<T>(HttpContext context, TeamOutcome<T> outcome)
        where T : class => outcome.Status switch
        {
            ConversationOutcomeStatus.BadRequest => ChatProblems.BadRequest(),
            ConversationOutcomeStatus.Forbidden => ChatProblems.Forbidden(),
            ConversationOutcomeStatus.NotFound => ChatProblems.NotFound(),
            ConversationOutcomeStatus.LimitExceeded => ChatProblems.LimitExceeded(),
            ConversationOutcomeStatus.RateLimited => ChatProblems.RateLimited(context, outcome.RetryAfter),
            ConversationOutcomeStatus.BodyTooLarge => ChatProblems.BodyTooLarge(),
            ConversationOutcomeStatus.Conflict => ChannelNameConflict(),
            _ => throw new InvalidOperationException($"No problem answer for {outcome.Status}."),
        };

    /// <summary>
    /// M4 (T16): <c>409 conflict</c>, the channel name clash (docs/protocol.md "Kanal adı tekilliği (T16)"): the fixed body
    /// of the code (title "Conflict"), never anything of the clashing channel.
    /// </summary>
    private static ProblemHttpResult ChannelNameConflict() =>
        ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.Conflict, "Conflict");
}
