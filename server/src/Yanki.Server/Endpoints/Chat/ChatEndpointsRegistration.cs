using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.OpenApi;
using Yanki.Server.Endpoints.Admin;
using Yanki.Server.Endpoints.Calls;
using Yanki.Server.Endpoints.Files;
using Yanki.Server.Endpoints.Media;
using Yanki.Server.Endpoints.Push;
using Yanki.Server.Endpoints.Updates;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// Services of the chat HTTP endpoints. Called from <c>Modules.AddModules</c>. The OpenAPI part is frozen
/// with the document; m2-chat may add registrations of its own handler services here.
/// </summary>
public static class ChatEndpointsRegistration
{
    /// <summary>Registers <see cref="ChatEndpointServices"/> and the int64-as-string schema rule.</summary>
    public static IServiceCollection AddYankiChatEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // A factory, so a host without the data layer still starts (see AddYankiChat); m2-chat's line.
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<ChatEndpointServices>(sp));

        // M4 (m4-contracts): the services of the file, update and admin file routes. Here because Modules.cs is the
        // lead's; the lead may move the three calls there.
        services.AddYankiFileEndpoints();
        services.AddYankiUpdateEndpoints();
        services.AddYankiAdminFileEndpoints();

        // M5 (m5-contracts): the services of the call, push, admin media and media webhook routes, here for the same reason.
        services.AddYankiCallEndpoints();
        services.AddYankiPushEndpoints();
        services.AddYankiAdminMediaEndpoints();
        services.AddYankiMediaWebhookEndpoints();

        // Every problem body on a chat route, whoever writes it (the handlers, the session challenge's empty
        // 401 through UseStatusCodePages, the exception handler's 500), has the protocol's shape. Frozen.
        services.Configure<ProblemDetailsOptions>(static options =>
        {
            Action<ProblemDetailsContext>? previous = options.CustomizeProblemDetails;
            options.CustomizeProblemDetails = context =>
            {
                previous?.Invoke(context);
                ShapeChatProblem(context);
            };
        });

        // Harmless when the host serves no document (outside Development): options nobody reads.
        services.PostConfigure<OpenApiOptions>(YankiOpenApi.DocumentName, static options =>
            options.AddSchemaTransformer(static (schema, context, _) =>
            {
                Int64AsString(schema, context);
                TimestampAsDateTime(schema, context);

                // retryAfterMs is absent except on 429: no default, so generated clients type it optional.
                if (context.JsonPropertyInfo is { } property
                    && property.DeclaringType == typeof(ChatProblem)
                    && property.Name == "retryAfterMs")
                {
                    schema.Default = null;
                }
                return Task.CompletedTask;
            }));

        return services;
    }

    /// <summary>
    /// The chat problem body (docs/protocol.md "Hata eşlemesi") on the chat routes only (<see cref="ChatProblemPrefixes"/>;
    /// the M1 auth and admin bodies stay as they are): exactly
    /// <c>{"title", "status", "code"}</c> plus <c>retryAfterMs</c> where the handler set it, byte-identical per
    /// code. Removes the framework's request-specific and default fields (<c>traceId</c>, <c>type</c>,
    /// <c>detail</c>, <c>instance</c>) and adds the <c>code</c> of the status when the writer set none.
    /// </summary>
    internal static void ShapeChatProblem(ProblemDetailsContext context)
    {
        if (!IsChatRequest(context.HttpContext.Request.Path))
        {
            return;
        }

        ProblemDetails problem = context.ProblemDetails;
        problem.Type = null;
        problem.Detail = null;
        problem.Instance = null;
        problem.Extensions.Remove("traceId");
        if (!problem.Extensions.ContainsKey("code") && CodeFor(problem.Status) is { } code)
        {
            problem.Extensions["code"] = code;
        }
    }

    private static bool IsChatRequest(PathString path)
    {
        foreach (string prefix in ChatProblemPrefixes)
        {
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The routes whose problems have the chat body: M2's <c>/sync</c> and <c>/conversations/**</c>, M3's client
    /// routes (docs/protocol.md "HTTP API (M3)": the M2 rules hold, error bodies included) and M4's upload and update
    /// routes. The admin routes keep the admin API's problem body (docs/admin-api.md).
    /// </summary>
    internal static readonly string[] ChatProblemPrefixes =
    [
        ChatEndpoints.RoutePrefix + "/sync",
        ChatEndpoints.RoutePrefix + "/conversations",
        ChatEndpoints.RoutePrefix + "/teams",
        ChatEndpoints.RoutePrefix + "/channels",
        ChatEndpoints.RoutePrefix + "/users",
        ChatEndpoints.RoutePrefix + "/search",
        ChatEndpoints.RoutePrefix + "/client-errors",

        // M4 (m4-contracts): the upload routes and the desktop update routes (the downloads are below /conversations).
        ChatEndpoints.RoutePrefix + FileEndpoints.UploadsPath,
        UpdateEndpoints.RoutePrefix,

        // M5 (m5-contracts): the call, meeting, device and push routes (a call's start is below /conversations).
        ChatEndpoints.RoutePrefix + CallEndpoints.CallsPath,
        ChatEndpoints.RoutePrefix + CallEndpoints.MeetingsPath,
        ChatEndpoints.RoutePrefix + PushEndpoints.DevicesPath,
        ChatEndpoints.RoutePrefix + PushEndpoints.PushPath,
    ];

    private static string? CodeFor(int? status) => status switch
    {
        StatusCodes.Status400BadRequest => ChatProblems.Codes.BadRequest,
        StatusCodes.Status401Unauthorized => ChatProblems.Codes.Unauthenticated,
        StatusCodes.Status403Forbidden => ChatProblems.Codes.Forbidden,
        StatusCodes.Status404NotFound => ChatProblems.Codes.NotFound,
        // Framework answers (routing, body binding, Kestrel's body size limit): every chat error body carries
        // a protocol code (docs/protocol.md "Hata eşlemesi"). Lead decision N1.
        StatusCodes.Status405MethodNotAllowed => ChatProblems.Codes.BadRequest,
        StatusCodes.Status413PayloadTooLarge => ChatProblems.Codes.LimitExceeded,
        StatusCodes.Status415UnsupportedMediaType => ChatProblems.Codes.BadRequest,
        StatusCodes.Status409Conflict => ChatProblems.Codes.Conflict,
        StatusCodes.Status422UnprocessableEntity => ChatProblems.Codes.LimitExceeded,
        StatusCodes.Status429TooManyRequests => ChatProblems.Codes.RateLimited,
        StatusCodes.Status500InternalServerError => ChatProblems.Codes.Internal,
        StatusCodes.Status503ServiceUnavailable => ChatProblems.Codes.Unavailable,
        _ => null,
    };

    /// <summary>
    /// A time written by <see cref="ChatTimestampConverter"/> is documented as <c>{"type": "string", "format":
    /// "date-time"}</c> (nullable where the property is); the schema exporter cannot see through a custom
    /// converter on its own.
    /// </summary>
    internal static void TimestampAsDateTime(OpenApiSchema schema, OpenApiSchemaTransformerContext context)
    {
        if (context.JsonPropertyInfo is not { } property
            || property.AttributeProvider?.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonConverterAttribute), inherit: false)
                is not { } attributes
            || !attributes.OfType<System.Text.Json.Serialization.JsonConverterAttribute>().Any(static a => a.ConverterType == typeof(ChatTimestampConverter)))
        {
            return;
        }

        schema.Type = property.PropertyType == typeof(DateTimeOffset?) ? JsonSchemaType.String | JsonSchemaType.Null : JsonSchemaType.String;
        schema.Format = "date-time";
    }

    /// <summary>
    /// An int64 the chat API writes as a string (<see cref="ChatJson.LongAsString"/>) is documented as
    /// <c>{"type": "string", "format": "int64", "pattern": …}</c>, so generated clients type it as a string.
    /// </summary>
    internal static void Int64AsString(OpenApiSchema schema, OpenApiSchemaTransformerContext context)
    {
        if (context.JsonPropertyInfo is not { } property
            || (property.PropertyType != typeof(long) && property.PropertyType != typeof(long?))
            || property.NumberHandling is not { } handling
            || !handling.HasFlag(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString))
        {
            return;
        }

        schema.Type = JsonSchemaType.String;
        schema.Format = "int64";
        schema.Pattern = "^-?(?:0|[1-9][0-9]*)$";
    }
}
