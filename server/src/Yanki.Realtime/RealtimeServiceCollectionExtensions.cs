using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Hosting;
using Yanki.Realtime.Hub.Delivery;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Realtime.Sessions;

namespace Yanki.Realtime;

/// <summary>
/// Registers the realtime WebSocket module. Pair with
/// <see cref="RealtimeEndpointRouteBuilderExtensions.MapYankiRealtime"/> and
/// <c>app.UseWebSockets()</c>.
/// </summary>
public static class RealtimeServiceCollectionExtensions
{
    /// <summary>
    /// Adds the realtime module, binding <see cref="RealtimeOptions"/> from the
    /// <c>Yanki:Realtime</c> configuration section and validating it at startup.
    /// </summary>
    public static IServiceCollection AddYankiRealtime(this IServiceCollection services, IConfiguration configuration) =>
        AddYankiRealtime(services, configuration, configure: null);

    /// <summary>
    /// Adds the realtime module and applies <paramref name="configure"/> after configuration
    /// binding. Intended for tests and for hosts that pin a value in code.
    /// </summary>
    public static IServiceCollection AddYankiRealtime(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<RealtimeOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        IConfigurationSection section = configuration.GetSection(RealtimeOptions.SectionName);

        OptionsBuilder<RealtimeOptions> optionsBuilder = services.AddOptions<RealtimeOptions>().Bind(section);
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        optionsBuilder
            .ValidateDataAnnotations()
            .Validate(
                static o => o.EphemeralDropThreshold < o.OutboundQueueCapacity,
                "Yanki:Realtime:OutboundQueueCapacity must leave room above the ephemeral drop threshold.")
            .Validate(
                static o => o.ReplayMaxFramesPerConversation <= o.ReplayMaxFramesPerHello,
                "Yanki:Realtime:ReplayMaxFramesPerConversation must not exceed Yanki:Realtime:ReplayMaxFramesPerHello.")
            .Validate(
                static o => o.ReplayPageSize >= o.ReplayMaxFramesPerConversation,
                "Yanki:Realtime:ReplayPageSize must be at least Yanki:Realtime:ReplayMaxFramesPerConversation (T8 round-trip budget).")
            .Validate(
                static o => o.MaxPresenceSubscriptions <= o.MaxPresenceSubscriptionsPerUser,
                "Yanki:Realtime:MaxPresenceSubscriptions must not exceed Yanki:Realtime:MaxPresenceSubscriptionsPerUser.")
            .Validate(
                static o => string.IsNullOrWhiteSpace(o.InstrumentDumpPath) || Path.IsPathFullyQualified(o.InstrumentDumpPath),
                "Yanki:Realtime:InstrumentDumpPath must be a fully qualified file path.")
            .ValidateOnStart();

        // M2 sections the realtime module reads (message limits, mesh); idempotent, the host may add them too.
        services.AddYankiChatOptions(configuration);
        services.AddYankiClusterOptions(configuration);

        // Registration hooks, one per folder and owner (docs/m2-plan.md section 4). They run before the
        // defaults below and register with TryAdd, so a service registered earlier (a test double, another
        // module) wins, and a hook's registration wins over the module default.
        services.AddRealtimeCluster(configuration);
        services.AddRealtimeDelivery(configuration);
        services.AddRealtimeInbound(configuration);

        // Single-node default of the bus: an in-memory network with this node alone (publishes to nobody).
        services.TryAddSingleton<IClusterBus>(static sp =>
            new InMemoryClusterBus(new InMemoryClusterNetwork(), sp.GetRequiredService<INodeInfo>().NodeId));

        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<RealtimeMetrics>();
        services.TryAddSingleton<ConnectionRegistry>();
        services.TryAddSingleton<IConnectionRegistry>(static sp => sp.GetRequiredService<ConnectionRegistry>());
        services.TryAddSingleton<RealtimeConnectionHandler>();

        // Every role: the dump covers the data and chat meters too. Does nothing unless InstrumentDumpPath is set.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, InstrumentDumpService>());
        services.AddHostedServiceForRole<RealtimeSweepService>(NodeRole.Api);
        services.AddHostedServiceForRole<RealtimeDrainService>(NodeRole.Api);

        // TryAdd: a real authenticator (Yanki.Identity, registered with a plain AddSingleton) wins
        // regardless of order. Registered before this call, it makes the TryAdd a no-op; registered
        // afterwards, it is the last registration and therefore the one the container resolves.
        if (ResolveAllowDevTokens(section, configure))
        {
            services.TryAddSingleton<ISessionAuthenticator, DevTokenSessionAuthenticator>();
        }
        else
        {
            services.TryAddSingleton<ISessionAuthenticator, FailClosedSessionAuthenticator>();
        }

        return services;
    }

    private static bool ResolveAllowDevTokens(IConfiguration section, Action<RealtimeOptions>? configure)
    {
        var probe = new RealtimeOptions();
        section.Bind(probe);
        configure?.Invoke(probe);
        return probe.AllowDevTokens;
    }
}
