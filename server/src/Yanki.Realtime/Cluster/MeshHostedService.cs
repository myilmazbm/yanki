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
/// The controlled leave: <c>NodeBye</c> goes out when the drain starts (<see cref="IDrainCoordinator.DrainToken"/>); the
/// links keep carrying what connections still publish during the drain. The streams close after the drain, in
/// <see cref="MeshLeaveHostedService"/>'s <c>StoppingAsync</c>, before the web server stops (the mesh streams are
/// requests of the mesh endpoint). Without a drain coordinator the leave runs when the host starts stopping
/// (<see cref="IHostApplicationLifetime.ApplicationStopping"/>). The row is removed when this service stops.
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
    private readonly LogRateGate _maintenanceGate = new(TimeSpan.FromMinutes(1), timeProvider);
    private volatile bool _running;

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
        _leave = new Lazy<Task>(LeaveCoreAsync);

        if (services.GetService<IDrainCoordinator>() is { } drain)
        {
            // The leave itself follows the drain (MeshLeaveHostedService).
            _registrations.Add(drain.DrainToken.Register(static state => ((MeshNode)state!).SayBye(), mesh));
        }
        else if (services.GetService<IHostApplicationLifetime>() is { } lifetime)
        {
            _registrations.Add(lifetime.ApplicationStopping.Register(static state => _ = ((Lazy<Task>)state!).Value, _leave));
        }

        // Register before the first dial, so peers that list the cluster see this node at once.
        await RefreshAsync(cancellationToken);

        _membership = Task.Run(() => GuardAsync("membership", MembershipLoopAsync(_stop.Token)), CancellationToken.None);
        _maintenance = Task.Run(() => GuardAsync("maintenance", MaintenanceLoopAsync(_stop.Token)), CancellationToken.None);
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
        catch (Exception ex) when (ex is not OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            // The row then ages out of the alive window; also when the stop's time ran out (the cancellation must not
            // leave the host's stop, which is still a requested stop).
            MeshLog.RemoveFailed(logger, ex);
        }
    }

    public void Dispose() => _stop.Dispose();

    /// <summary>The controlled leave (after the drain); idempotent, and nothing when the mesh does not run or was killed.</summary>
    public Task LeaveAsync() => _running && !mesh.IsKilled && _leave is { } leave ? leave.Value : Task.CompletedTask;

    /// <summary>
    /// After <see cref="LeaveAsync"/>: the leave grace (<see cref="MeshNode.HoldListenerAfterLeaveAsync"/>), once, and
    /// nothing when the mesh does not run, did not leave or was killed.
    /// </summary>
    public Task HoldListenerAsync(CancellationToken cancellationToken) =>
        _running && !mesh.IsKilled ? mesh.HoldListenerAfterLeaveAsync(cancellationToken) : Task.CompletedTask;

    private Task LeaveCoreAsync() => mesh.LeaveAsync(TimeSpan.FromMilliseconds(Math.Min(_options.ConnectTimeoutMs, 5_000)));

    /// <summary>
    /// The last resort: a failed turn of a loop is logged inside it and the loop goes on, so nothing is expected here.
    /// A loop that ends with a fault all the same takes heartbeats, link timeouts or periodic catch-up with it: it is logged at
    /// Critical, marked as the host's fault (<see cref="HostFault"/>, so the process ends with the failure exit code,
    /// T11) and stops the host, as a faulted background service does (S5).
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Every fault of a mesh loop is reported and stops the host.")]
    private async Task GuardAsync(string loop, Task body)
    {
        try
        {
            await body;
        }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            MeshLog.LoopFaulted(logger, loop, ex);
            services.GetService<HostFault>()?.Raise("mesh." + loop);
            services.GetService<IHostApplicationLifetime>()?.StopApplication();
        }
    }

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

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed turn is logged and the next tick runs; only the stop ends the loop.")]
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

                try
                {
                    mesh.Maintain();
                }
                catch (Exception ex)
                {
                    // Several ticks a second: at most one line a minute.
                    if (_maintenanceGate.TryEnter(out long suppressed))
                    {
                        MeshLog.MaintenanceFailed(logger, suppressed, ex);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        if (mesh.IsStopping)
        {
            // Left: the row stops moving, which is how a peer tells a restart under the same node id from this process.
            return;
        }

        try
        {
            await registry.UpsertHeartbeatAsync(node.NodeId, _options.DialHost(node.HostName), _options.MeshPort, node.Version, node.Roles, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            MeshLog.HeartbeatFailed(logger, ex);
        }

        try
        {
            IReadOnlyList<ClusterNodeInfo> alive = await registry.ListAliveAsync(_options.NodeAliveWindow, ct);
            mesh.UpdateMembership(alive);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Liveness unknown: nobody is declared gone on a failed read.
            MeshLog.MembershipFailed(logger, ex);
        }
    }
}
