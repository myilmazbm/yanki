using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Keeps every node these tests start on loopback. Windows Firewall asks the person at the machine about every program
/// path it has not seen that listens beyond loopback, and every worktree brings new paths (this assembly's
/// <c>testhost.exe</c> and the <c>yanki.exe</c> copied next to it), so one such listener means one more window on a
/// developer's screen. The guard makes that a test failure instead:
/// <list type="bullet">
/// <item>every host built in this process (whoever builds it: <see cref="RoleHost"/>, a fixture, a test of its own)
/// gets <see cref="LoopbackGuardService"/> through the hosting library's <c>HostBuilding</c> event. Before the server binds
/// anything, a node of the product's composition whose client urls or mesh port would listen beyond loopback
/// (<see cref="MeshListener.EndpointsBeyondLoopback"/>, the same reading as the binding itself) fails its start; after
/// the start, any Kestrel host whose bound addresses are not all loopback fails too (a test that configures Kestrel
/// itself). A host on the in-memory test server opens no socket and is left alone.</item>
/// <item>a test that starts <c>yanki.exe</c> checks its arguments with <see cref="CheckNodeArguments"/> before the
/// start and the started process's own sockets with <see cref="CheckProcess"/> once it answers.</item>
/// </list>
/// </summary>
internal static class LoopbackGuard
{
    private const string Remedy =
        "Bind 127.0.0.1 in tests (Urls 'http://127.0.0.1:0', Yanki:Cluster:MeshListenAddress=127.0.0.1): Windows Firewall " +
        "asks about every new program path that listens beyond loopback.";

    /// <summary>Installs the hook when the test assembly loads, before any test builds a host.</summary>
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "A test assembly: the guard must be in place before the first host of any test is built.")]
    internal static void Install() => HostHook.Install();

    /// <summary>
    /// Refuses the arguments of a <c>yanki.exe serve</c> a test is about to start when the node would listen beyond
    /// loopback: <c>--urls</c> is required and must be loopback, and a node with the mesh listener must set
    /// <c>Yanki:Cluster:MeshListenAddress</c> to a loopback address.
    /// </summary>
    /// <param name="arguments">The process arguments.</param>
    public static void CheckNodeArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var urls = new List<string>();
        for (var i = 0; i + 1 < arguments.Count; i++)
        {
            switch (arguments[i])
            {
                case "--urls":
                    urls.AddRange(arguments[++i].Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--role":
                    settings[$"{YankiConfiguration.NodeSection}:Roles"] = arguments[++i];
                    break;
                case "--set":
                    var setting = arguments[++i];
                    var separator = setting.IndexOf('=', StringComparison.Ordinal);
                    if (separator > 0)
                    {
                        settings[setting[..separator]] = setting[(separator + 1)..];
                    }

                    break;
            }
        }

        if (urls.Count == 0)
        {
            throw new InvalidOperationException($"A yanki.exe started by a test needs --urls on loopback (else it reads the shipped 'https://+:8443'). {Remedy}");
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var cluster = configuration.GetSection(ClusterOptions.SectionName).Get<ClusterOptions>() ?? new ClusterOptions();
        Refuse("A yanki.exe started by a test would listen", MeshListener.EndpointsBeyondLoopback(urls, HostingPlan.From(configuration), cluster));
    }

    /// <summary>
    /// Refuses a started process that holds a TCP listener or a UDP socket on anything but loopback (read from the
    /// system's own tables, so whatever opened it).
    /// </summary>
    /// <param name="process">The process.</param>
    public static void CheckProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);

        var beyond = ProcessSockets.Of(process.Id)
            .Where(static socket => !IPAddress.IsLoopback(socket.Address))
            .Select(static socket => socket.ToString())
            .ToList();
        Refuse($"{process.ProcessName} (pid {process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)}) listens", beyond);
    }

    private static void Refuse(string whoListens, IReadOnlyCollection<string> beyond)
    {
        if (beyond.Count > 0)
        {
            throw new InvalidOperationException($"{whoListens} beyond loopback: {string.Join(", ", beyond)}. {Remedy}");
        }
    }

    /// <summary>Added to every host: checks before the server binds, and what it bound once it has.</summary>
    internal sealed class LoopbackGuardService(IServiceProvider services) : IHostedLifecycleService
    {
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

            Refuse("A test host would listen", MeshListener.EndpointsBeyondLoopback(urls, plan, cluster));
            return Task.CompletedTask;
        }

        public Task StartedAsync(CancellationToken cancellationToken)
        {
            if (ListensOnSockets() && services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>() is { } bound)
            {
                Refuse("A test host listens", [.. bound.Addresses.Where(static address => !MeshListener.IsLoopbackUrl(address))]);
            }

            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private bool ListensOnSockets() => services.GetService<IServer>() is { } server and not TestServer;
    }

    /// <summary>The hosting library's documented diagnostic event, as <c>Yanki.TestNode</c> uses it.</summary>
    private sealed class HostHook : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        private static readonly HostHook Instance = new();

        public static void Install() => DiagnosticListener.AllListeners.Subscribe(Instance);

        public void OnNext(DiagnosticListener value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Name == "Microsoft.Extensions.Hosting")
            {
                value.Subscribe(this);
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == "HostBuilding" && value.Value is IHostBuilder builder)
            {
                // First, not last: the host stops its services in reverse order, and its drain must stay the last
                // application service (HostLifetimeTests). A lifecycle service's StartingAsync runs before any StartAsync.
                builder.ConfigureServices(static (_, services) =>
                    services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(static provider => new LoopbackGuardService(provider))));
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
