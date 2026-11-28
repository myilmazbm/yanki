using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Yanki.Realtime.Cluster;

/// <summary>Maps the mesh gRPC service (m2-mesh owns this file; the method signature is frozen).</summary>
public static class ClusterEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps <c>yanki.cluster.v1.MeshService</c>. m2-hosting calls it and restricts the result to the mesh
    /// endpoint (for example <c>RequireHost("*:9443")</c> on a dedicated Kestrel listener with client
    /// certificates), so the service is never reachable from the client port.
    /// </summary>
    public static IEndpointConventionBuilder MapYankiMesh(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapGrpcService<MeshStreamService>();
    }
}
