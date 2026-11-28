using Grpc.Core;
using Yanki.Cluster.V1;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The gRPC service of the mesh listener (<c>yanki.cluster.v1.MeshService</c>). m2-mesh owns this file and
/// replaces the body; the type name and its registration (<see cref="ClusterRegistration"/>,
/// <see cref="ClusterEndpointRouteBuilderExtensions.MapYankiMesh"/>) are the seam m2-hosting maps on the
/// separate mesh Kestrel endpoint.
/// </summary>
/// <remarks>Wave-0 stub: every stream is refused with <c>UNIMPLEMENTED</c>.</remarks>
internal sealed class MeshStreamService : MeshService.MeshServiceBase
{
    public override Task Stream(IAsyncStreamReader<MeshFrame> requestStream, IServerStreamWriter<MeshFrame> responseStream, ServerCallContext context) =>
        throw new RpcException(new Status(StatusCode.Unimplemented, "The mesh is not implemented on this node."));
}
