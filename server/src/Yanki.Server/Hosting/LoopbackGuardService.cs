using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

// The web flows' test node (server/tools/Yanki.TestNode) adds LoopbackGuardService to the host it starts.
[assembly: InternalsVisibleTo("yanki-testnode")]

namespace Yanki.Server.Hosting;

/// <summary>
/// Development machines only: refuses a node whose client urls or mesh port would listen beyond loopback. Windows
/// Firewall asks the person at the machine about every program path it has not seen that listens beyond loopback, and
/// every worktree brings new paths, so one such listener means one more window on a developer's screen. The product
/// never registers this service; the integration tests add it to every host they build and the web flows' test node to
/// the host it starts, both through the hosting library's <c>HostBuilding</c> event.
/// </summary>
/// <remarks>
/// Before the server binds anything (<see cref="StartingAsync"/>, which runs before any service's start, the server's
/// included), a node of the product's composition whose listeners would reach beyond loopback
/// (<see cref="MeshListener.EndpointsBeyondLoopback"/>, the same reading as the binding itself) fails its start with a
/// <see cref="YankiStartupException"/>. After the start, any server whose bound addresses are not all loopback fails too
/// (a host that configures Kestrel itself).
/// </remarks>
/// <param name="services">The host's services.</param>
/// <param name="opensSockets">True when the host's server opens sockets (false for an in-memory test server).</param>
internal sealed class LoopbackGuardService(IServiceProvider services, Func<IServer, bool> opensSockets) : IHostedLifecycleService
{
    /// <summary>What to do instead, appended to every refusal.</summary>
    public const string Remedy =
        "Bind 127.0.0.1 on a development machine (Urls 'http://127.0.0.1:0', Yanki:Cluster:MeshListenAddress=127.0.0.1): " +
        "Windows Firewall asks about every new program path that listens beyond loopback.";

    /// <summary>Throws when <paramref name="beyond"/> names any endpoint.</summary>
    /// <param name="whoListens">The start of the message (<c>A test host would listen</c>).</param>
    /// <param name="beyond">The endpoints beyond loopback, one readable line each.</param>
    public static void Refuse(string whoListens, IReadOnlyCollection<string> beyond)
    {
        ArgumentNullException.ThrowIfNull(beyond);

        if (beyond.Count > 0)
        {
            throw new YankiStartupException($"{whoListens} beyond loopback: {string.Join(", ", beyond)}. {Remedy}");
        }
    }

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (!ListensOnSockets() || services.GetService<HostingPlan>() is not { } plan)
        {
            return Task.CompletedTask;
        }

        string[] urls;
        ClusterOptions cluster;
        try
        {
            urls = services.GetRequiredService<IOptions<ServerOptions>>().Value.Urls;
            cluster = services.GetRequiredService<IOptions<ClusterOptions>>().Value;
        }
        catch (OptionsValidationException)
        {
            // The host refuses these options itself, with its own message, before anything binds.
            return Task.CompletedTask;
        }

        Refuse("A development node would listen", MeshListener.EndpointsBeyondLoopback(urls, plan, cluster));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (ListensOnSockets() && services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>() is { } bound)
        {
            Refuse("A development node listens", [.. bound.Addresses.Where(static address => !MeshListener.IsLoopbackUrl(address))]);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Adds the guard to <paramref name="hostServices"/> as their first hosted service: the host stops its services in
    /// reverse order, and its drain must stay the last application service (HostLifetimeTests); a lifecycle service's
    /// <see cref="StartingAsync"/> runs before any <c>StartAsync</c> wherever it stands.
    /// </summary>
    /// <param name="hostServices">The services of the host being built.</param>
    /// <param name="opensSockets">True when the host's server opens sockets.</param>
    public static void AddFirst(IServiceCollection hostServices, Func<IServer, bool> opensSockets)
    {
        ArgumentNullException.ThrowIfNull(hostServices);
        ArgumentNullException.ThrowIfNull(opensSockets);

        hostServices.Insert(0, ServiceDescriptor.Singleton<IHostedService>(provider => new LoopbackGuardService(provider, opensSockets)));
    }

    private bool ListensOnSockets() => services.GetService<IServer>() is { } server && opensSockets(server);
}
