using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Hosting;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Closes the mesh links after the drain (docs/cluster.md "Kontrollü ayrılma"). The host awaits
/// <see cref="IHostedLifecycleService.StoppingAsync"/> on every hosted service, in reverse registration order and
/// before any <c>StopAsync</c>; the modules are registered before the host's drain service, so this runs once the drain
/// has finished and while the web server still serves the mesh streams. <see cref="IHostApplicationLifetime.ApplicationStopping"/> is no
/// place for it: on a service stop or Ctrl+C it fires before the drain starts. After the leave it holds the stop for the
/// leave grace (<see cref="MeshNode.LeaveGraceMs"/>) when the leave ended a link this node accepted, so that the dialers
/// read that end before the web server closes their connections. The grace holds the web server because it runs in
/// <c>StoppingAsync</c>, which the host finishes on every service before it calls any <c>StopAsync</c> (the web
/// server's included), whatever the order of the <c>StopAsync</c> calls; moved into <c>StopAsync</c> it would race the
/// web server's stop. Stopping the services concurrently (<c>HostOptions.ServicesStopConcurrently</c>) would not remove
/// the grace; it would run the leave at the same time as the drain instead of after it.
/// </summary>
/// <remarks>
/// <see cref="RoleGatedHostedService{THostedService}"/> forwards only <see cref="IHostedService"/>, so this small
/// service is registered beside the gate and acts only when the gate started the mesh.
/// </remarks>
internal sealed class MeshLeaveHostedService(IServiceProvider services) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        RoleGatedHostedService<MeshHostedService>? gate = services.GetServices<IHostedService>()
            .OfType<RoleGatedHostedService<MeshHostedService>>()
            .FirstOrDefault();
        if (gate?.IsActive != true)
        {
            return;
        }

        MeshHostedService mesh = services.GetRequiredService<MeshHostedService>();
        await mesh.LeaveAsync();

        // The leave grace: the web server stops only after it, so the peers that dialed this node read the end they
        // were sent. The drain is over by now (it ran in its own StoppingAsync before this one); the grace is only the
        // time a peer's reader needs, and the host's forced stop ends it.
        await mesh.HoldListenerAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
