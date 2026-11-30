using Grpc.Core;
using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Source-generated log messages of the search path between nodes (m3-search-query, ids 3700–3799). Never the query
/// text, a scope, a user or a conversation: requests are named by their request id, nodes by node id.
/// </summary>
internal static partial class SearchQueryLog
{
    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 0, Level = LogLevel.Debug,
        Message = "Search request {RequestId} to {NodeId} failed ({Reason}); trying the next ready search node.")]
    public static partial void AttemptFailed(ILogger logger, string requestId, string nodeId, string reason, Exception? exception);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 1, Level = LogLevel.Warning,
        Message = "Search request {RequestId}: no ready search node answered ({Attempts} attempt(s), {Candidates} candidate(s)).")]
    public static partial void NoNodeAnswered(ILogger logger, string requestId, int attempts, int candidates);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 2, Level = LogLevel.Warning,
        Message = "Reading the search nodes failed; the previous list stays in use.")]
    public static partial void DirectoryRefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 3, Level = LogLevel.Warning,
        Message = "Search request {RequestId} refused as invalid ({Reason}).")]
    public static partial void RequestRefused(ILogger logger, string requestId, string reason);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 4, Level = LogLevel.Error,
        Message = "Search request {RequestId} failed inside the index.")]
    public static partial void IndexFailed(ILogger logger, string requestId, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 5, Level = LogLevel.Warning,
        Message = "Search node {NodeId} answered {StatusCode} for request {RequestId}; the api node answers 400.")]
    public static partial void RemoteRefused(ILogger logger, string nodeId, StatusCode statusCode, string requestId);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 6, Level = LogLevel.Warning,
        Message = "The search node heartbeat in cluster_nodes failed.")]
    public static partial void HeartbeatFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 7, Level = LogLevel.Warning,
        Message = "Removing the search node's cluster_nodes row failed; it ages out of the alive window.")]
    public static partial void RemoveFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.SearchQueryFirst + 8, Level = LogLevel.Error,
        Message = "Search nodes are listed in cluster_nodes but this node has no mesh certificate to call them.")]
    public static partial void NoCertificate(ILogger logger);
}
