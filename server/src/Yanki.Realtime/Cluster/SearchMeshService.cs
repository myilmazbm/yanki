using System.Net.Security;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yanki.Cluster.V1;
using Yanki.Core.Search;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The search node's side of a search request (docs/protocol.md "Mesh (M3)"; T10, P10, P18 f): reads the request with
/// <see cref="SearchWire"/>, answers from the index <see cref="ISearchIndexProvider"/> serves now, and never returns a hit
/// outside the request's scopes (the index filters on (conversation, seq); the caller read the scopes from SQL). Used
/// by <see cref="SearchMeshService"/> for mesh calls and by <see cref="SearchMeshClient"/> in process on a node with both
/// roles, so both paths take the same messages and the same checks. Singleton, thread-safe.
/// </summary>
internal sealed class SearchRequestHandler(IServiceProvider services, ILogger<SearchRequestHandler> logger)
{
    /// <summary>Attempts of one request on this node when the index it took is disposed under it (back-to-back swaps).</summary>
    internal const int MaxSwapRetries = 3;

    // Resolved on use: the provider is m3-search-node's and is registered by the search module (absent in hosts that
    // compose the mesh alone). Without one the node is not ready.
    private ISearchIndexProvider? Provider => services.GetService<ISearchIndexProvider>();

    /// <summary>Answers one request: a page, or the status the mesh call ends with.</summary>
    public async Task<SearchHandlerResult> HandleAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // T9: no index, or a feed cursor older than the change table's retention: not ready, the caller goes elsewhere.
        ISearchIndexHandle? handle = Provider?.Current;
        if (handle is null)
        {
            return SearchHandlerResult.Fail(StatusCode.Unavailable, "The search index is not ready on this node.");
        }

        if (!SearchWire.TryReadRequest(request, out SearchIndexQuery? query, out string? reason))
        {
            SearchQueryLog.RequestRefused(logger, request.RequestId, reason!);
            return SearchHandlerResult.Fail(StatusCode.InvalidArgument, "The search request is outside its bounds.");
        }

        SearchIndexPage page;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                page = await handle.SearchAsync(query!, cancellationToken);
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ObjectDisposedException ex)
            {
                // A swap (or a close) disposed the handle taken just before: its disposal had begun, so the query never
                // ran. The node publishes the new index before it disposes the old one, so the query runs again on the
                // current one; with none (the node closed its index), the caller goes to another node.
                if (attempt < MaxSwapRetries && Provider?.Current is { } current && !ReferenceEquals(current, handle))
                {
                    handle = current;
                    continue;
                }

                SearchQueryLog.IndexFailed(logger, request.RequestId, ex);
                return SearchHandlerResult.Fail(StatusCode.Unavailable, "The search index was replaced during the query.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                SearchQueryLog.IndexFailed(logger, request.RequestId, ex);
                return SearchHandlerResult.Fail(StatusCode.Internal, "The search failed on this node.");
            }
        }

        return page.Status switch
        {
            SearchIndexStatus.Ok => SearchHandlerResult.Success(SearchWire.ToResponse(page)),
            SearchIndexStatus.InvalidCursor => SearchHandlerResult.Fail(StatusCode.InvalidArgument, "The cursor is not valid for this query."),
            _ => SearchHandlerResult.Fail(StatusCode.InvalidArgument, "The query is outside its bounds."),
        };
    }
}

/// <summary>What <see cref="SearchRequestHandler"/> answered: a response with <see cref="StatusCode.OK"/>, or a status and its fixed detail.</summary>
internal readonly record struct SearchHandlerResult(StatusCode Status, SearchResponse? Response, string Detail)
{
    public static SearchHandlerResult Success(SearchResponse response) => new(StatusCode.OK, response, string.Empty);

    public static SearchHandlerResult Fail(StatusCode status, string detail) => new(status, null, detail);
}

/// <summary>
/// The mesh <c>SearchService</c> a search node serves (docs/protocol.md "Mesh (M3)"; T10). It runs on the mesh listener
/// behind the listener's mutual-TLS allow-list and checks the transport identity again before reading the request (like
/// <see cref="MeshStreamService"/>, so the service never depends on the listener's callback alone).
/// </summary>
internal sealed class SearchMeshService(SearchRequestHandler handler, MeshPeerCertificatePolicy policy, ILogger<SearchMeshService> logger)
    : SearchService.SearchServiceBase
{
    public override async Task<SearchResponse> Search(SearchRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        HttpContext http = context.GetHttpContext();
        if (!policy.Accept(http.Connection.ClientCertificate, chain: null, SslPolicyErrors.None, MeshCertificatePurpose.Client, logger))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "The peer is not authenticated."));
        }

        SearchHandlerResult result = await handler.HandleAsync(request, context.CancellationToken);
        return result.Response ?? throw new RpcException(new Status(result.Status, result.Detail));
    }
}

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
