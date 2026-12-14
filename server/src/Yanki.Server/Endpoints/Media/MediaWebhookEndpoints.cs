using System.Buffers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Calls;
using Yanki.Media.Webhook;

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
    // signature or digest that does not verify; 404 for a node name that is not configured. The body is m5-livekit's:
    // the raw body is read whole (at most MediaWebhookReceiver.MaxBodyBytes; the digest is over its exact bytes), checked
    // and queued by the receiver, and answered at once without a body. Nothing of the request is logged here.
    internal static async Task<IResult> ReceiveAsync(
        string node,
        HttpContext context,
        [FromServices] MediaWebhookEndpointServices services,
        CancellationToken cancellationToken)
    {
        MediaWebhookReceiver? receiver = services.Receiver;
        if (receiver is null)
        {
            // The media module is not registered on this host (the product registers it on every node, Modules.AddModules;
            // a test host may leave it out).
            return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!CallContract.IsMediaNodeName(node))
        {
            return TypedResults.StatusCode(StatusCodes.Status404NotFound);
        }

        byte[]? body = await ReadBodyAsync(context.Request, cancellationToken);
        if (body is null)
        {
            return TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        string? authorization = context.Request.Headers.Authorization.Count == 1 ? context.Request.Headers.Authorization[0] : null;
        MediaWebhookVerdict verdict = await receiver.ReceiveAsync(node, authorization, body, cancellationToken);
        return TypedResults.StatusCode((int)verdict);
    }

    /// <summary>The whole body, or null when it is longer than the receiver takes.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > MediaWebhookReceiver.MaxBodyBytes)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>(request.ContentLength is { } length ? (int)Math.Max(length, 1) : 4096);
        while (true)
        {
            int read = await request.Body.ReadAsync(buffer.GetMemory(4096), cancellationToken);
            if (read == 0)
            {
                return buffer.WrittenSpan.ToArray();
            }

            buffer.Advance(read);
            if (buffer.WrittenCount > MediaWebhookReceiver.MaxBodyBytes)
            {
                return null;
            }
        }
    }
}

/// <summary>
/// Everything the webhook body depends on, one parameter so that a dependency never changes the route's signature.
/// m5-livekit owns this class: the receiver of the media module (<c>AddYankiMedia</c>), resolved once; null on a node
/// where the module is not registered (the route then answers 503 and LiveKit retries).
/// </summary>
public sealed class MediaWebhookEndpointServices(IServiceProvider services)
{
    private readonly Lazy<MediaWebhookReceiver?> _receiver = new(services.GetService<MediaWebhookReceiver>);

    /// <summary>The receiver, or null when the media module is not registered.</summary>
    internal MediaWebhookReceiver? Receiver => _receiver.Value;
}
