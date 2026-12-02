using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// Registration hook of the inbound pipeline (m2-hub-inbound owns this file). Called by
/// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, IConfiguration)"/>
/// before the module's defaults.
/// </summary>
/// <remarks>
/// Register every frozen contract with <c>TryAdd*</c>: a test or another module that registered it
/// earlier (the realtime test host's <c>configureServices</c> runs first) must win. The pipeline's only
/// hosted service is the start-up warning about a removed setting (<see cref="RemovedSettingWarning"/>). It
/// resolves the contracts of other packages (<c>IHubDelivery</c>, <c>IChatCommands</c>, <c>IAuthz</c>,
/// <c>IPresenceDirectory</c>, <c>IDeliveryReader</c>) on first use, see
/// <see cref="InboundServices"/>. <see cref="IReplayPausePoints"/> is a test hook and is never registered here.
/// </remarks>
internal static class InboundRegistration
{
    public static IServiceCollection AddRealtimeInbound(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddMetrics();
        services.TryAddSingleton<InboundMetrics>();

        // M3 (m3-wave): the node's one catch-up admission (resume reads, /sync, /changes); disposed with the host, which
        // ends every waiter.
        services.TryAddSingleton(static sp => new CatchUpAdmission(
            sp.GetRequiredService<IOptions<RealtimeOptions>>().Value,
            sp.GetRequiredService<InboundMetrics>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RemovedSettingWarning>());
        services.TryAddSingleton<IInboundFrameHandler, InboundFrameHandler>();
        return services;
    }
}
