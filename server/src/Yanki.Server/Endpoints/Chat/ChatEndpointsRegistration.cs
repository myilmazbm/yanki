using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.OpenApi;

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

        services.TryAddSingleton<ChatEndpointServices>();

        // Harmless when the host serves no document (outside Development): options nobody reads.
        services.PostConfigure<OpenApiOptions>(YankiOpenApi.DocumentName, static options =>
            options.AddSchemaTransformer(static (schema, context, _) =>
            {
                Int64AsString(schema, context);
                return Task.CompletedTask;
            }));

        return services;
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
