using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Search;

namespace Yanki.Realtime.Cluster;

/// <summary>A search node an api node may call over the mesh.</summary>
/// <param name="NodeId">The node (<c>cluster_nodes.node_id</c>).</param>
/// <param name="HostName">Where it listens (<c>cluster_nodes.host_name</c>; an address, never an identity).</param>
/// <param name="Port">Its mesh port.</param>
internal sealed record SearchNodeTarget(string NodeId, string HostName, int Port);

/// <summary>
/// Which other nodes take search requests (docs/protocol.md "Mesh (M3)"): alive in <c>cluster_nodes</c> with the
/// <c>search</c> role (the mesh's alive window, judged by the database clock), with a mesh port (0 is a node without the
/// listener, which only a search node with the mesh off writes; seen from a mesh node that is a misconfiguration) and ready by their own <c>search_nodes</c>
/// row (T9). This is discovery, never access: no membership or scope is read or kept here. The list is kept for
/// <see cref="RefreshInterval"/> and refreshed in the background, so a query never waits for these two reads once a
/// list exists; a failed read keeps the previous list (a node that is gone or no longer ready answers
/// <c>UNAVAILABLE</c> or fails, and the caller goes to the next one). Singleton, thread-safe.
/// </summary>
internal sealed class SearchNodeDirectory : IDisposable
{
    /// <summary>How long a list is used before it is read again.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private readonly IServiceProvider _services;
    private readonly ClusterOptions _options;
    private readonly INodeInfo _node;
    private readonly TimeProvider _time;
    private readonly ILogger<SearchNodeDirectory> _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private IReadOnlyList<SearchNodeTarget>? _targets;
    private long _readAt;
    private Task? _refresh;

    public SearchNodeDirectory(IServiceProvider services, IOptions<ClusterOptions> options, INodeInfo node, TimeProvider time, ILogger<SearchNodeDirectory> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _services = services;
        _options = options.Value;
        _node = node;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// The ready search nodes other than this one, by node id. Waits for the first read only; later calls get the
    /// current list and start a background read when it is older than <see cref="RefreshInterval"/>.
    /// </summary>
    public async ValueTask<IReadOnlyList<SearchNodeTarget>> GetAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            // Without the mesh there is no listener anywhere: only the in-process path exists.
            return [];
        }

        Task? first = null;
        lock (_gate)
        {
            if (_targets is { } current)
            {
                if (_time.GetElapsedTime(_readAt) >= RefreshInterval && _refresh is null)
                {
                    _refresh = RefreshAsync();
                }

                return current;
            }

            first = _refresh ??= RefreshAsync();
        }

        await first.WaitAsync(cancellationToken);
        lock (_gate)
        {
            return _targets ?? [];
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A refresh that ended with any exception uncaught would stay as the running one and the list would never be read again.")]
    private async Task RefreshAsync()
    {
        await Task.Yield();
        IReadOnlyList<SearchNodeTarget>? read = null;
        try
        {
            read = await ReadAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            SearchQueryLog.DirectoryRefreshFailed(_logger, ex);
        }

        lock (_gate)
        {
            if (read is not null)
            {
                _targets = read;
            }
            else
            {
                // A first read that failed leaves an empty list, so queries do not wait on every call.
                _targets ??= [];
            }

            _readAt = _time.GetTimestamp();
            _refresh = null;
        }
    }

    private async Task<IReadOnlyList<SearchNodeTarget>> ReadAsync(CancellationToken cancellationToken)
    {
        IClusterNodeRegistry registry = _services.GetRequiredService<IClusterNodeRegistry>();
        IReadOnlyList<ClusterNodeInfo> alive = await registry.ListAliveAsync(_options.NodeAliveWindow, cancellationToken);
        var candidates = alive
            .Where(n => (n.Roles & NodeRole.Search) == NodeRole.Search && n.GrpcPort > 0
                && !string.Equals(n.NodeId, _node.NodeId, StringComparison.Ordinal))
            .ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        // Without a status store no remote node is known to be ready (T9: readiness is the node's own row).
        if (_services.GetService<ISearchNodeStatusStore>() is not { } store)
        {
            return [];
        }

        IReadOnlyList<SearchNodeStatus> statuses = await store.ReadAllAsync(cancellationToken);
        var ready = new HashSet<string>(statuses.Where(static s => s.Ready).Select(static s => s.NodeId), StringComparer.Ordinal);
        return candidates
            .Where(n => ready.Contains(n.NodeId))
            .OrderBy(static n => n.NodeId, StringComparer.Ordinal)
            .Select(static n => new SearchNodeTarget(n.NodeId, n.HostName, n.GrpcPort))
            .ToArray();
    }
}
