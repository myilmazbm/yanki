using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;

namespace Yanki.Push.Relay;

/// <summary>Registration of the relay's gate (T15 c); called by the host's relay composition (<c>PushRelayHosting</c>).</summary>
public static class PushRelayGateRegistration
{
    /// <summary>
    /// Binds <c>Yanki:Push</c> and registers <see cref="PushRelayGate"/> (as itself, never as the node's
    /// <c>IPushTransport</c>) and <see cref="PushRelayEgress"/> (with <c>TryAdd</c>, so a test's egress registered first
    /// wins). Reads nothing from SQL and needs nothing the data layer registers.
    /// </summary>
    /// <param name="services">The node's services.</param>
    /// <param name="configuration">The node's configuration.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddYankiPushRelayGate(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddYankiPushOptions(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<PushRelayEgress>();
        services.TryAddSingleton<PushRelayGate>();
        return services;
    }
}
