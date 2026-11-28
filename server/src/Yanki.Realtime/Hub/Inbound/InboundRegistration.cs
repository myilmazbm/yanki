using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// Registration hook of the inbound pipeline (m2-hub-inbound owns this file). Called by
/// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, IConfiguration)"/>
/// before the module's defaults.
/// </summary>
/// <remarks>
/// Register every frozen contract with <c>TryAdd*</c>: a test or another module that registered it
/// earlier (the realtime test host's <c>configureServices</c> runs first) must win. Hosted services use
/// <c>Yanki.Core.Hosting.RoleGatedHostedServiceExtensions.AddHostedServiceForRole</c> with
/// <c>NodeRole.Api</c>.
/// </remarks>
internal static class InboundRegistration
{
    public static IServiceCollection AddRealtimeInbound(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton<IInboundFrameHandler, InboundFrameHandler>();
        return services;
    }
}
