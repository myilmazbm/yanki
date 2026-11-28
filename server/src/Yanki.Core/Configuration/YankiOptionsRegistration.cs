using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Yanki.Core.Configuration;

/// <summary>
/// Binds and validates the M2 option sections that more than one module reads. Each method is
/// idempotent, so every module that needs the options calls it (the realtime module, the chat module,
/// the host) and the order of the calls does not matter.
/// </summary>
public static class YankiOptionsRegistration
{
    /// <summary>Binds <see cref="ChatOptions"/> from <c>Yanki:Chat</c> with startup validation.</summary>
    public static IServiceCollection AddYankiChatOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (services.Any(static d => d.ServiceType == typeof(ChatOptionsMarker)))
        {
            return services;
        }

        services.AddSingleton<ChatOptionsMarker>();
        services.AddOptions<ChatOptions>()
            .Bind(configuration.GetSection(ChatOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        return services;
    }

    /// <summary>Binds <see cref="ClusterOptions"/> from <c>Yanki:Cluster</c> with startup validation.</summary>
    public static IServiceCollection AddYankiClusterOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (services.Any(static d => d.ServiceType == typeof(ClusterOptionsMarker)))
        {
            return services;
        }

        services.AddSingleton<ClusterOptionsMarker>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClusterOptions>, ValidateClusterOptions>());
        services.AddOptions<ClusterOptions>()
            .Bind(configuration.GetSection(ClusterOptions.SectionName))
            .ValidateOnStart();
        return services;
    }

    private sealed class ChatOptionsMarker;

    private sealed class ClusterOptionsMarker;
}
