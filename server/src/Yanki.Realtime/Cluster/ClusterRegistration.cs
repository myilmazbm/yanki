using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Registration hook of the mesh (m2-mesh owns this file). Called by
/// <see cref="RealtimeServiceCollectionExtensions.AddYankiRealtime(IServiceCollection, IConfiguration)"/>
/// before the module's defaults, so an <c>IClusterBus</c> registered here replaces the single-node
/// <c>InMemoryClusterBus</c>. The mesh registers its bus only when <c>Yanki:Cluster:Enabled</c>; its hosted
/// services through <c>AddHostedServiceForRole</c> with <c>NodeRole.Api</c>.
/// M3 (m3-search-query, T10): the search request path is registered on every node, mesh or not: the mesh
/// <c>SearchService</c> (<see cref="SearchMeshService"/>, served on the mesh listener of a node with the <c>search</c>
/// role) and the api node's <see cref="ISearchMeshClient"/> (in process on a node with both roles).
/// Every node, mesh or not and whatever its roles, keeps its <c>cluster_nodes</c> row: the mesh's membership loop on an
/// api node with the mesh, <see cref="NodeRecordService"/> on every other node (a single node without the mesh, and a
/// search, worker or push-relay node, which never joins the broadcast).
/// </summary>
/// <remarks>
/// <para><c>AddGrpc</c> registers the gRPC server services only; nothing is reachable until m2-hosting maps
/// <see cref="ClusterEndpointRouteBuilderExtensions.MapYankiMesh"/> on the mesh endpoint (never on the
/// client port).</para>
/// <para>The host registers an <see cref="IMeshCertificateProvider"/> (the certificate the mesh dials with, from the
/// same resolution the mesh listener presents); <see cref="MeshPeerCertificatePolicy"/> is registered here, and the
/// host's listener uses the same instance in its client-certificate callback (one policy, both directions).</para>
/// </remarks>
internal static class ClusterRegistration
{
    public static IServiceCollection AddRealtimeCluster(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddGrpc()
            .AddServiceOptions<MeshStreamService>(static o =>
            {
                o.MaxReceiveMessageSize = MeshNode.MaxMessageBytes;
                o.MaxSendMessageSize = MeshNode.MaxMessageBytes;
            })
            .AddServiceOptions<SearchMeshService>(static o =>
            {
                // mesh.proto: sized for a request at the 20,000-scope limit with room (SearchWire.MaxMessageBytes).
                o.MaxReceiveMessageSize = SearchWire.MaxMessageBytes;
                o.MaxSendMessageSize = SearchWire.MaxMessageBytes;
            });
        services.TryAddSingleton<MeshStreamService>();

        // M3: the search request path (T10).
        services.AddYankiIds();
        services.TryAddSingleton<SearchRequestHandler>();
        services.TryAddSingleton<SearchMeshService>();
        services.TryAddSingleton<SearchNodeDirectory>();
        services.TryAddSingleton<SearchMeshClient>();
        services.TryAddSingleton<ISearchMeshClient>(static sp => sp.GetRequiredService<SearchMeshClient>());
        services.TryAddSingleton(static sp => new MeshPeerCertificatePolicy(
            sp.GetRequiredService<IOptions<ClusterOptions>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            PushRelayPeerPolicies.RelayIdentity(sp.GetRequiredService<IOptions<PushOptions>>().Value)));

        // M5 (m5-push-relay, T15 c): the inner node's client of the push relay (dialled, never dialling in).
        services.AddYankiPushRelayClient(configuration);

        // This node's cluster_nodes row where the mesh does not write it (every role, so not role-gated).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, NodeRecordService>());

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
