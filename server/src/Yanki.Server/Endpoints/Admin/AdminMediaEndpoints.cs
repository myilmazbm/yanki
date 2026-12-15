using System.Buffers.Text;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Media;
using Yanki.Data;
using Yanki.Identity.Authorization;
using Yanki.Media.Nodes;
using Yanki.Server.Endpoints.Calls;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Admin;

/// <summary>
/// M5 (docs/protocol.md "Medya ve push yönetimi (M5)"; docs/m5-plan.md §1.1, M3 K10): the admin panel's reads of the
/// media nodes with their health, the live calls with their participants and the state of push, under
/// <c>/api/v1/admin</c>, mapped on the admin group of <see cref="AdminM3Endpoints"/> (session, an
/// <see cref="AuthzAction"/>, the admin API's problem body). Ownership: routes, signatures and metadata frozen by
/// m5-contracts with the OpenAPI document; the bodies and <see cref="AdminMediaEndpointServices"/> are m5-admin-media's.
/// No answer carries a key, a token, a subscription's address, a meeting's title or secret. Read-only: nothing here ends
/// a call or changes push.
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
    // Every configured node by name (the media module's registry, this node's last probe: never the cluster's opinion),
    // with the live calls placed on it and their seated participants from SQL (IX_calls_live_node). A node that is not
    // healthy after a probe carries the closed reason of that probe (P47 b); a healthy node and one never probed carry none.
    internal static async Task<Results<Ok<AdminMediaNodesResponse>, ProblemHttpResult>> ListMediaNodesAsync(
        [FromServices] AdminMediaEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (services.Store is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        IReadOnlyList<MediaNodeHealth> health = services.Rooms?.Health ?? [];
        if (health.Count == 0)
        {
            return TypedResults.Ok(new AdminMediaNodesResponse([]));
        }

        try
        {
            IReadOnlyDictionary<string, (int Rooms, int Participants)> counts = await store.ReadNodeCountsAsync(cancellationToken);
            return TypedResults.Ok(new AdminMediaNodesResponse(
                [.. health.Select(node =>
                {
                    (int rooms, int participants) = counts.TryGetValue(node.NodeName, out (int, int) found) ? found : (0, 0);
                    return new AdminMediaNodeDto(
                        node.NodeName,
                        node.Healthy,
                        rooms,
                        participants,
                        node.CheckedAt?.ToUniversalTime(),
                        services.FailureOf(node));
                })]));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/media/nodes", ex);
        }
    }

    /// <summary>The live calls.</summary>
    // `limit` 1–200 (default 50), `cursor` opaque: newest first by id (the creation order), IX_calls_state.
    internal static async Task<Results<Ok<AdminLiveCallsResponse>, ProblemHttpResult>> ListLiveCallsAsync(
        [FromQuery] string? limit,
        [FromQuery] string? cursor,
        [FromServices] AdminMediaEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (!AdminM3Http.TryParseLimit(limit, AdminMediaEndpointServices.DefaultCallPage, AdminMediaEndpointServices.MaxCallPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 200.");
        }

        if (!AdminMediaEndpointServices.TryDecodeCallCursor(cursor, out Guid? before))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (services.Store is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            AdminLiveCallPage page = await store.ReadLiveCallsAsync(before, pageSize, cancellationToken);
            return TypedResults.Ok(new AdminLiveCallsResponse(
                [.. page.Calls.Select(static call => new AdminLiveCallDto(
                    call.Id,
                    CallHttp.Kind(call.Kind),
                    CallHttp.State(call.State),
                    CallHttp.Utc(call.StartedAt),
                    [.. call.Participants.Select(static p => new AdminCallParticipantDto(
                        p.UserId,
                        CallHttp.SeatState(p.State),
                        CallHttp.Role(p.Role),
                        p.State == CallParticipantState.Removed ? p.RemovedBy : null))],
                    call.ConversationId,
                    call.Node))],
                page.NextBefore is { } next ? AdminMediaEndpointServices.EncodeCallCursor(next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/media/calls", ex);
        }
    }

    /// <summary>The state of push.</summary>
    // This node's settings (every inner node carries the same Yanki:Push) and two counts from SQL.
    internal static async Task<Results<Ok<AdminPushStateDto>, ProblemHttpResult>> GetPushStateAsync(
        [FromServices] AdminMediaEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (services.Store is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            (long devices, long subscriptions) = await store.ReadPushCountsAsync(cancellationToken);
            PushOptions push = services.Push;
            return TypedResults.Ok(new AdminPushStateDto(
                push.Enabled,
                push.Enabled && push.DirectSend,
                (int)Math.Min(devices, int.MaxValue),
                (int)Math.Min(subscriptions, int.MaxValue)));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/push", ex);
        }
    }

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
/// signature (m5-admin-media). Singleton. Optional dependencies: a host without SQL answers <c>501</c>; a host without the
/// media module has no configured media node.
/// </summary>
public sealed class AdminMediaEndpointServices
{
    /// <summary>The live calls' default page.</summary>
    internal const int DefaultCallPage = 50;

    /// <summary>The live calls' largest page.</summary>
    internal const int MaxCallPage = 200;

    private const string CallCursorPrefix = "v|";

    /// <summary>Builds the services from what the host registered.</summary>
    public AdminMediaEndpointServices(
        TimeProvider time,
        ILogger<AdminMediaEndpointServices> logger,
        IOptions<PushOptions>? push = null,
        SqlConnectionSource? connections = null,
        IMediaRooms? rooms = null,
        MediaNodeRegistry? nodes = null)
    {
        ArgumentNullException.ThrowIfNull(time);
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Push = push?.Value ?? new PushOptions();
        Store = connections is null ? null : new AdminMediaStore(connections);
        Rooms = rooms;
        Nodes = nodes;
        UnavailableGate = new LogRateGate(DataFailureLog.Interval, time);
    }

    /// <summary>The log of these endpoints.</summary>
    public ILogger Logger { get; }

    /// <summary>This node's <c>Yanki:Push</c>.</summary>
    public PushOptions Push { get; }

    /// <summary>The media module (the configured nodes and this node's last probe of each); null without it.</summary>
    public IMediaRooms? Rooms { get; }

    /// <summary>The media module's node registry (the reason of a node's last failed probe); null without it.</summary>
    public MediaNodeRegistry? Nodes { get; }

    /// <summary>The SQL of the reads; null without a database.</summary>
    internal AdminMediaStore? Store { get; }

    /// <summary>One line per second for the 503s of these endpoints together.</summary>
    public LogRateGate UnavailableGate { get; }

    /// <summary>Answers a transient backend failure: logs why (rate-limited; ids never) and returns <c>503</c>.</summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return AdminM3Http.Unavailable();
    }

    /// <summary>
    /// Why <paramref name="node"/> is not healthy (P47 b): the closed reason the registry keeps for its last failed probe,
    /// for a node that is not healthy and was probed; null for a healthy node (even one whose last single probe failed:
    /// it is healthy until a second failure), for one never probed, and without the registry. Never an address or text.
    /// </summary>
    internal AdminMediaNodeFailureDto? FailureOf(MediaNodeHealth node) =>
        node.Healthy || node.CheckedAt is null || Nodes?.LastFailure(node.NodeName) is not { } failure
            ? null
            : failure switch
            {
                MediaNodeFailure.Unreachable => AdminMediaNodeFailureDto.Unreachable,
                MediaNodeFailure.KeyRefused => AdminMediaNodeFailureDto.KeyRefused,
                MediaNodeFailure.KeyMissing => AdminMediaNodeFailureDto.KeyMissing,
                MediaNodeFailure.ServerError => AdminMediaNodeFailureDto.ServerError,
                MediaNodeFailure.NotLiveKit => AdminMediaNodeFailureDto.NotLiveKit,
                _ => null,
            };

    /// <summary>The live calls' cursor after <paramref name="lastId"/> (unpadded base64url, opaque to the panel).</summary>
    internal static string EncodeCallCursor(Guid lastId) =>
        Base64Url.EncodeToString(Encoding.ASCII.GetBytes(CallCursorPrefix + lastId.ToString("N")));

    /// <summary>Reads a cursor of <see cref="EncodeCallCursor"/>; null text is the first page.</summary>
    internal static bool TryDecodeCallCursor(string? text, out Guid? lastId)
    {
        lastId = null;
        if (text is null)
        {
            return true;
        }

        if (text.Length is 0 or > 64 || !Base64Url.IsValid(text))
        {
            return false;
        }

        string decoded = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(text));
        if (!decoded.StartsWith(CallCursorPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(decoded.AsSpan(CallCursorPrefix.Length), "N", out Guid id))
        {
            return false;
        }

        lastId = id;
        return true;
    }
}

/// <summary>M5: the answer of <c>GET /api/v1/admin/media/nodes</c>.</summary>
/// <param name="Nodes">Every configured media node, by name.</param>
public sealed record AdminMediaNodesResponse(IReadOnlyList<AdminMediaNodeDto> Nodes);

/// <summary>M5 (T6): one configured media node as the cluster sees it.</summary>
/// <param name="Name">The node's configured name.</param>
/// <param name="Healthy">The last health probe of the answering node succeeded.</param>
/// <param name="Rooms">Live calls placed on the node (our records), a JSON number.</param>
/// <param name="Participants">Joined participants of those calls (our records), a JSON number.</param>
/// <param name="CheckedAt">When the answering node last probed it; omitted when never.</param>
/// <param name="Failure">Why the answering node's last probe failed, for a node that is not healthy and was probed; omitted otherwise (a closed set, the names of the server's log and <c>yanki doctor</c>).</param>
public sealed record AdminMediaNodeDto(
    string Name,
    bool Healthy,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Rooms,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Participants,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CheckedAt = null,
    [property: JsonConverter(typeof(AdminMediaNodeFailureConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdminMediaNodeFailureDto? Failure = null);

/// <summary>M5 (P47 b): why a media node's last probe failed, the names the server's log, metric and <c>yanki doctor</c> use.</summary>
public enum AdminMediaNodeFailureDto
{
    /// <summary><c>unreachable</c>: no connection, or no answer in time.</summary>
    [JsonStringEnumMemberName("unreachable")]
    Unreachable = 0,

    /// <summary><c>key_refused</c>: the node answered our key with 401 or 403.</summary>
    [JsonStringEnumMemberName("key_refused")]
    KeyRefused = 1,

    /// <summary><c>key_missing</c>: no key is set for the node, or it cannot be read on the answering node.</summary>
    [JsonStringEnumMemberName("key_missing")]
    KeyMissing = 2,

    /// <summary><c>server_error</c>: the node answered with a server error.</summary>
    [JsonStringEnumMemberName("server_error")]
    ServerError = 3,

    /// <summary><c>not_livekit</c>: the address answered, but not as LiveKit's room service (a wrong port or path, or another server).</summary>
    [JsonStringEnumMemberName("not_livekit")]
    NotLiveKit = 4,
}

/// <summary>The names of <see cref="AdminMediaNodeFailureDto"/>; integers are refused.</summary>
public sealed class AdminMediaNodeFailureConverter() : JsonStringEnumConverter<AdminMediaNodeFailureDto>(namingPolicy: null, allowIntegerValues: false);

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
    IReadOnlyList<AdminCallParticipantDto> Participants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Node = null);

/// <summary>
/// M5 (T5, T9, P47 b): one participant row as the admin panel sees it: the row the people's own call answers carry
/// (<see cref="CallParticipantDto"/>) and, on a removed row only, who removed the person. That field is the
/// administrator's alone: the shared participant record does not carry it.
/// </summary>
/// <param name="UserId">The person.</param>
/// <param name="State">Their participant state.</param>
/// <param name="Role">Their role.</param>
/// <param name="RemovedBy">Who removed them (a host or cohost); present only when the state is <c>…_REMOVED</c>.</param>
public sealed record AdminCallParticipantDto(
    Guid UserId,
    [property: JsonConverter(typeof(CallParticipantStateConverter))] CallParticipantStateDto State,
    [property: JsonConverter(typeof(ChatEnumConverter<CallRoleDto>))] CallRoleDto Role,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RemovedBy = null);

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
