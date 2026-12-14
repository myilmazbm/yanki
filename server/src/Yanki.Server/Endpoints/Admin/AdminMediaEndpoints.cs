using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Identity;
using Yanki.Identity.Authorization;
using Yanki.Server.Endpoints.Calls;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Admin;

/// <summary>
/// M5 (docs/protocol.md "Medya ve push yönetimi (M5)"; docs/m5-plan.md §1.1, M3 K10): the admin panel's reads of the
/// media nodes with their health, the live calls with their participants and the state of push, under
/// <c>/api/v1/admin</c>, mapped on the admin group of <see cref="AdminM3Endpoints"/> (session, an
/// <see cref="AuthzAction"/>, the admin API's problem body). Ownership: routes, signatures and metadata frozen by
/// m5-contracts with the OpenAPI document; the bodies and <see cref="AdminMediaEndpointServices"/> are m5-admin-media's
/// (wave 2). Every body answers <c>501</c> until then. No answer carries a key, a token, a subscription's address, a
/// meeting's title or secret.
/// </summary>
public static class AdminMediaEndpoints
{
    /// <summary>Registers <see cref="AdminMediaEndpointServices"/>; called from <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c>.</summary>
    public static IServiceCollection AddYankiAdminMediaEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<AdminMediaEndpointServices>(sp));
        return services;
    }

    /// <summary>Maps the media and push reads on the admin group (called at the end of <see cref="AdminM3Endpoints.MapYankiAdminM3"/>).</summary>
    internal static RouteGroupBuilder MapYankiAdminMedia(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet("/media/nodes", ListMediaNodesAsync)
            .WithName("AdminListMediaNodes")
            .WithSummary("M5: the configured media nodes with their health and their live rooms and participants as this cluster counts them.")
            .Problems()
            .RequireAuthz(AuthzAction.MediaRead);

        group.MapGet("/media/calls", ListLiveCallsAsync)
            .WithName("AdminListLiveCalls")
            .WithSummary("M5: the live calls and meetings with their media node and participants, newest first, paged; never a title or a secret.")
            .Problems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.MediaRead);

        group.MapGet("/push", GetPushStateAsync)
            .WithName("AdminGetPushState")
            .WithSummary("M5: whether push is on, how it leaves the network, and how many devices and subscriptions it serves.")
            .Problems()
            .RequireAuthz(AuthzAction.MediaRead);

        return group;
    }

    /// <summary>The media nodes.</summary>
    // M5: the body is m5-admin-media's.
    internal static Task<Results<Ok<AdminMediaNodesResponse>, ProblemHttpResult>> ListMediaNodesAsync(
        [FromServices] AdminMediaEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<AdminMediaNodesResponse>, ProblemHttpResult>>(AdminM3Http.NotImplemented());

    /// <summary>The live calls.</summary>
    // M5: `limit` 1–200 (default 50), `cursor` opaque; the body is m5-admin-media's.
    internal static Task<Results<Ok<AdminLiveCallsResponse>, ProblemHttpResult>> ListLiveCallsAsync(
        [FromQuery] string? limit,
        [FromQuery] string? cursor,
        [FromServices] AdminMediaEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<AdminLiveCallsResponse>, ProblemHttpResult>>(AdminM3Http.NotImplemented());

    /// <summary>The state of push.</summary>
    // M5: the body is m5-admin-media's.
    internal static Task<Results<Ok<AdminPushStateDto>, ProblemHttpResult>> GetPushStateAsync(
        [FromServices] AdminMediaEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<AdminPushStateDto>, ProblemHttpResult>>(AdminM3Http.NotImplemented());

    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder builder, params int[] statusCodes)
    {
        builder.ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        foreach (int statusCode in statusCodes)
        {
            builder.ProducesProblem(statusCode);
        }

        return builder.ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }
}

/// <summary>
/// Everything the admin media handler bodies depend on, one parameter so that a dependency never changes a frozen
/// signature. m5-admin-media owns this file; empty in wave 0.
/// </summary>
public sealed class AdminMediaEndpointServices;

/// <summary>M5: the answer of <c>GET /api/v1/admin/media/nodes</c>.</summary>
/// <param name="Nodes">Every configured media node, by name.</param>
public sealed record AdminMediaNodesResponse(IReadOnlyList<AdminMediaNodeDto> Nodes);

/// <summary>M5 (T6): one configured media node as the cluster sees it.</summary>
/// <param name="Name">The node's configured name.</param>
/// <param name="Healthy">The last health probe of the answering node succeeded.</param>
/// <param name="Rooms">Live calls placed on the node (our records), a JSON number.</param>
/// <param name="Participants">Joined participants of those calls (our records), a JSON number.</param>
/// <param name="CheckedAt">When the answering node last probed it; omitted when never.</param>
public sealed record AdminMediaNodeDto(
    string Name,
    bool Healthy,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Rooms,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Participants,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CheckedAt = null);

/// <summary>M5: the answer of <c>GET /api/v1/admin/media/calls</c>.</summary>
/// <param name="Calls">Live calls, newest first.</param>
/// <param name="NextCursor">Present when there is a next page.</param>
public sealed record AdminLiveCallsResponse(
    IReadOnlyList<AdminLiveCallDto> Calls,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>M5: one live call as the admin panel sees it (no title, no secret).</summary>
/// <param name="Id">The call (the room's name).</param>
/// <param name="Kind">Its kind.</param>
/// <param name="State">Ringing or active.</param>
/// <param name="StartedAt">When it was started.</param>
/// <param name="Participants">Its participant rows.</param>
/// <param name="ConversationId">Its conversation; omitted for a link meeting.</param>
/// <param name="Node">The media node it is placed on; omitted before placement.</param>
public sealed record AdminLiveCallDto(
    Guid Id,
    [property: JsonConverter(typeof(CallKindConverter))] CallKindDto Kind,
    [property: JsonConverter(typeof(CallStateConverter))] CallStateDto State,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset StartedAt,
    IReadOnlyList<CallParticipantDto> Participants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Node = null);

/// <summary>M5 (T15, K4): the state of push.</summary>
/// <param name="Enabled">Push is on (<c>Yanki:Push</c>).</param>
/// <param name="Direct">Inner nodes send to the push services themselves (the separate switch, off by default) instead of through the relay.</param>
/// <param name="Devices">Registered devices, a JSON number.</param>
/// <param name="Subscriptions">Stored web push subscriptions, a JSON number.</param>
public sealed record AdminPushStateDto(
    bool Enabled,
    bool Direct,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Devices,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Subscriptions);
