using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Realtime.Hub.Delivery;

/// <summary>
/// Registration hook of local delivery (m2-hub-delivery owns this file). Called by
/// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, IConfiguration)"/>
/// before the module's defaults. Delivery registers here, with <c>TryAdd*</c>:
/// <c>Yanki.Realtime.Contracts.IHubDelivery</c>, <c>IPresenceDirectory</c>, <c>IClusterReceiver</c>,
/// <c>Yanki.Core.Conversations.IChatEventSink</c> and <c>Yanki.Core.Conversations.IConversationMembership</c>;
/// hosted services through <c>AddHostedServiceForRole</c> with <c>NodeRole.Api</c>.
/// </summary>
/// <remarks>
/// Wave-0 state: nothing is registered, so a host that resolves one of these contracts fails at
/// resolution; tests register fakes.
/// </remarks>
internal static class DeliveryRegistration
{
    public static IServiceCollection AddRealtimeDelivery(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        return services;
    }
}
