using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Push;

/// <summary>
/// The M5 device and push routes (docs/protocol.md "Cihazlar ve web push (T15)"): register a device (sets the session's
/// device), put and remove the session's web push subscription, and the read a service worker makes to word a
/// notification. Ownership: the routes, handler signatures, result unions and endpoint metadata are frozen by m5-contracts
/// (they produce the committed OpenAPI document); the bodies and <see cref="PushEndpointServices"/> are m5-push-core's.
/// Every body answers <c>501 not_implemented</c> until then. Errors are chat problems with the M5 codes ("Push hata
/// kodları (M5)"). Nothing of a subscription (address, keys) is logged.
/// </summary>
public static class PushEndpoints
{
    /// <summary>OpenAPI tag of the device and push endpoints.</summary>
    public const string Tag = "push";

    /// <summary>The device route's prefix (below <see cref="ChatEndpoints.RoutePrefix"/>).</summary>
    public const string DevicesPath = "/devices";

    /// <summary>The push routes' prefix (below <see cref="ChatEndpoints.RoutePrefix"/>).</summary>
    public const string PushPath = "/push";

    /// <summary>Registers <see cref="PushEndpointServices"/>; called from <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c>.</summary>
    public static IServiceCollection AddYankiPushEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<PushEndpointServices>(sp));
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
    // M5 (T15 b): the body is m5-push-core's (the store is m5-schema's).
    internal static Task<Results<Created<DeviceResponse>, Ok<DeviceResponse>, ProblemHttpResult>> RegisterDeviceAsync(
        string id,
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Created<DeviceResponse>, Ok<DeviceResponse>, ProblemHttpResult>>(
            context.GetSessionPrincipal() is null ? ChatProblems.Unauthenticated() : ChatProblems.NotImplemented());

    /// <summary>Stores a web push subscription.</summary>
    // M5 (T15 b, e): the body is m5-push-core's.
    internal static Task<Results<Created<EmptyResponse>, Ok<EmptyResponse>, ProblemHttpResult>> PutWebPushSubscriptionAsync(
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Created<EmptyResponse>, Ok<EmptyResponse>, ProblemHttpResult>>(
            context.GetSessionPrincipal() is null ? ChatProblems.Unauthenticated() : ChatProblems.NotImplemented());

    /// <summary>Removes the session's web push subscriptions.</summary>
    // M5 (T15 b): the body is m5-push-core's.
    internal static Task<Results<NoContent, ProblemHttpResult>> DeleteWebPushSubscriptionsAsync(
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<NoContent, ProblemHttpResult>>(
            context.GetSessionPrincipal() is null ? ChatProblems.Unauthenticated() : ChatProblems.NotImplemented());

    /// <summary>What a push's notification shows.</summary>
    // M5 (T15 d): the body is m5-push-core's.
    internal static Task<Results<Ok<PushNotificationDto>, ProblemHttpResult>> GetNotificationAsync(
        HttpContext context,
        [FromServices] PushEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<PushNotificationDto>, ProblemHttpResult>>(
            context.GetSessionPrincipal() is null ? ChatProblems.Unauthenticated() : ChatProblems.NotImplemented());
}

/// <summary>
/// Everything the device and push handler bodies depend on, injected as one parameter so that adding a dependency never
/// changes a frozen handler signature. m5-push-core owns this file. Singleton, registered by
/// <see cref="PushEndpoints.AddYankiPushEndpoints"/>; empty in wave 0.
/// </summary>
public sealed class PushEndpointServices;
