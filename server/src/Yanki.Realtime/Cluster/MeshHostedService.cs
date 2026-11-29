using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Runs the mesh on an <c>api</c> node with <c>Yanki:Cluster:Enabled</c> (registered through
/// <c>AddHostedServiceForRole</c>): the membership loop (this node's <c>cluster_nodes</c> heartbeat and the alive
/// list, judged by the database clock) and the maintenance loop (link heartbeats, link timeouts, periodic catch-up for
/// unreachable peers). The two loops are separate so a slow SQL round trip never delays a link heartbeat.
/// </summary>
/// <remarks>
/// The controlled leave: <c>NodeBye</c> goes out when the drain starts (<see cref="IDrainCoordinator.DrainToken"/>) or,
/// without a drain, when the host starts stopping; the links keep carrying events after it. The streams close when the
/// host starts stopping (<see cref="IHostApplicationLifetime.ApplicationStopping"/>), before the web server waits for
/// open requests (the mesh streams are requests of the mesh endpoint), and the row is removed when this service stops.
/// </remarks>
internal sealed class MeshHostedService(
    MeshNode mesh,
    IClusterNodeRegistry registry,
    IOptions<ClusterOptions> options,
    INodeInfo node,
    TimeProvider timeProvider,
    IServiceProvider services,
    ILogger<MeshHostedService> logger) : IHostedService, IDisposable
{
    private readonly ClusterOptions _options = options.Value;
    private readonly CancellationTokenSource _stop = new();
    private Task _membership = Task.CompletedTask;
    private Task _maintenance = Task.CompletedTask;
    private Lazy<Task>? _leave;
    private readonly List<CancellationTokenRegistration> _registrations = [];
    private bool _running;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        if (services.GetService<IMeshCertificateProvider>() is null)
        {
            MeshLog.NoCertificateProvider(logger);
            throw new InvalidOperationException("Yanki:Cluster:Enabled requires a mesh certificate (IMeshCertificateProvider).");
        }

        mesh.Start();
        _running = true;
        _leave = new Lazy<Task>(LeaveAsync);

        if (services.GetService<IDrainCoordinator>() is { } drain)
        {
            _registrations.Add(drain.DrainToken.Register(static state => ((MeshNode)state!).SayBye(), mesh));
        }

        if (services.GetService<IHostApplicationLifetime>() is { } lifetime)
        {
            _registrations.Add(lifetime.ApplicationStopping.Register(static state => _ = ((Lazy<Task>)state!).Value, _leave));
        }

        // Register before the first dial, so peers that list the cluster see this node at once.
        await RefreshAsync(cancellationToken);

        _membership = Task.Run(() => MembershipLoopAsync(_stop.Token), CancellationToken.None);
        _maintenance = Task.Run(() => MaintenanceLoopAsync(_stop.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        await _stop.CancelAsync();
        await Task.WhenAll(_membership, _maintenance);
        foreach (CancellationTokenRegistration registration in _registrations)
        {
            await registration.DisposeAsync();
        }

        if (mesh.IsKilled)
        {
            return;
        }

        await _leave!.Value;
        try
        {
            await registry.RemoveAsync(node.NodeId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The row then ages out of the alive window.
            MeshLog.RemoveFailed(logger, ex);
        }
    }

    public void Dispose() => _stop.Dispose();

    private Task LeaveAsync() => mesh.LeaveAsync(TimeSpan.FromMilliseconds(Math.Min(_options.ConnectTimeoutMs, 5_000)));

    private async Task MembershipLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_options.NodeHeartbeatIntervalMs), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (mesh.IsKilled)
                {
                    return;
                }

                await RefreshAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private async Task MaintenanceLoopAsync(CancellationToken ct)
    {
        int tickMs = Math.Clamp(Math.Min(_options.HeartbeatIntervalMs, _options.UnreachableCatchUpIntervalMs) / 4, 25, 250);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(tickMs), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (mesh.IsKilled)
                {
                    return;
                }

                mesh.Maintain();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            await registry.UpsertHeartbeatAsync(node.NodeId, node.HostName, _options.MeshPort, node.Version, node.Roles, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MeshLog.HeartbeatFailed(logger, ex);
        }

        try
        {
            IReadOnlyList<ClusterNodeInfo> alive = await registry.ListAliveAsync(_options.NodeAliveWindow, ct);
            mesh.UpdateMembership(alive);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Liveness unknown: nobody is declared gone on a failed read.
            MeshLog.MembershipFailed(logger, ex);
        }
    }
}
