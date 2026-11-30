using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Yanki.Cluster.V1;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The mesh <c>SearchService</c> a search node serves (docs/protocol.md "Mesh (M3)"; T10). m3-search-query owns this
/// file: it overrides <c>Search</c> to answer from <c>Yanki.Core.Search.ISearchIndexProvider</c>. Until then every call
/// gets gRPC's <c>UNIMPLEMENTED</c> from the generated base, so an api node treats the node as unavailable.
/// </summary>
internal sealed class SearchMeshService : SearchService.SearchServiceBase;

/// <summary>Maps the mesh <c>SearchService</c> (m3-search-query owns this file; the method signature is frozen).</summary>
public static class SearchServiceEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps <c>yanki.cluster.v1.SearchService</c>. The host maps it on the mesh listener only (with
    /// <c>MeshEndpointMetadata</c>, like <see cref="ClusterEndpointRouteBuilderExtensions.MapYankiMesh"/>), never on the
    /// client port; the same mutual-TLS allow-list applies.
    /// </summary>
    public static IEndpointConventionBuilder MapYankiSearchService(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapGrpcService<SearchMeshService>();
    }
}
