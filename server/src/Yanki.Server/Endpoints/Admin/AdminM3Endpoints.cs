using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Identity;
using Yanki.Identity;
using Yanki.Identity.Authorization;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Admin;

/// <summary>
/// The M3 admin panel endpoints under <c>/api/v1/admin</c> (K10, K11 a, c): nodes, metrics, client errors, search index
/// status, loss audit result, audit log, jobs, and team and channel moderation. Every endpoint needs a session and an
/// <see cref="AuthzAction"/> that <c>IAuthz</c> grants (org_admin holds them all), checked by the authorization
/// middleware before anything is bound; the group refuses an endpoint mapped without its action, as the M1 admin group
/// does. Ownership: routes, signatures, result unions and metadata frozen by m3-contracts-seams; the bodies,
/// <see cref="AdminM3EndpointServices"/> and docs/admin-api.md are m3-admin-api's. Every body answers
/// <c>501 not_implemented</c> until then. Problems keep the admin API's body (RFC 9457, docs/admin-api.md).
/// </summary>
public static class AdminM3Endpoints
{
    /// <summary>OpenAPI tag of the admin endpoints (the M1 admin endpoints use the same).</summary>
    public const string Tag = "admin";

    /// <summary>Maps the M3 admin endpoints.</summary>
    public static RouteGroupBuilder MapYankiAdminM3(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(IdentityEndpointRouteBuilderExtensions.AdminRoutePrefix);
        group.RequireSession();
        group.AddEndpointFilter(RefuseWithoutAuthzAction);
        group.WithTags(Tag);

        group.MapGet("/nodes", ListNodesAsync)
            .WithName("AdminListNodes")
            .WithSummary("M3: the live nodes with their versions and roles.")
            .AdminProblems()
            .RequireAuthz(AuthzAction.NodesRead);

        group.MapGet("/search/status", GetSearchStatusAsync)
            .WithName("AdminGetSearchStatus")
            .WithSummary("M3: the index state of every search node.")
            .AdminProblems()
            .RequireAuthz(AuthzAction.SearchStatusRead);

        group.MapGet("/metrics", ReadMetricsAsync)
            .WithName("AdminReadMetrics")
            .WithSummary("M3: minute rows of the named series in [from, to).")
            .AdminProblems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.MetricsRead);

        group.MapGet("/metrics/names", ReadMetricNamesAsync)
            .WithName("AdminReadMetricNames")
            .WithSummary("M3: the series names with rows in [from, to).")
            .AdminProblems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.MetricsRead);

        group.MapGet("/client-errors", ReadClientErrorsAsync)
            .WithName("AdminReadClientErrors")
            .WithSummary("M3: client error reports, newest first, paged.")
            .AdminProblems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.ClientErrorsRead);

        group.MapGet("/loss-audit", ReadLossAuditAsync)
            .WithName("AdminReadLossAudit")
            .WithSummary("M3: the loss audit rows of one UTC day.")
            .AdminProblems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.LossAuditRead);

        group.MapGet("/audit-log", ReadAuditLogAsync)
            .WithName("AdminReadAuditLog")
            .WithSummary("M3: audit log rows, newest first, paged.")
            .AdminProblems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.AuditLogRead);

        group.MapGet("/jobs", ReadJobsAsync)
            .WithName("AdminReadJobs")
            .WithSummary("M3: jobs, newest first, paged.")
            .AdminProblems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.JobsRead);

        group.MapGet("/teams", ListTeamsAsync)
            .WithName("AdminListTeams")
            .WithSummary("M3: every team with its owner and member counts, paged.")
            .AdminProblems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.TeamsModerate);

        group.MapGet("/teams/{teamId}/channels", ListTeamChannelsAsync)
            .WithName("AdminListTeamChannels")
            .WithSummary("M3: every channel of a team, private ones included (never their content), paged.")
            .AdminProblems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.TeamsModerate);

        group.MapPut("/channels/{id}/archived", SetChannelArchivedAsync)
            .WithName("AdminSetChannelArchived")
            .WithSummary("M3: archives or unarchives a channel (audited).")
            .Accepts<AdminSetArchivedRequest>("application/json")
            .AdminProblems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.TeamsModerate);

        group.MapDelete("/channels/{id}/members/{userId}", RemoveChannelMemberAsync)
            .WithName("AdminRemoveChannelMember")
            .WithSummary("M3: removes a member from a channel (audited).")
            .AdminProblems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.TeamsModerate);

        group.MapDelete("/teams/{teamId}/members/{userId}", RemoveTeamMemberAsync)
            .WithName("AdminRemoveTeamMember")
            .WithSummary("M3: removes a member from a team and its channels (audited).")
            .AdminProblems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.TeamsModerate);

        group.MapPut("/teams/{teamId}/owner", AssignTeamOwnerAsync)
            .WithName("AdminAssignTeamOwner")
            .WithSummary("M3: makes a user the owner of a team, for an ownerless team (audited).")
            .Accepts<AdminAssignOwnerRequest>("application/json")
            .AdminProblems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.TeamsModerate);

        group.MapDelete("/conversations/{id}/messages/{messageId}", RemoveMessageAsync)
            .WithName("AdminRemoveMessage")
            .WithSummary("M3: removes a message as a moderator delete (audited; the content is never shown).")
            .AdminProblems(StatusCodes.Status404NotFound)
            .RequireAuthz(AuthzAction.TeamsModerate);

        return group;
    }

    /// <summary>Live nodes.</summary>
    internal static Task<Results<Ok<AdminNodesResponse>, ProblemHttpResult>> ListNodesAsync(
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminNodesResponse>>();

    /// <summary>Search index state.</summary>
    internal static Task<Results<Ok<AdminSearchStatusResponse>, ProblemHttpResult>> GetSearchStatusAsync(
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminSearchStatusResponse>>();

    /// <summary>Query: <c>name</c> (repeatable, at least one), <c>from</c>, <c>to</c> (RFC 3339), <c>limit</c>.</summary>
    internal static Task<Results<Ok<AdminMetricsResponse>, ProblemHttpResult>> ReadMetricsAsync(
        [FromQuery(Name = "name")] string[]? name,
        string? from,
        string? to,
        string? limit,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminMetricsResponse>>();

    /// <summary>Query: <c>from</c>, <c>to</c>.</summary>
    internal static Task<Results<Ok<AdminMetricNamesResponse>, ProblemHttpResult>> ReadMetricNamesAsync(
        string? from,
        string? to,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminMetricNamesResponse>>();

    /// <summary>Query: <c>kind</c>, <c>from</c>, <c>to</c>, <c>limit</c>, <c>cursor</c>.</summary>
    internal static Task<Results<Ok<AdminClientErrorsResponse>, ProblemHttpResult>> ReadClientErrorsAsync(
        string? kind,
        string? from,
        string? to,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminClientErrorsResponse>>();

    /// <summary>Query: <c>day</c> (<c>YYYY-MM-DD</c>, UTC).</summary>
    internal static Task<Results<Ok<AdminLossAuditResponse>, ProblemHttpResult>> ReadLossAuditAsync(
        string? day,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminLossAuditResponse>>();

    /// <summary>Query: <c>action</c> (prefix), <c>targetType</c>, <c>targetId</c>, <c>limit</c>, <c>cursor</c>.</summary>
    internal static Task<Results<Ok<AdminAuditLogResponse>, ProblemHttpResult>> ReadAuditLogAsync(
        string? action,
        string? targetType,
        string? targetId,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminAuditLogResponse>>();

    /// <summary>Query: <c>state</c>, <c>limit</c>, <c>cursor</c>.</summary>
    internal static Task<Results<Ok<AdminJobsResponse>, ProblemHttpResult>> ReadJobsAsync(
        string? state,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminJobsResponse>>();

    /// <summary>Query: <c>limit</c>, <c>cursor</c>.</summary>
    internal static Task<Results<Ok<AdminTeamsResponse>, ProblemHttpResult>> ListTeamsAsync(
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminTeamsResponse>>();

    /// <summary>Query: <c>limit</c>, <c>cursor</c>.</summary>
    internal static Task<Results<Ok<AdminChannelsResponse>, ProblemHttpResult>> ListTeamChannelsAsync(
        string teamId,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminChannelsResponse>>();

    /// <summary>Archives or unarchives a channel.</summary>
    internal static Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> SetChannelArchivedAsync(
        string id,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<EmptyResponse>>();

    /// <summary>Removes a channel member.</summary>
    internal static Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> RemoveChannelMemberAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<EmptyResponse>>();

    /// <summary>Removes a team member.</summary>
    internal static Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> RemoveTeamMemberAsync(
        string teamId,
        string userId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<EmptyResponse>>();

    /// <summary>Assigns a team owner.</summary>
    internal static Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> AssignTeamOwnerAsync(
        string teamId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<EmptyResponse>>();

    /// <summary>Removes a message.</summary>
    internal static Task<Results<Ok<AdminMessageRemovedResponse>, ProblemHttpResult>> RemoveMessageAsync(
        string id,
        string messageId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken) => Pending<Ok<AdminMessageRemovedResponse>>();

    /// <summary>Documents 401 and 403 (every admin endpoint), 503 and <paramref name="statusCodes"/> as problem responses.</summary>
    private static RouteHandlerBuilder AdminProblems(this RouteHandlerBuilder builder, params int[] statusCodes)
    {
        builder.ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        foreach (int statusCode in statusCodes)
        {
            builder.ProducesProblem(statusCode);
        }

        return builder.ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static ValueTask<object?> RefuseWithoutAuthzAction(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AuthzActionMetadata>() is null
            ? ValueTask.FromResult<object?>(TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden))
            : next(context);

    /// <summary>The wave-0 answer of a body m3-admin-api has not written yet.</summary>
    private static Task<Results<TOk, ProblemHttpResult>> Pending<TOk>()
        where TOk : IResult =>
        Task.FromResult<Results<TOk, ProblemHttpResult>>(ChatProblems.NotImplemented());
}

/// <summary>
/// Everything the M3 admin bodies depend on (one parameter, so a new dependency never changes a frozen signature).
/// m3-admin-api owns this class and adds what the bodies need (<c>IOperationsReader</c>, <c>ISearchNodeStatusStore</c>,
/// <c>IClusterNodeRegistry</c>, <c>ITeamModeration</c>, <c>IChatCommands</c>). Singleton.
/// </summary>
public sealed class AdminM3EndpointServices(TimeProvider time, ILogger<AdminM3EndpointServices> logger)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the admin endpoints.</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}

/// <summary>Services of the M3 admin endpoints; called once from <c>Modules.AddModules</c>. m3-admin-api owns the body.</summary>
public static class AdminM3EndpointsRegistration
{
    /// <summary>Registers <see cref="AdminM3EndpointServices"/>.</summary>
    public static IServiceCollection AddYankiAdminM3Endpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<AdminM3EndpointServices>(sp));
        return services;
    }
}
