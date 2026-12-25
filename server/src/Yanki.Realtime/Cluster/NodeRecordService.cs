using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Keeps this node's <c>cluster_nodes</c> row alive on every node whose row the mesh does not write: a node without the
/// mesh (<c>Yanki:Cluster:Enabled</c> off, the single-node installation), and with the mesh a node without the <c>api</c>
/// role (search, worker, push-relay). On an api node with the mesh, <see cref="MeshHostedService"/>'s membership loop
/// writes the row, because there the row's liveness is tied to the node's broadcast links (the row stops moving once the
/// node has left), and this service does nothing. So every running node has a row, and the admin panel's node list
/// (docs/admin-api.md) shows every node, mesh or not.
/// </summary>
/// <remarks>
/// <para>The row carries the node's roles and its mesh port when it runs the mesh listener (a search node with the mesh:
/// api nodes dial it for search requests, docs/protocol.md "Mesh (M3)"), else <c>0</c>: nothing listens, and nothing
/// dials it either (the mesh dials api nodes only, search requests go to search nodes only). With a mesh port the host
/// name is the one its peers dial (<see cref="ClusterOptions.DialHost"/>: the listen address when one is set). Nothing here starts the
/// mesh, so a search-only node opens no <c>MeshService.Stream</c> and refuses every one.</para>
/// <para>On a node with the mesh listener the first write is awaited at start (api nodes may dial a search node as soon
/// as it runs); elsewhere it is the loop's first step, so the start never waits on SQL for a row nobody dials. A failed
/// write is logged and retried on the next tick; the row is removed on a graceful stop, and a killed node ages out of
/// the alive window. A composition without the data module (no <see cref="IClusterNodeRegistry"/>: some test hosts)
/// has no row to write.</para>
/// </remarks>
internal sealed class NodeRecordService(
    IServiceProvider services,
    IOptions<ClusterOptions> options,
    INodeInfo node,
    TimeProvider time,
    ILogger<NodeRecordService> logger) : IHostedService, IDisposable
{
    private readonly ClusterOptions _options = options.Value;
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private IClusterNodeRegistry? _registry;
    private bool _running;

    /// <summary>The port published in the row: the mesh port where the mesh listener runs, else 0.</summary>
    private int Port => _options.Enabled && node.HasRole(NodeRole.Search) ? _options.MeshPort : 0;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.Enabled && node.HasRole(NodeRole.Api))
        {
            return;
        }

        _registry = services.GetService<IClusterNodeRegistry>();
        if (_registry is null)
        {
            return;
        }

        _running = true;
        bool written = false;
        if (Port != 0)
        {
            await HeartbeatAsync(cancellationToken);
            written = true;
        }

        _loop = Task.Run(() => LoopAsync(written, _stop.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_running || _registry is not { } registry)
        {
            return;
        }

        _running = false;
        await _stop.CancelAsync();
        await _loop;
        try
        {
            await registry.RemoveAsync(node.NodeId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            // The row then ages out of the alive window. A stop whose time ran out (a request in flight kept the web
            // server until the end of the shutdown time) gives the removal up the same way: the cancellation must not
            // leave the host's stop, which is still a requested stop.
            MeshLog.RemoveFailed(logger, ex);
        }
    }

    public void Dispose() => _stop.Dispose();

    private async Task LoopAsync(bool written, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.NodeHeartbeatIntervalMs), time);
        try
        {
            if (!written)
            {
                await HeartbeatAsync(ct);
            }

            while (await timer.WaitForNextTickAsync(ct))
            {
                await HeartbeatAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private async Task HeartbeatAsync(CancellationToken ct)
    {
        try
        {
            int port = Port;
            string host = port == 0 ? node.HostName : _options.DialHost(node.HostName);
            await _registry!.UpsertHeartbeatAsync(node.NodeId, host, port, node.Version, node.Roles, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Nobody looks at the loop's task before the stop: only the stop may end it, not a cancellation of SQL's own.
            MeshLog.HeartbeatFailed(logger, ex);
        }
    }
}
