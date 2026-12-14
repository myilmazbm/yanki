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

    /// <summary>M3: binds <see cref="TeamsOptions"/> from <c>Yanki:Teams</c> with startup validation.</summary>
    public static IServiceCollection AddYankiTeamsOptions(this IServiceCollection services, IConfiguration configuration) =>
        AddAnnotated<TeamsOptions>(services, configuration, TeamsOptions.SectionName);

    /// <summary>M3: binds <see cref="UserDirectoryOptions"/> from <c>Yanki:Users</c> with startup validation.</summary>
    public static IServiceCollection AddYankiUserDirectoryOptions(this IServiceCollection services, IConfiguration configuration) =>
        AddAnnotated<UserDirectoryOptions>(services, configuration, UserDirectoryOptions.SectionName);

    /// <summary>M3: binds <see cref="SearchOptions"/> from <c>Yanki:Search</c> with startup validation (the index directory must be fully qualified).</summary>
    public static IServiceCollection AddYankiSearchOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SearchOptions>, ValidateSearchOptions>());
        return AddAnnotated<SearchOptions>(services, configuration, SearchOptions.SectionName);
    }

    /// <summary>M3: binds <see cref="OperationsOptions"/> from <c>Yanki:Operations</c> with startup validation.</summary>
    public static IServiceCollection AddYankiOperationsOptions(this IServiceCollection services, IConfiguration configuration) =>
        AddAnnotated<OperationsOptions>(services, configuration, OperationsOptions.SectionName);

    /// <summary>M4: binds <see cref="FilesOptions"/> from <c>Yanki:Files</c> with startup validation (<see cref="ValidateFilesOptions"/>).</summary>
    public static IServiceCollection AddYankiFilesOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FilesOptions>, ValidateFilesOptions>());
        return AddAnnotated<FilesOptions>(services, configuration, FilesOptions.SectionName);
    }

    /// <summary>M5: binds <see cref="MediaOptions"/> from <c>Yanki:Media</c> with startup validation (<see cref="ValidateMediaOptions"/>).</summary>
    public static IServiceCollection AddYankiMediaOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MediaOptions>, ValidateMediaOptions>());
        return AddAnnotated<MediaOptions>(services, configuration, MediaOptions.SectionName);
    }

    /// <summary>M5: binds <see cref="PushOptions"/> from <c>Yanki:Push</c> with startup validation (<see cref="ValidatePushOptions"/>).</summary>
    public static IServiceCollection AddYankiPushOptions(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PushOptions>, ValidatePushOptions>());
        return AddAnnotated<PushOptions>(services, configuration, PushOptions.SectionName);
    }

    private static IServiceCollection AddAnnotated<TOptions>(IServiceCollection services, IConfiguration configuration, string section)
        where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (services.Any(static d => d.ServiceType == typeof(OptionsMarker<TOptions>)))
        {
            return services;
        }

        services.AddSingleton<OptionsMarker<TOptions>>();
        services.AddOptions<TOptions>()
            .Bind(configuration.GetSection(section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        return services;
    }

    private sealed class OptionsMarker<TOptions>;

    private sealed class ChatOptionsMarker;

    private sealed class ClusterOptionsMarker;
}
