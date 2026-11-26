using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity.Authorization;

namespace Yanki.Identity.Admin;

/// <summary>
/// The identity admin endpoints under <c>/api/v1/admin</c> (docs/admin-api.md). Every endpoint needs a
/// session and an <see cref="AuthzAction"/> that <see cref="IAuthz"/> grants; both are checked by the
/// authorization middleware before anything is bound or run. The group additionally refuses any
/// endpoint that was mapped without naming its action, so a forgotten <c>RequireAuthz</c> denies.
/// </summary>
internal static class AdminEndpoints
{
    public const string Tag = "admin";

    public static void Map(RouteGroupBuilder group)
    {
        group.RequireSession();
        group.AddEndpointFilter(RefuseWithoutAuthzAction);
        group.WithTags(Tag);

        group.MapGet("/identity-sources", ListSources)
            .WithName("AdminListIdentitySources")
            .Problems()
            .RequireAuthz(AuthzAction.IdentitySourcesRead);

        group.MapGet("/identity-sources/{id:guid}", GetSource)
            .WithName("AdminGetIdentitySource")
            .Problems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.IdentitySourcesRead);

        group.MapPost("/identity-sources", CreateSource)
            .WithName("AdminCreateIdentitySource")
            .Problems(StatusCodes.Status409Conflict)
            .RequireAuthz(AuthzAction.IdentitySourcesWrite);

        group.MapPut("/identity-sources/{id:guid}", UpdateSource)
            .WithName("AdminUpdateIdentitySource")
            .Problems(StatusCodes.Status404NotFound, StatusCodes.Status409Conflict)
            .RequireAuthz(AuthzAction.IdentitySourcesWrite);

        group.MapDelete("/identity-sources/{id:guid}", DeleteSource)
            .WithName("AdminDeleteIdentitySource")
            .Problems(StatusCodes.Status404NotFound, StatusCodes.Status409Conflict)
            .RequireAuthz(AuthzAction.IdentitySourcesWrite);

        group.MapPost("/identity-sources/{id:guid}/sync", RequestSync)
            .WithName("AdminRequestDirectorySync")
            .Problems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.DirectorySyncTrigger);

        group.MapGet("/users/{userId:guid}/sessions", ListSessions)
            .WithName("AdminListUserSessions")
            .Problems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.SessionsRead);

        group.MapDelete("/users/{userId:guid}/sessions", RevokeUserSessions)
            .WithName("AdminRevokeUserSessions")
            .Problems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.SessionsRevoke);

        group.MapDelete("/sessions/{sessionId:guid}", RevokeSession)
            .WithName("AdminRevokeSession")
            .Problems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.SessionsRevoke);
    }

    /// <summary>Documents 401 and 403 (every endpoint) and <paramref name="statusCodes"/> as problem responses.</summary>
    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder builder, params int[] statusCodes)
    {
        builder.ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        foreach (int statusCode in statusCodes)
        {
            builder.ProducesProblem(statusCode);
        }

        return builder;
    }

    private static ValueTask<object?> RefuseWithoutAuthzAction(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AuthzActionMetadata>() is null
            ? ValueTask.FromResult<object?>(Forbidden())
            : next(context);

    private static async Task<Ok<IReadOnlyList<IdentitySourceResponse>>> ListSources(
        [FromServices] IdentitySourceAdmin sources,
        CancellationToken cancellationToken) =>
        TypedResults.Ok(await sources.ListAsync(cancellationToken));

    private static async Task<Results<Ok<IdentitySourceResponse>, ProblemHttpResult>> GetSource(
        Guid id,
        [FromServices] IdentitySourceAdmin sources,
        CancellationToken cancellationToken) =>
        await sources.GetAsync(id, cancellationToken) is { } source ? TypedResults.Ok(source) : NotFound();

    private static async Task<Results<Created<IdentitySourceResponse>, ValidationProblem, ProblemHttpResult>> CreateSource(
        CreateIdentitySourceRequest request,
        HttpContext context,
        [FromServices] IdentitySourceAdmin sources,
        CancellationToken cancellationToken)
    {
        AdminResult<IdentitySourceResponse> result = await sources.CreateAsync(Actor(context), request, cancellationToken);
        return result.Outcome switch
        {
            AdminOutcome.Ok => TypedResults.Created(
                $"{IdentityEndpointRouteBuilderExtensions.AdminRoutePrefix}/identity-sources/{result.Value!.Id:D}",
                result.Value),
            AdminOutcome.Invalid => TypedResults.ValidationProblem(result.Errors!),
            _ => Conflict(result.Detail),
        };
    }

    private static async Task<Results<Ok<IdentitySourceResponse>, ValidationProblem, ProblemHttpResult>> UpdateSource(
        Guid id,
        UpdateIdentitySourceRequest request,
        HttpContext context,
        [FromServices] IdentitySourceAdmin sources,
        CancellationToken cancellationToken)
    {
        AdminResult<IdentitySourceResponse> result = await sources.UpdateAsync(Actor(context), id, request, cancellationToken);
        return result.Outcome switch
        {
            AdminOutcome.Ok => TypedResults.Ok(result.Value!),
            AdminOutcome.Invalid => TypedResults.ValidationProblem(result.Errors!),
            AdminOutcome.NotFound => NotFound(),
            _ => Conflict(result.Detail),
        };
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteSource(
        Guid id,
        HttpContext context,
        [FromServices] IdentitySourceAdmin sources,
        CancellationToken cancellationToken)
    {
        AdminResult<bool> result = await sources.DeleteAsync(Actor(context), id, cancellationToken);
        return result.Outcome switch
        {
            AdminOutcome.Ok => TypedResults.NoContent(),
            AdminOutcome.NotFound => NotFound(),
            _ => Conflict(result.Detail),
        };
    }

    private static async Task<Results<Accepted<SyncRequestedResponse>, ProblemHttpResult>> RequestSync(
        Guid id,
        HttpContext context,
        [FromServices] SessionAdmin admin,
        [FromServices] IDirectorySyncTrigger trigger,
        CancellationToken cancellationToken) =>
        await admin.RequestSyncAsync(Actor(context), trigger, id, cancellationToken) is { } jobId
            ? TypedResults.Accepted((string?)null, new SyncRequestedResponse(jobId))
            : NotFound();

    private static async Task<Results<Ok<IReadOnlyList<SessionResponse>>, ProblemHttpResult>> ListSessions(
        Guid userId,
        [FromServices] SessionAdmin admin,
        CancellationToken cancellationToken) =>
        await admin.ListAsync(userId, cancellationToken) is { } sessions ? TypedResults.Ok(sessions) : NotFound();

    private static async Task<Results<Ok<SessionsRevokedResponse>, ProblemHttpResult>> RevokeUserSessions(
        Guid userId,
        HttpContext context,
        [FromServices] SessionAdmin admin,
        [FromServices] ISessionRevoker revoker,
        CancellationToken cancellationToken) =>
        await admin.RevokeUserSessionsAsync(Actor(context), revoker, userId, cancellationToken) is { } revoked
            ? TypedResults.Ok(new SessionsRevokedResponse(revoked))
            : NotFound();

    /// <summary>Idempotent: an already revoked session answers 204 too, without a new audit row.</summary>
    private static async Task<Results<NoContent, ProblemHttpResult>> RevokeSession(
        Guid sessionId,
        HttpContext context,
        [FromServices] SessionAdmin admin,
        [FromServices] ISessionRevoker revoker,
        CancellationToken cancellationToken) =>
        await admin.RevokeSessionAsync(Actor(context), revoker, sessionId, cancellationToken) is null
            ? NotFound()
            : TypedResults.NoContent();

    /// <summary>The acting administrator: the session's user id and the client address (audit only, never logged).</summary>
    private static AdminActor Actor(HttpContext context) => new(
        context.GetSessionPrincipal()?.UserId,
        context.Connection.RemoteIpAddress?.ToString());

    private static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult Conflict(string? detail) =>
        TypedResults.Problem(detail: detail, statusCode: StatusCodes.Status409Conflict);

    private static ProblemHttpResult Forbidden() => TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden);
}
