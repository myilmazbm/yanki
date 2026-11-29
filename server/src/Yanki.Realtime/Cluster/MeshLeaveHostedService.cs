using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Hosting;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Closes the mesh links after the drain (docs/cluster.md "Kontrollü ayrılma"). The host awaits
/// <see cref="IHostedLifecycleService.StoppingAsync"/> on every hosted service, in reverse registration order and
/// before any <c>StopAsync</c>; the modules are registered before the host's drain service, so this runs once the drain
/// has finished and while the web server still serves the mesh streams. <see cref="IHostApplicationLifetime.ApplicationStopping"/> is no
/// place for it: on a service stop or Ctrl+C it fires before the drain starts.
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

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        RoleGatedHostedService<MeshHostedService>? gate = services.GetServices<IHostedService>()
            .OfType<RoleGatedHostedService<MeshHostedService>>()
            .FirstOrDefault();
        return gate?.IsActive == true
            ? services.GetRequiredService<MeshHostedService>().LeaveAsync()
            : Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
