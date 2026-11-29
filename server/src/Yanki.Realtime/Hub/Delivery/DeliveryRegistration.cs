using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Conversations;
using Yanki.Core.Hosting;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// Registration hook of local delivery (m2-hub-delivery owns this file). Called by
/// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, IConfiguration)"/>
/// before the module's defaults. Registers, with <c>TryAdd*</c> so a test double registered earlier wins:
/// <see cref="IHubDelivery"/>, <see cref="IChatEventSink"/> and <see cref="IClusterReceiver"/> (one
/// <see cref="LocalDelivery"/>), <see cref="IPresenceDirectory"/>, <see cref="IConversationMembership"/>
/// (the member cache), and the role-gated background service (bus subscription, catch-up, sweeps).
/// </summary>
/// <remarks>
/// The data readers (<c>IConversationReader</c>, <c>IDeliveryReader</c>, m2-data) are resolved on first use,
/// so a host without the data module still starts (see <see cref="DeliveryReaders"/>).
/// </remarks>
internal static class DeliveryRegistration
{
    public static IServiceCollection AddRealtimeDelivery(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton<DeliveryMetrics>();
        services.TryAddSingleton<DeliveryReaders>();
        services.TryAddSingleton<MemberCache>();
        services.TryAddSingleton<IConversationMembership>(static sp => sp.GetRequiredService<MemberCache>());
        services.TryAddSingleton<LocalTargets>();
        services.TryAddSingleton<PresenceDirectory>();
        services.TryAddSingleton<IPresenceDirectory>(static sp => sp.GetRequiredService<PresenceDirectory>());
        services.TryAddSingleton<LocalDelivery>();
        services.TryAddSingleton<IHubDelivery>(static sp => sp.GetRequiredService<LocalDelivery>());
        services.TryAddSingleton<IChatEventSink>(static sp => sp.GetRequiredService<LocalDelivery>());
        services.TryAddSingleton<IClusterReceiver>(static sp => sp.GetRequiredService<LocalDelivery>());
        services.TryAddSingleton<CatchUpRunner>();
        services.AddHostedServiceForRole<DeliveryHostedService>(NodeRole.Api);
        return services;
    }
}
