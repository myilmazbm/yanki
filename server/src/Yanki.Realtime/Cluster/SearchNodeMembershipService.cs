using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Keeps a search node's <c>cluster_nodes</c> row alive with its roles and mesh port (docs/protocol.md "Mesh (M3)"), so
/// api nodes can find it, without joining the broadcast: nothing here starts the mesh, so the node opens no
/// <c>MeshService.Stream</c> and refuses every one (<see cref="MeshNode.AcceptAsync"/> answers <c>UNAVAILABLE</c> on a
/// node whose mesh was never started), and api nodes never dial it (they dial api nodes only). Registered for the
/// <c>search</c> role with <c>Yanki:Cluster:Enabled</c>; on a node that also has the <c>api</c> role the mesh's own
/// membership loop writes the row (with every role of the node) and this service does nothing. The row is removed on a
/// graceful stop; a killed node ages out of the alive window.
/// </summary>
internal sealed class SearchNodeMembershipService(
    IClusterNodeRegistry registry,
    IOptions<ClusterOptions> options,
    INodeInfo node,
    TimeProvider time,
    ILogger<SearchNodeMembershipService> logger) : IHostedService, IDisposable
{
    private readonly ClusterOptions _options = options.Value;
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private bool _running;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled || node.HasRole(NodeRole.Api))
        {
            return;
        }

        _running = true;
        await HeartbeatAsync(cancellationToken);
        _loop = Task.Run(() => LoopAsync(_stop.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_running)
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SearchQueryLog.RemoveFailed(logger, ex);
        }
    }

    public void Dispose() => _stop.Dispose();

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.NodeHeartbeatIntervalMs), time);
        try
        {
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
            await registry.UpsertHeartbeatAsync(node.NodeId, node.HostName, _options.MeshPort, node.Version, node.Roles, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SearchQueryLog.HeartbeatFailed(logger, ex);
        }
    }
}
