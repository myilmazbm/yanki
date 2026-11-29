using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Registration hook of the mesh (m2-mesh owns this file). Called by
/// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, IConfiguration)"/>
/// before the module's defaults, so an <c>IClusterBus</c> registered here replaces the single-node
/// <c>InMemoryClusterBus</c>. The mesh registers its bus only when <c>Yanki:Cluster:Enabled</c>; its hosted
/// services through <c>AddHostedServiceForRole</c> with <c>NodeRole.Api</c>.
/// </summary>
/// <remarks>
/// <para><c>AddGrpc</c> registers the gRPC server services only; nothing is reachable until m2-hosting maps
/// <see cref="ClusterEndpointRouteBuilderExtensions.MapYankiMesh"/> on the mesh endpoint (never on the
/// client port).</para>
/// <para>The host also registers an <see cref="IMeshCertificateProvider"/> (the certificate the mesh dials with, the
/// same one the mesh listener presents); <see cref="MeshPeerVerifier"/> is registered here for the listener's TLS
/// callback as well.</para>
/// </remarks>
internal static class ClusterRegistration
{
    public static IServiceCollection AddRealtimeCluster(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddGrpc().AddServiceOptions<MeshStreamService>(static o =>
        {
            o.MaxReceiveMessageSize = MeshNode.MaxMessageBytes;
            o.MaxSendMessageSize = MeshNode.MaxMessageBytes;
        });
        services.TryAddSingleton<MeshStreamService>();
        services.TryAddSingleton<MeshPeerVerifier>();

        var probe = new ClusterOptions();
        configuration.GetSection(ClusterOptions.SectionName).Bind(probe);
        if (!probe.Enabled)
        {
            return services;
        }

        services.TryAddSingleton<MeshMetrics>();
        services.TryAddSingleton<MeshNode>();
        services.TryAddSingleton<IClusterBus>(static sp => sp.GetRequiredService<MeshNode>());
        services.AddHostedServiceForRole<MeshHostedService>(NodeRole.Api);

        // Before the host's drain service (Modules come first), so its StoppingAsync runs after the drain.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MeshLeaveHostedService>());
        return services;
    }
}
