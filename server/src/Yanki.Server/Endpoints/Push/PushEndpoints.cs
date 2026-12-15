using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Push;
using Yanki.Core.Teams;
using Yanki.Identity;
using Yanki.Push;
using Yanki.Push.Notification;
using Yanki.Push.Sender;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Push;

/// <summary>
/// The M5 device and push routes (docs/protocol.md "Cihazlar ve web push (T15)"): register a device (sets the session's
/// device), put and remove the session's web push subscription, and the read a service worker makes to word a
/// notification. Ownership: the routes, handler signatures, result unions and endpoint metadata are frozen by m5-contracts
/// (they produce the committed OpenAPI document); the bodies and <see cref="PushEndpointServices"/> are m5-push-core's.
/// Each body follows the order of checks the protocol gives. Errors are chat problems with the M5 codes ("Push hata
/// kodları (M5)"); a transient database failure is <c>503 unavailable</c>. Nothing of a subscription (address, keys) or
/// of a device's name is logged.
/// </summary>
public static class PushEndpoints
{
    /// <summary>OpenAPI tag of the device and push endpoints.</summary>
    public const string Tag = "push";

    /// <summary>The device route's prefix (below <see cref="ChatEndpoints.RoutePrefix"/>).</summary>
    public const string DevicesPath = "/devices";

    /// <summary>The push routes' prefix (below <see cref="ChatEndpoints.RoutePrefix"/>).</summary>
    public const string PushPath = "/push";

    /// <summary>
    /// Registers <see cref="PushEndpointServices"/> and push itself on this node (<see cref="PushRegistration.AddYankiPush"/>,
    /// with the realtime module's view of connections, <see cref="RealtimePushPresence"/>); called from
    /// <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c>. <c>Modules.AddModules</c> names push on its own line too
    /// (m5-integration); both calls are idempotent, and a test host that composes the chat endpoints alone keeps push.
    /// </summary>
    public static IServiceCollection AddYankiPushEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<PushEndpointServices>(sp));
        services.TryAddSingleton<IPushPresence, RealtimePushPresence>();
        services.AddYankiPush();
        return services;
    }

    /// <summary>Maps the device and push endpoints. Every endpoint requires a session.</summary>
    public static RouteGroupBuilder MapYankiPush(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(ChatEndpoints.RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapPut(DevicesPath + "/{id}", RegisterDeviceAsync)
            .WithName("PushRegisterDevice")
            .WithSummary("M5: registers this installation's device and makes it the session's device (201 new, 200 known; a device of another person moves to the caller).")
            .Accepts<RegisterDeviceRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapPut(PushPath + "/web", PutWebPushSubscriptionAsync)
            .WithName("PushPutWebSubscription")
            .WithSummary("M5: stores the browser's web push subscription for this session and its device (201 new address, 200 an address that was registered).")
            .Accepts<WebPushSubscriptionRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status409Conflict,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapDelete(PushPath + "/web", DeleteWebPushSubscriptionsAsync)
            .WithName("PushDeleteWebSubscriptions")
            .WithSummary("M5: removes every web push subscription of this session (idempotent).")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(StatusCodes.Status429TooManyRequests);

        group.MapPost(PushPath + "/notification", GetNotificationAsync)
            .WithName("PushGetNotification")
            .WithSummary("M5: what the notification of a push shows (called by the service worker; 401 when the session is gone, 404 when the item is not visible).")
            .Accepts<PushNotificationRequest>("application/json")
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        return group;
    }

    /// <summary>Registers a device.</summary>
    // Order: 400, 422, 429, write.
    // M5 (T15 b): the body is m5-push-core's (the store is m5-schema's).
    internal static async Task<Results<Created<DeviceResponse>, Ok<DeviceResponse>, ProblemHttpResult>> RegisterDeviceAsync(
        string id,
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid deviceId))
        {
            return ChatProblems.BadRequest();
        }

        ChatHttp.RequestBody body = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        if (body.TooLarge)
        {
            return ChatProblems.BodyTooLarge();
        }

        using JsonDocument? document = body.Document;
        if (document is null
            || !TryGetString(document.RootElement, "platform", out string? platformName)
            || PushEndpointServices.Platform(platformName) is not { } platform
            || !TryGetString(document.RootElement, "name", out string? name)
            || !TryGetString(document.RootElement, "appVersion", out string? appVersion))
        {
            return ChatProblems.BadRequest();
        }

        if (name.Length is 0 or > PushContract.MaxDeviceNameLength || appVersion.Length is 0 or > PushContract.MaxAppVersionLength)
        {
            return ChatProblems.LimitExceeded();
        }

        if (!services.Management.TryTake(principal.UserId, out TimeSpan retryAfter))
        {
            return ChatProblems.RateLimited(context, retryAfter);
        }

        DeviceRegistrationResult result;
        try
        {
            result = await services.Devices.RegisterAsync(
                new DeviceRegistration(deviceId, principal.UserId, principal.SessionId, (DevicePlatform)platform, name, appVersion, services.Now()),
                cancellationToken);
        }
        catch (Exception ex) when (PushEndpointServices.IsUnavailable(ex))
        {
            return ChatProblems.Unavailable();
        }

        var response = new DeviceResponse(new DeviceDto(deviceId, platform, name, appVersion));
        return result switch
        {
            DeviceRegistrationResult.SessionGone => ChatProblems.Unauthenticated(),
            DeviceRegistrationResult.Created => TypedResults.Created((string?)null, response),
            _ => TypedResults.Ok(response),
        };
    }

    /// <summary>Stores a web push subscription.</summary>
    // Order: 409 push_disabled, 400, 409 device_required, 422, 429, write.
    // M5 (T15 b, e): the body is m5-push-core's.
    internal static async Task<Results<Created<EmptyResponse>, Ok<EmptyResponse>, ProblemHttpResult>> PutWebPushSubscriptionAsync(
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!services.Availability.Enabled)
        {
            return ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.PushDisabled, Conflict);
        }

        ChatHttp.RequestBody body = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        if (body.TooLarge)
        {
            return ChatProblems.BodyTooLarge();
        }

        using JsonDocument? document = body.Document;
        if (document is null
            || !TryGetString(document.RootElement, "endpoint", out string? endpoint)
            || !PushContract.IsEndpoint(endpoint)
            || !TryGetString(document.RootElement, "p256dh", out string? p256dhText)
            || !PushContract.TryDecodeP256dh(p256dhText, out byte[] p256dh)
            || !TryGetString(document.RootElement, "auth", out string? authText)
            || !PushContract.TryDecodeAuthSecret(authText, out byte[] auth))
        {
            return ChatProblems.BadRequest();
        }

        try
        {
            if (!await services.SessionDevices.HasDeviceAsync(principal.SessionId, principal.UserId, cancellationToken))
            {
                return ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.DeviceRequired, Conflict);
            }

            // The address comes from a browser: the organisation's allow-list is checked here and again before every send
            // (and at the relay). Whole labels, https on 443 only.
            if (services.AllowList.Check(new Uri(endpoint)) != PushRefusal.None)
            {
                return ChatProblems.Create(StatusCodes.Status422UnprocessableEntity, ChatProblems.Codes.PushEndpointRefused, ChatProblems.Titles.LimitExceeded);
            }

            if (!services.Management.TryTake(principal.UserId, out TimeSpan retryAfter))
            {
                return ChatProblems.RateLimited(context, retryAfter);
            }

            PushSubscriptionPut put = await services.Subscriptions.PutAsync(
                new PushSubscriptionRegistration(principal.UserId, principal.SessionId, endpoint, p256dh, auth, services.Now()),
                cancellationToken);
            return put switch
            {
                PushSubscriptionPut.SessionGone => ChatProblems.Unauthenticated(),
                PushSubscriptionPut.Created => TypedResults.Created((string?)null, new EmptyResponse()),
                _ => TypedResults.Ok(new EmptyResponse()),
            };
        }
        catch (Exception ex) when (PushEndpointServices.IsUnavailable(ex))
        {
            return ChatProblems.Unavailable();
        }
    }

    /// <summary>Removes the session's web push subscriptions.</summary>
    // M5 (T15 b): the body is m5-push-core's.
    internal static async Task<Results<NoContent, ProblemHttpResult>> DeleteWebPushSubscriptionsAsync(
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!services.Management.TryTake(principal.UserId, out TimeSpan retryAfter))
        {
            return ChatProblems.RateLimited(context, retryAfter);
        }

        try
        {
            await services.Subscriptions.RemoveForSessionsAsync([principal.SessionId], cancellationToken);
        }
        catch (Exception ex) when (PushEndpointServices.IsUnavailable(ex))
        {
            return ChatProblems.Unavailable();
        }

        return TypedResults.NoContent();
    }

    /// <summary>What a push's notification shows.</summary>
    // Order: 400, 404, read.
    // M5 (T15 d): the body is m5-push-core's.
    internal static async Task<Results<Ok<PushNotificationDto>, ProblemHttpResult>> GetNotificationAsync(
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        ChatHttp.RequestBody body = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        if (body.TooLarge)
        {
            return ChatProblems.BodyTooLarge();
        }

        using JsonDocument? document = body.Document;
        if (document is null
            || !TryGetString(document.RootElement, "kind", out string? kindName)
            || PushEndpointServices.Kind(kindName) is not { } kind
            || !ChatHttp.TryGetId(document.RootElement, "conversationId", out Guid conversationId)
            || !TryGetOptionalId(document.RootElement, "messageId", out Guid? messageId)
            || !TryGetOptionalId(document.RootElement, "callId", out Guid? callId)
            || (kind == PushPayloadKind.Message ? messageId is null : callId is null))
        {
            return ChatProblems.BadRequest();
        }

        PushNotificationContent? content;
        try
        {
            content = await services.Notifications.ReadAsync(principal.UserId, kind, conversationId, messageId, callId, cancellationToken);
        }
        catch (Exception ex) when (PushEndpointServices.IsUnavailable(ex))
        {
            return ChatProblems.Unavailable();
        }

        if (content is null)
        {
            return ChatProblems.NotFound();
        }

        return TypedResults.Ok(new PushNotificationDto(
            content.Type,
            content.Title,
            content.SenderName,
            content.Text,
            content.AttachmentCount,
            content.MentionNames?.Select(static name => new PushMentionNameDto(name.UserId, name.DisplayName)).ToArray(),
            content.MentionsEveryone));
    }

    private const string Conflict = "Conflict";

    private static bool TryGetString(JsonElement body, string name, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (!body.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString()!;
        return true;
    }

    /// <summary>Absent or null: no id; a string: a valid id; anything else: false (400).</summary>
    private static bool TryGetOptionalId(JsonElement body, string name, out Guid? id)
    {
        id = null;
        if (!body.TryGetProperty(name, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String || !ChatHttp.TryParseId(element.GetString(), out Guid parsed))
        {
            return false;
        }

        id = parsed;
        return true;
    }
}

/// <summary>
/// Everything the device and push handler bodies depend on, injected as one parameter so that adding a dependency never
/// changes a frozen handler signature. m5-push-core owns this file. Singleton, registered by
/// <see cref="PushEndpoints.AddYankiPushEndpoints"/>.
/// </summary>
public sealed class PushEndpointServices(
    IDeviceRegistry devices,
    IPushSubscriptionStore subscriptions,
    SessionDeviceReader sessionDevices,
    PushNotificationReader notifications,
    PushAvailability availability,
    TeamManagementBudget management,
    IOptions<PushOptions> options,
    TimeProvider time)
{
    internal IDeviceRegistry Devices { get; } = devices;

    internal IPushSubscriptionStore Subscriptions { get; } = subscriptions;

    internal SessionDeviceReader SessionDevices { get; } = sessionDevices;

    internal PushNotificationReader Notifications { get; } = notifications;

    internal PushAvailability Availability { get; } = availability;

    /// <summary>The management bucket (P6), shared with the team and settings writes.</summary>
    internal TeamManagementBudget Management { get; } = management;

    internal PushHostAllowList AllowList { get; } = new(options.Value.AllowedHosts ?? []);

    /// <summary>The node's clock, UTC, at the store's precision.</summary>
    internal DateTime Now()
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    /// <summary>A transient backend failure: answered <c>503 unavailable</c>.</summary>
    internal static bool IsUnavailable(Exception exception) =>
        exception is Core.Data.DataUnavailableException or SqlException;

    /// <summary>The platform a client names (the stored set without <c>unknown</c>), or null.</summary>
    internal static DevicePlatformDto? Platform(string name) => name switch
    {
        "web" => DevicePlatformDto.Web,
        "windows" => DevicePlatformDto.Windows,
        "mac-os" => DevicePlatformDto.MacOs,
        "linux" => DevicePlatformDto.Linux,
        "android" => DevicePlatformDto.Android,
        "ios" => DevicePlatformDto.Ios,
        _ => null,
    };

    /// <summary>The payload kind a service worker names, or null.</summary>
    internal static PushPayloadKind? Kind(string name) => name switch
    {
        PushContract.KindMessage => PushPayloadKind.Message,
        PushContract.KindMissedCall => PushPayloadKind.MissedCall,
        PushContract.KindIncomingCall => PushPayloadKind.IncomingCall,
        _ => null,
    };
}
