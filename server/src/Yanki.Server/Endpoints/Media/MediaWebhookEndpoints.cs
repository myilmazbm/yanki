using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Yanki.Server.Endpoints.Media;

/// <summary>
/// M5 (docs/protocol.md "Medya webhook'u (T4, T5, T6)"): the route a media node's LiveKit posts its webhook events to,
/// <c>POST /internal/livekit/webhook/{node}</c> with the node's configured name. Not a client endpoint: no session (the
/// body is LiveKit's, its authentication the vendor's signature with the node's own key and the body's SHA-256), not in the
/// OpenAPI document, never called by a client; the source address is not a condition. Ownership: the route frozen by
/// m5-contracts; the body and <see cref="MediaWebhookEndpointServices"/> are m5-livekit's. Answers <c>501</c> until then.
/// The body is never logged (it names users and rooms) and neither is the Authorization header.
/// </summary>
public static class MediaWebhookEndpoints
{
    /// <summary>The route's prefix; the node's configured name follows it.</summary>
    public const string RoutePrefix = "/internal/livekit/webhook";

    /// <summary>Registers <see cref="MediaWebhookEndpointServices"/>; called from <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c>.</summary>
    public static IServiceCollection AddYankiMediaWebhookEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<MediaWebhookEndpointServices>(sp));
        return services;
    }

    /// <summary>Maps the webhook route, anonymous and outside the document.</summary>
    public static RouteHandlerBuilder MapYankiMediaWebhook(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapPost(RoutePrefix + "/{node}", ReceiveAsync)
            .WithName("MediaWebhook")
            .AllowAnonymous()
            .ExcludeFromDescription();
    }

    /// <summary>One webhook event of a media node.</summary>
    // M5 (T4, T5, T6): 200 for an event taken (or a repeat, or one of another room or node, which is ignored); 401 for a
    // signature or digest that does not verify; 404 for a node name that is not configured. The body is m5-livekit's.
    internal static Task<IResult> ReceiveAsync(
        string node,
        HttpContext context,
        [FromServices] MediaWebhookEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<IResult>(TypedResults.StatusCode(StatusCodes.Status501NotImplemented));
}

/// <summary>
/// Everything the webhook body depends on, one parameter so that a dependency never changes the route's signature.
/// m5-livekit owns this file; empty in wave 0.
/// </summary>
public sealed class MediaWebhookEndpointServices;
