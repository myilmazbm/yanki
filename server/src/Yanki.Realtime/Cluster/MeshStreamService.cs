using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Cluster.V1;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The gRPC service of the mesh listener (<c>yanki.cluster.v1.MeshService</c>). m2-mesh owns this file; the type name
/// and its registration (<see cref="ClusterRegistration"/>, <see cref="ClusterEndpointRouteBuilderExtensions.MapYankiMesh"/>)
/// are the seam m2-hosting maps on the separate mesh Kestrel endpoint.
/// </summary>
/// <remarks>
/// Every stream goes to <see cref="MeshNode.AcceptAsync"/>, which checks the peer's TLS client certificate against the
/// allow-list before it reads a single frame. A node whose mesh is not enabled answers <c>UNAVAILABLE</c>.
/// </remarks>
internal sealed class MeshStreamService(IServiceProvider services) : MeshService.MeshServiceBase
{
    private readonly MeshNode? _node = services.GetService<MeshNode>();

    public override Task Stream(IAsyncStreamReader<MeshFrame> requestStream, IServerStreamWriter<MeshFrame> responseStream, ServerCallContext context)
    {
        if (_node is null)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The mesh is not enabled on this node."));
        }

        return _node.AcceptAsync(requestStream, responseStream, context);
    }
}
