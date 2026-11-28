using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Registration hook of the mesh (m2-mesh owns this file). Called by
/// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, IConfiguration)"/>
/// before the module's defaults, so an <c>IClusterBus</c> registered here replaces the single-node
/// <c>InMemoryClusterBus</c>. The mesh registers its bus only when <c>Yanki:Cluster:Enabled</c>; its hosted
/// services through <c>AddHostedServiceForRole</c> with <c>NodeRole.Api</c>.
/// </summary>
/// <remarks>
/// <c>AddGrpc</c> registers the gRPC server services only; nothing is reachable until m2-hosting maps
/// <see cref="ClusterEndpointRouteBuilderExtensions.MapYankiMesh"/> on the mesh endpoint (never on the
/// client port).
/// </remarks>
internal static class ClusterRegistration
{
    public static IServiceCollection AddRealtimeCluster(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddGrpc();
        services.TryAddSingleton<MeshStreamService>();
        return services;
    }
}
