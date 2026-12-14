using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Yanki.Media.Proxy;

/// <summary>
/// The signalling proxy's registration and mapping (T7): one line each in <c>Modules.AddModules</c> and, on api nodes,
/// <c>Modules.MapModules</c> (the lead's lines; m5-media-proxy's tests add them through the test host).
/// </summary>
public static class MediaProxyRegistration
{
    /// <summary>
    /// Registers the proxy, its instruments and <see cref="MediaSignalAddress"/>. Needs what <c>AddYankiData</c>
    /// registers (<c>Yanki:Media</c>'s options and the <see cref="Core.Media.IMediaNodeKeyStore"/>) and the host's own
    /// services (<see cref="Core.Hosting.IDrainCoordinator"/>, <see cref="TimeProvider"/>, the meter factory).
    /// </summary>
    /// <param name="services">The node's services.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddYankiMediaProxy(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // YARP's direct forwarder only: no routes, clusters or configuration of YARP's own (and no IHttpClientFactory,
        // whose logging handler would write the upstream address with the token).
        services.AddHttpForwarder();
        services.TryAddSingleton<MediaProxyMetrics>();
        services.TryAddSingleton<MediaSignalProxy>();
        services.TryAddSingleton<MediaSignalAddress>();
        return services;
    }

    /// <summary>
    /// Maps everything under <c>/media</c> (the prefix itself included, every method) to the proxy, which forwards the
    /// four signalling routes and refuses the rest itself, so no such request reaches the web application's fallback or
    /// its <c>PublicUrl</c> redirect. Call on api nodes, after <c>UseWebSockets</c>. Left out of the OpenAPI document.
    /// </summary>
    /// <param name="endpoints">The node's endpoints.</param>
    /// <returns>The endpoint's builder.</returns>
    public static IEndpointConventionBuilder MapYankiMediaProxy(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        MediaSignalProxy proxy = endpoints.ServiceProvider.GetRequiredService<MediaSignalProxy>();
        return endpoints.Map(MediaSignalPaths.RoutePattern, (RequestDelegate)proxy.HandleAsync)
            .WithDisplayName("media signalling proxy")
            .ExcludeFromDescription();
    }
}
