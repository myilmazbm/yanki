using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Operations;
using Yanki.Core.Search;
using Yanki.Core.Sessions;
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
/// <see cref="AdminM3EndpointServices"/> and docs/admin-api.md are m3-admin-api's. Problems keep the admin API's body
/// (RFC 9457, docs/admin-api.md). Order in every body: query and body format (400), then path ids (404), then the
/// implementation (501 when it is not registered, or registered without this member yet: the interface's default body
/// throws NotSupportedException), then the read or write (503 on a transient failure). K11 (a): no
/// answer carries message content, a private channel's member list or a private channel's topic (P20 b, e). Every
/// moderation write passes the acting admin with the client address for its audit row (P20 d).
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
            .WithSummary("M3: the loss audit rows of one UTC day, paged.")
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

        group.MapGet("/teams/{teamId}/members", ListMembersAsync)
            .WithName("AdminListMembers")
            .WithSummary("M3: the members of a team, or of one public channel of it (never a private channel's), paged.")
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

        // M4 (m4-contracts): the file policy and file lists on the same group (AdminFileEndpoints).
        group.MapYankiAdminFiles();

        // M5 (m5-contracts): the media and push reads on the same group (AdminMediaEndpoints).
        group.MapYankiAdminMedia();

        return group;
    }

    /// <summary>Live nodes.</summary>
    // Heartbeat within IClusterNodeRegistry.DefaultMaxAge, by node id; bounded by the cluster size. (Summaries of the
    // handlers are the frozen OpenAPI summaries: notes go in comments.)
    internal static async Task<Results<Ok<AdminNodesResponse>, ProblemHttpResult>> ListNodesAsync(
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (services.Nodes is not { } nodes)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            IReadOnlyList<ClusterNodeInfo> alive = await nodes.ListAliveAsync(cancellationToken: cancellationToken);
            return TypedResults.Ok(new AdminNodesResponse(alive.Select(AdminM3Http.ToDto).ToList()));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/nodes", ex);
        }
        catch (DbException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The registry is M0 code and reports SQL failures as they come; for the panel that is the same 503.
            services.Logger.NodeListFailed(ex.GetType().Name);
            return AdminM3Http.Unavailable();
        }
    }

    /// <summary>Search index state.</summary>
    // Every search node, by node id; bounded by the cluster size.
    internal static async Task<Results<Ok<AdminSearchStatusResponse>, ProblemHttpResult>> GetSearchStatusAsync(
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (services.SearchStatus is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            IReadOnlyList<SearchNodeStatus> rows = await store.ReadAllAsync(cancellationToken);
            return TypedResults.Ok(new AdminSearchStatusResponse(rows.Select(AdminM3Http.ToDto).ToList()));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/search/status", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/search/status");
        }
    }

    /// <summary>Query: <c>name</c> (repeatable, at least one), <c>from</c>, <c>to</c> (RFC 3339), <c>limit</c>.</summary>
    internal static async Task<Results<Ok<AdminMetricsResponse>, ProblemHttpResult>> ReadMetricsAsync(
        [FromQuery(Name = "name")] string[]? name,
        string? from,
        string? to,
        string? limit,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        string[] names = (name ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length == 0 || names.Length > AdminM3Http.MaxMetricNames
            || names.Any(static n => n.Length == 0 || n.Length > AdminM3Http.MaxMetricNameLength))
        {
            return AdminM3Http.BadRequest("name: one to 20 series names of at most 64 characters.");
        }

        if (!AdminM3Http.TryParseWindow(from, to, services.Time.GetUtcNow(), out DateTime fromUtc, out DateTime toUtc))
        {
            return AdminM3Http.BadRequest("from, to: RFC 3339 times with an offset, from before to, at most 31 days apart.");
        }

        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultMetricRows, AdminM3Http.MaxMetricRows, out int rows))
        {
            return AdminM3Http.BadRequest("limit: 1 to 10000.");
        }

        if (services.Operations is not { } operations)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            IReadOnlyList<MetricRow> read = await operations.ReadMetricsAsync(names, fromUtc, toUtc, rows, cancellationToken);
            return TypedResults.Ok(new AdminMetricsResponse(read.Take(rows).Select(AdminM3Http.ToDto).ToList()));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/metrics", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/metrics");
        }
    }

    /// <summary>Query: <c>from</c>, <c>to</c>.</summary>
    internal static async Task<Results<Ok<AdminMetricNamesResponse>, ProblemHttpResult>> ReadMetricNamesAsync(
        string? from,
        string? to,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (!AdminM3Http.TryParseWindow(from, to, services.Time.GetUtcNow(), out DateTime fromUtc, out DateTime toUtc))
        {
            return AdminM3Http.BadRequest("from, to: RFC 3339 times with an offset, from before to, at most 31 days apart.");
        }

        if (services.Operations is not { } operations)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            IReadOnlyList<string> names = await operations.ReadMetricNamesAsync(fromUtc, toUtc, cancellationToken);
            return TypedResults.Ok(new AdminMetricNamesResponse(names));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/metrics/names", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/metrics/names");
        }
    }

    /// <summary>Query: <c>kind</c>, <c>from</c>, <c>to</c>, <c>limit</c>, <c>cursor</c>.</summary>
    internal static async Task<Results<Ok<AdminClientErrorsResponse>, ProblemHttpResult>> ReadClientErrorsAsync(
        string? kind,
        string? from,
        string? to,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (kind is not null && !ClientErrorKinds.All.Contains(kind, StringComparer.Ordinal))
        {
            return AdminM3Http.BadRequest("kind: one of the client error kinds.");
        }

        if (!AdminM3Http.TryParseOptionalTime(from, out DateTime? fromUtc)
            || !AdminM3Http.TryParseOptionalTime(to, out DateTime? toUtc)
            || (fromUtc is { } f && toUtc is { } t && f >= t))
        {
            return AdminM3Http.BadRequest("from, to: RFC 3339 times with an offset, from before to.");
        }

        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultPage, AdminM3Http.MaxPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 500.");
        }

        if (!AdminM3Http.TryDecodeClientError(cursor, out ClientErrorPosition? before))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (services.Operations is not { } operations)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            ClientErrorPage page = await operations.ReadClientErrorsAsync(new ClientErrorFilter(kind, fromUtc, toUtc, before), pageSize, cancellationToken);
            return TypedResults.Ok(new AdminClientErrorsResponse(
                page.Errors.Take(pageSize).Select(AdminM3Http.ToDto).ToList(),
                page.Next is { } next ? AdminM3Http.EncodeClientError(next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/client-errors", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/client-errors");
        }
    }

    /// <summary>Query: <c>day</c> (<c>YYYY-MM-DD</c>, UTC), <c>limit</c>, <c>cursor</c>.</summary>
    // Absent day = the cursor's day, or without a cursor today on the server's clock. limit 1-500, default 100; by session
    // id, a keyset page (P20 a).
    internal static async Task<Results<Ok<AdminLossAuditResponse>, ProblemHttpResult>> ReadLossAuditAsync(
        string? day,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        DateOnly? requested = null;
        if (day is not null)
        {
            if (!AdminM3Http.TryParseDay(day, out DateOnly parsed))
            {
                return AdminM3Http.BadRequest("day: a UTC day as YYYY-MM-DD.");
            }

            requested = parsed;
        }

        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultPage, AdminM3Http.MaxPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 500.");
        }

        if (!AdminM3Http.TryDecodeLossAudit(cursor, out DateOnly? cursorDay, out LossAuditPosition? after)
            || (requested is { } named && cursorDay is { } bound && named != bound))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        DateOnly date = requested ?? cursorDay ?? DateOnly.FromDateTime(services.Time.GetUtcNow().UtcDateTime);

        if (services.Operations is not { } operations)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            LossAuditPage page = await operations.ReadLossAuditAsync(date, after, pageSize, cancellationToken);
            return TypedResults.Ok(new AdminLossAuditResponse(
                date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                services.LossAuditEnabled,
                page.Rows.Take(pageSize).Select(AdminM3Http.ToDto).ToList(),
                page.Next is { } next ? AdminM3Http.EncodeLossAudit(date, next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/loss-audit", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/loss-audit");
        }
    }

    /// <summary>Query: <c>action</c> (prefix), <c>targetType</c>, <c>targetId</c>, <c>limit</c>, <c>cursor</c>.</summary>
    // targetId only with targetType.
    internal static async Task<Results<Ok<AdminAuditLogResponse>, ProblemHttpResult>> ReadAuditLogAsync(
        string? action,
        string? targetType,
        string? targetId,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (action is { Length: 0 or > AdminM3Http.MaxActionLength }
            || targetType is { Length: 0 or > AdminM3Http.MaxTargetLength }
            || targetId is { Length: 0 or > AdminM3Http.MaxTargetLength }
            || (targetId is not null && targetType is null))
        {
            return AdminM3Http.BadRequest("action, targetType, targetId: non-empty, bounded; targetId needs targetType.");
        }

        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultPage, AdminM3Http.MaxPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 500.");
        }

        if (!AdminM3Http.TryDecodeAudit(cursor, out AuditLogPosition? before))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (services.Operations is not { } operations)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            AuditLogPage page = await operations.ReadAuditLogAsync(new AuditLogFilter(action, targetType, targetId, before), pageSize, cancellationToken);
            return TypedResults.Ok(new AdminAuditLogResponse(
                page.Rows.Take(pageSize).Select(AdminM3Http.ToDto).ToList(),
                page.Next is { } next ? AdminM3Http.EncodeAudit(next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/audit-log", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/audit-log");
        }
    }

    /// <summary>Query: <c>state</c>, <c>limit</c>, <c>cursor</c>.</summary>
    internal static async Task<Results<Ok<AdminJobsResponse>, ProblemHttpResult>> ReadJobsAsync(
        string? state,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        JobState? only = null;
        if (state is not null)
        {
            if (!AdminM3Http.TryParseJobState(state, out JobState parsed))
            {
                return AdminM3Http.BadRequest("state: pending, running, succeeded, dead or cancelled.");
            }

            only = parsed;
        }

        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultPage, AdminM3Http.MaxPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 500.");
        }

        if (!AdminM3Http.TryDecodeJob(cursor, out Guid? beforeId))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (services.Operations is not { } operations)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            JobPage page = await operations.ReadJobsAsync(only, beforeId, pageSize, cancellationToken);
            return TypedResults.Ok(new AdminJobsResponse(
                page.Jobs.Take(pageSize).Select(AdminM3Http.ToDto).ToList(),
                page.NextBeforeId is { } next ? AdminM3Http.EncodeJob(next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/jobs", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/jobs");
        }
    }

    /// <summary>Query: <c>limit</c>, <c>cursor</c>.</summary>
    // limit 1-200, default 100.
    internal static async Task<Results<Ok<AdminTeamsResponse>, ProblemHttpResult>> ListTeamsAsync(
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultTeamPage, AdminM3Http.MaxTeamPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 200.");
        }

        if (!AdminM3Http.TryDecodeTeam(cursor, out AdminTeamCursor? after))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (services.Moderation is not { } moderation)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            AdminTeamPage page = await moderation.ListTeamsAsync(after, pageSize, cancellationToken);
            return TypedResults.Ok(new AdminTeamsResponse(
                page.Teams.Take(pageSize).Select(AdminM3Http.ToDto).ToList(),
                page.Next is { } next ? AdminM3Http.EncodeTeam(next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/teams", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/teams");
        }
    }

    /// <summary>Query: <c>limit</c>, <c>cursor</c>.</summary>
    // limit 1-200, default 100. Never content and never a member list (K11 a).
    internal static async Task<Results<Ok<AdminChannelsResponse>, ProblemHttpResult>> ListTeamChannelsAsync(
        string teamId,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultTeamPage, AdminM3Http.MaxTeamPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 200.");
        }

        if (!AdminM3Http.TryDecodeChannel(cursor, out ChannelListCursor? after))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (!ChatHttp.TryParseId(teamId, out Guid team))
        {
            return AdminM3Http.NotFound();
        }

        if (services.Moderation is not { } moderation)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            if (await moderation.ListChannelsAsync(team, after, pageSize, cancellationToken) is not { } page)
            {
                return AdminM3Http.NotFound();
            }

            return TypedResults.Ok(new AdminChannelsResponse(
                page.Channels.Take(pageSize).Select(AdminM3Http.ToAdminDto).ToList(),
                page.Next is { } next ? AdminM3Http.EncodeChannel(next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/teams/{teamId}/channels", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/teams/{teamId}/channels");
        }
    }

    /// <summary>Query: <c>channelId</c>, <c>limit</c>, <c>cursor</c>.</summary>
    // P20 (b): without channelId the team's members (team roles); with it, the members of that public channel of the team
    // (stored channel roles). A private channel's list stays closed (K11 a): 403 with the fixed refusal text, which tells
    // nothing the channel listing does not (its visibility is shown there). limit 1-1000, default 500 (the member-facing
    // team list's), by the canonical user id string.
    internal static async Task<Results<Ok<AdminMembersResponse>, ProblemHttpResult>> ListMembersAsync(
        string teamId,
        string? channelId,
        string? limit,
        string? cursor,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        Guid? channel = null;
        if (channelId is not null)
        {
            if (!ChatHttp.TryParseId(channelId, out Guid parsed))
            {
                return AdminM3Http.BadRequest("channelId: a channel id.");
            }

            channel = parsed;
        }

        if (!AdminM3Http.TryParseLimit(limit, TeamsOptions.MemberPageDefaultLimit, TeamsOptions.MemberPageMaxLimit, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 1000.");
        }

        // The documented order: a malformed cursor is 400 before the path id (404); the cursor's binding to the team and
        // the scope is checked once the path id is parsed (still 400).
        if (!AdminM3Http.TryDecodeMembers(cursor, out MembersCursor? position))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (!ChatHttp.TryParseId(teamId, out Guid team))
        {
            return AdminM3Http.NotFound();
        }

        if (!AdminM3Http.IsBoundTo(position, team, channel))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        Guid? after = position?.AfterUserId;

        if (services.Moderation is not { } moderation)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            AdminMemberPage page = await moderation.ListMembersAsync(team, channel, after, pageSize, cancellationToken);
            return page.Status switch
            {
                AdminMemberListStatus.Ok => TypedResults.Ok(new AdminMembersResponse(
                    page.Members.Take(pageSize).Select(AdminM3Http.ToDto).ToList(),
                    page.NextAfterUserId is { } next ? AdminM3Http.EncodeMembers(team, channel, next) : null)),
                AdminMemberListStatus.Private => AdminM3Http.Refused(),
                _ => AdminM3Http.NotFound(),
            };
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/teams/{teamId}/members", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("GET /api/v1/admin/teams/{teamId}/members");
        }
    }

    /// <summary>Archives or unarchives a channel.</summary>
    // Body: {"archived": true | false}.
    internal static async Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> SetChannelArchivedAsync(
        string id,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return AdminM3Http.NotFound();
        }

        bool archived;
        ChatHttp.RequestBody body = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (body.Document)
        {
            if (body.Document is not { } document
                || !document.RootElement.TryGetProperty("archived", out JsonElement value)
                || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return AdminM3Http.BadRequest("Body: {\"archived\": true | false}.");
            }

            archived = value.GetBoolean();
        }

        if (!ChatHttp.TryParseId(id, out Guid channel))
        {
            return AdminM3Http.NotFound();
        }

        if (services.Moderation is not { } moderation)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            ModerationResult result = await moderation.SetChannelArchivedAsync(Actor(context, principal), channel, archived, cancellationToken);
            return services.Moderated(ModerationActions.ChannelArchive, result.Status);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PUT /api/v1/admin/channels/{id}/archived", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("PUT /api/v1/admin/channels/{id}/archived");
        }
    }

    /// <summary>Removes a channel member.</summary>
    internal static async Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> RemoveChannelMemberAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal
            || !ChatHttp.TryParseId(id, out Guid channel)
            || !ChatHttp.TryParseId(userId, out Guid user))
        {
            return AdminM3Http.NotFound();
        }

        if (services.Moderation is not { } moderation)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            ModerationResult result = await moderation.RemoveChannelMemberAsync(Actor(context, principal), channel, user, cancellationToken);
            return services.Moderated(ModerationActions.ChannelMemberRemove, result.Status);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("DELETE /api/v1/admin/channels/{id}/members/{userId}", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("DELETE /api/v1/admin/channels/{id}/members/{userId}");
        }
    }

    /// <summary>Removes a team member.</summary>
    // And every channel membership of the team.
    internal static async Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> RemoveTeamMemberAsync(
        string teamId,
        string userId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal
            || !ChatHttp.TryParseId(teamId, out Guid team)
            || !ChatHttp.TryParseId(userId, out Guid user))
        {
            return AdminM3Http.NotFound();
        }

        if (services.Moderation is not { } moderation)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            ModerationResult result = await moderation.RemoveTeamMemberAsync(Actor(context, principal), team, user, cancellationToken);
            return services.Moderated(ModerationActions.TeamMemberRemove, result.Status);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("DELETE /api/v1/admin/teams/{teamId}/members/{userId}", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("DELETE /api/v1/admin/teams/{teamId}/members/{userId}");
        }
    }

    /// <summary>Assigns a team owner.</summary>
    // Body: {"userId": "<id>"}.
    internal static async Task<Results<Ok<EmptyResponse>, ProblemHttpResult>> AssignTeamOwnerAsync(
        string teamId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return AdminM3Http.NotFound();
        }

        Guid user;
        ChatHttp.RequestBody body = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (body.Document)
        {
            if (body.Document is not { } document || !ChatHttp.TryGetId(document.RootElement, "userId", out user))
            {
                return AdminM3Http.BadRequest("Body: {\"userId\": \"<user id>\"}.");
            }
        }

        if (!ChatHttp.TryParseId(teamId, out Guid team))
        {
            return AdminM3Http.NotFound();
        }

        if (services.Moderation is not { } moderation)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            ModerationResult result = await moderation.AssignTeamOwnerAsync(Actor(context, principal), team, user, cancellationToken);
            return services.Moderated(ModerationActions.TeamOwnerAssign, result.Status);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PUT /api/v1/admin/teams/{teamId}/owner", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("PUT /api/v1/admin/teams/{teamId}/owner");
        }
    }

    /// <summary>Removes a message.</summary>
    // As the org admin: the use case writes the audit row; the answer is only the rev.
    internal static async Task<Results<Ok<AdminMessageRemovedResponse>, ProblemHttpResult>> RemoveMessageAsync(
        string id,
        string messageId,
        HttpContext context,
        [FromServices] AdminM3EndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal
            || !ChatHttp.TryParseId(id, out Guid conversation)
            || !ChatHttp.TryParseId(messageId, out Guid message))
        {
            return AdminM3Http.NotFound();
        }

        if (services.Chat is not { } chat)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            DeleteOutcome outcome = await chat.RemoveAsOrgAdminAsync(Actor(context, principal), conversation, message, cancellationToken);
            services.Logger.MessageRemoved(outcome.Status);
            switch (outcome.Status)
            {
                case ChatCommandStatus.Ok:
                    return TypedResults.Ok(new AdminMessageRemovedResponse(outcome.Rev));
                case ChatCommandStatus.NotFound:
                    return AdminM3Http.NotFound();
                case ChatCommandStatus.Forbidden:
                    return AdminM3Http.Refused();
                case ChatCommandStatus.RateLimited:
                    context.Response.Headers.RetryAfter = Math.Max(1L, (long)Math.Ceiling(outcome.RetryAfter.TotalSeconds))
                        .ToString(CultureInfo.InvariantCulture);
                    return AdminM3Http.Unavailable();
                default:
                    throw new InvalidOperationException($"The admin message removal answered {outcome.Status}, which it never should.");
            }
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("DELETE /api/v1/admin/conversations/{id}/messages/{messageId}", ex);
        }
        catch (NotSupportedException) when (!cancellationToken.IsCancellationRequested)
        {
            return services.NotImplemented("DELETE /api/v1/admin/conversations/{id}/messages/{messageId}");
        }
    }

    /// <summary>
    /// The acting administrator of a moderation write (P20 d, as M1's <c>AdminActor</c>): the session's user and the
    /// request's client address after the forwarded headers, for the audit row only (never logged).
    /// </summary>
    private static ModerationActor Actor(HttpContext context, SessionPrincipal principal) =>
        new(principal.UserId, context.Connection.RemoteIpAddress?.ToString());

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
}

/// <summary>
/// Everything the M3 admin bodies depend on (one parameter, so a new dependency never changes a frozen signature).
/// Singleton. The data interfaces are written by other packages (m3-ops, m3-search-node, m3-teams, m3-chat) and are
/// optional here: a route whose implementation is not registered, or is registered but still has the interface's
/// default body for the member the route calls, answers <c>501 not_implemented</c> (after its own 400 checks), so a
/// host without them starts and the gap is visible, never a 500.
/// </summary>
public sealed class AdminM3EndpointServices(
    TimeProvider time,
    ILogger<AdminM3EndpointServices> logger,
    IClusterNodeRegistry? nodes = null,
    IOperationsReader? operations = null,
    ISearchNodeStatusStore? searchStatus = null,
    ITeamModeration? moderation = null,
    IChatCommands? chat = null,
    ILossAuditRecorder? lossAudit = null)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the admin endpoints.</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The node list (M0's registry).</summary>
    public IClusterNodeRegistry? Nodes { get; } = nodes;

    /// <summary>Metrics, client errors, loss audit, audit log and jobs (m3-ops).</summary>
    public IOperationsReader? Operations { get; } = operations;

    /// <summary>The search nodes' rows (m3-search-node).</summary>
    public ISearchNodeStatusStore? SearchStatus { get; } = searchStatus;

    /// <summary>Team and channel moderation (m3-teams).</summary>
    public ITeamModeration? Moderation { get; } = moderation;

    /// <summary>The admin message removal (m3-chat).</summary>
    public IChatCommands? Chat { get; } = chat;

    /// <summary>Whether the loss audit is on on this node (<c>AdminLossAuditResponse.Enabled</c>).</summary>
    public bool LossAuditEnabled { get; } = lossAudit?.Enabled ?? false;

    /// <summary>One line per second for the 503s of all admin endpoints together.</summary>
    public LogRateGate UnavailableGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>Answers a transient backend failure: logs why (rate-limited; ids and texts never) and returns <c>503</c>.</summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return AdminM3Http.Unavailable();
    }

    /// <summary>
    /// Answers a registered implementation that does not have this member yet (the interface's default body throws
    /// <see cref="NotSupportedException"/> until its package lands): logs the route template and returns <c>501</c>, the
    /// same answer as an unregistered interface, so the gap is visible and never a 500.
    /// </summary>
    internal ProblemHttpResult NotImplemented(string site)
    {
        Logger.RouteNotImplemented(site);
        return AdminM3Http.NotImplemented();
    }

    /// <summary>
    /// Maps a moderation outcome onto the answer: changed or nothing to change → <c>200 {}</c>; no such target or an
    /// unknown user → <c>404</c> (one body); refused by the store's rule → <c>403</c>. The audit row is the store's,
    /// written in the write's own transaction (docs/data-model.md, <c>audit_logs</c>); nothing changed, no row.
    /// </summary>
    internal Results<Ok<EmptyResponse>, ProblemHttpResult> Moderated(string action, TeamOutcomeStatus status)
    {
        Logger.Moderated(action, status);
        return status switch
        {
            TeamOutcomeStatus.Changed or TeamOutcomeStatus.NoChange => TypedResults.Ok(new EmptyResponse()),
            TeamOutcomeStatus.NotFound or TeamOutcomeStatus.UnknownUser or TeamOutcomeStatus.CreatorNotMember or TeamOutcomeStatus.Absent =>
                AdminM3Http.NotFound(),
            TeamOutcomeStatus.Forbidden => AdminM3Http.Refused(),
            _ => throw new InvalidOperationException($"A moderation write answered {status}, which it never should."),
        };
    }
}

/// <summary>Fixed names of the moderation writes in log lines (a closed set; never an id).</summary>
internal static class ModerationActions
{
    public const string ChannelArchive = "channel.archived";
    public const string ChannelMemberRemove = "channel.member_remove";
    public const string TeamMemberRemove = "team.member_remove";
    public const string TeamOwnerAssign = "team.owner_assign";
}

/// <summary>The log lines of the admin endpoints (3900–3999). No id, name, text or user-conversation pair.</summary>
internal static partial class AdminM3Log
{
    [LoggerMessage(EventId = YankiLogEventIds.AdminFirst, Level = LogLevel.Information,
        Message = "Admin moderation {Action} answered {Outcome}.")]
    public static partial void Moderated(this ILogger logger, string action, TeamOutcomeStatus outcome);

    [LoggerMessage(EventId = YankiLogEventIds.AdminFirst + 2, Level = LogLevel.Information,
        Message = "Admin moderation message.remove answered {Outcome}.")]
    public static partial void MessageRemoved(this ILogger logger, ChatCommandStatus outcome);

    [LoggerMessage(EventId = YankiLogEventIds.AdminFirst + 1, Level = LogLevel.Warning,
        Message = "Admin node list: the registry failed ({ExceptionType}), answered 503.")]
    public static partial void NodeListFailed(this ILogger logger, string exceptionType);

    [LoggerMessage(EventId = YankiLogEventIds.AdminFirst + 3, Level = LogLevel.Warning,
        Message = "Admin route {Site}: its implementation does not have this member yet, answered 501.")]
    public static partial void RouteNotImplemented(this ILogger logger, string site);
}

/// <summary>Services of the M3 admin endpoints; called once from <c>Modules.AddModules</c>.</summary>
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
