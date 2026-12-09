using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Server;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// M4 (m4-bind-refused): a node whose listener cannot take its port ends its start with one line and event 3854, without the
/// socket exception's stack trace in its log, and the command ends with exit code 1. 10048 on a port this test holds; 10013
/// through the transport seam (<see cref="ListenerTransport"/>) and a fixed reading of the reserved ranges, because a port
/// Windows reserves differs per machine and per boot.
/// </summary>
public sealed class BindRefusedTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private const string RefusedEvent = "\"EventId\":{\"Id\":3854,";

    private static readonly string[] Settings =
    [
        "Yanki:Database:ConnectionString=Server=tcp:127.0.0.1,1;Database=yanki_unused;Integrated Security=true;Connect Timeout=1;Encrypt=false",
        "Yanki:Database:MigrateOnStartup=false",
        "Yanki:Server:AllowInsecureHttp=true",
        "Yanki:Server:Certificate:Source=DevCert",
        "Yanki:Server:DrainSeconds=0",
        "Yanki:Logging:Console=false",
        "Yanki:Logging:EventLog=false",
        "Yanki:Logging:MinimumLevel=Warning",
    ];

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "bindrefused-" + Guid.NewGuid().ToString("N"));

    static BindRefusedTests() => YankiTestEnvironment.Ensure();

    public void Dispose() => RoleHost.DeleteDataDirectory(_dataDirectory);

    [Fact]
    public async Task A_held_port_ends_the_start_with_one_line_and_event_3854()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        int port = ((IPEndPoint)holder.LocalEndpoint).Port;
        string url = $"http://127.0.0.1:{port}";

        ListenerBindRefusedException refused;
        await using (var app = Build(url, replace: null))
        {
            refused = await Assert.ThrowsAsync<ListenerBindRefusedException>(() => ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit));
        }

        Assert.Equal(
            $"Yanki cannot listen on 127.0.0.1:{port} (--urls entry '{url}') and does not start: another program already listens on " +
            $"TCP port {port} (socket error 10048, address in use). Find it with 'Get-NetTCPConnection -LocalPort {port} -State Listen' " +
            "(OwningProcess) or 'netstat -ano -p tcp', then stop it or give Yanki another port.",
            refused.Message);
        await AssertLoggedOnceWithoutStackAsync(refused.Message);
    }

    [Fact]
    public async Task A_port_Windows_reserved_ends_the_start_with_the_range_and_the_cure()
    {
        // The transport refuses the bind as Windows does for a port in an excluded range; the reading says which range.
        var reading = new PortRangeReading([new PortRange(61001, 61100)], [new PortRange(49152, 65535)], Problem: null);
        const string url = "http://127.0.0.1:61050";

        ListenerBindRefusedException refused;
        await using (var app = Build(url, services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new ListenerTransport(new RefusingTransport())));
            services.Replace(ServiceDescriptor.Singleton<IPortRangeReader>(new FixedReader(reading)));
        }))
        {
            refused = await Assert.ThrowsAsync<ListenerBindRefusedException>(() => ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit));
        }

        Assert.StartsWith(
            "Yanki cannot listen on 127.0.0.1:61050 (--urls entry 'http://127.0.0.1:61050') and does not start: Windows refused the port " +
            "(socket error 10013, access denied). Windows has reserved TCP port 61050 for its own networking (Hyper-V, containers): it " +
            "lies in the excluded range 61001-61100",
            refused.Message,
            StringComparison.Ordinal);
        Assert.Contains("anew at every restart of the machine, inside the dynamic port range (49152-65535;", refused.Message, StringComparison.Ordinal);
        Assert.Contains("startport=61050 numberofports=1", refused.Message, StringComparison.Ordinal);
        await AssertLoggedOnceWithoutStackAsync(refused.Message);
    }

    [Fact]
    public async Task A_localhost_url_whose_both_loopback_binds_are_refused_still_gets_the_one_line()
    {
        // Kestrel binds a localhost url twice (127.0.0.1 and ::1) and wraps the two refusals in an IOException around an
        // AggregateException: the start must look through both. The shipped default form ('https://+:8443': [::] refused,
        // then the 0.0.0.0 fallback refused and rethrown as is) cannot be started here, because the suite's loopback guard
        // refuses a host that would listen beyond loopback; its last refusal reaches the start unwrapped, as the 127.0.0.1 case.
        var reading = new PortRangeReading([new PortRange(61001, 61100)], [new PortRange(49152, 65535)], Problem: null);
        const string url = "http://localhost:61051";

        ListenerBindRefusedException refused;
        await using (var app = Build(url, services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new ListenerTransport(new RefusingTransport())));
            services.Replace(ServiceDescriptor.Singleton<IPortRangeReader>(new FixedReader(reading)));
        }))
        {
            refused = await Assert.ThrowsAsync<ListenerBindRefusedException>(() => ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit));
        }

        Assert.StartsWith(
            "Yanki cannot listen on 127.0.0.1:61051 (--urls entry 'http://localhost:61051') and does not start: Windows refused the port " +
            "(socket error 10013, access denied). Windows has reserved TCP port 61051 for its own networking (Hyper-V, containers): it " +
            "lies in the excluded range 61001-61100",
            refused.Message,
            StringComparison.Ordinal);
        await AssertLoggedOnceWithoutStackAsync(refused.Message);
    }

    [Fact]
    public async Task A_refused_mesh_port_names_the_mesh_setting()
    {
        // Only the mesh port is refused; the client url binds for real on 127.0.0.1.
        const int meshPort = 61060;
        var reading = new PortRangeReading([new PortRange(61001, 61100)], [new PortRange(49152, 65535)], Problem: null);
        Directory.CreateDirectory(_dataDirectory);
        using var nodeCertificate = RoleHost.CreateNodeCertificate("CN=node1.corp.example");
        using var peer = RoleHost.CreateNodeCertificate("CN=node2.corp.example");
        string password = Guid.NewGuid().ToString("N");
        string passwordVariable = "YANKI_TEST_BIND_PFX_" + Guid.NewGuid().ToString("N");
        string pfx = Path.Combine(_dataDirectory, "mesh.pfx");
        await File.WriteAllBytesAsync(pfx, nodeCertificate.Export(X509ContentType.Pfx, password));
        Environment.SetEnvironmentVariable(passwordVariable, password);

        ListenerBindRefusedException refused;
        try
        {
            await using var app = RoleHost.Build(
                "api",
                _dataDirectory,
                services =>
                {
                    services.Replace(ServiceDescriptor.Singleton(new ListenerTransport(new RefusingTransport(meshPort))));
                    services.Replace(ServiceDescriptor.Singleton<IPortRangeReader>(new FixedReader(reading)));
                },
                "Yanki:Cluster:Enabled=true",
                $"Yanki:Cluster:MeshPort={meshPort.ToString(CultureInfo.InvariantCulture)}",
                "Yanki:Cluster:Certificate:Source=Pfx",
                $"Yanki:Cluster:Certificate:PfxPath={pfx}",
                $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={passwordVariable}",
                $"Yanki:Cluster:AllowedPeerThumbprints:0={peer.Thumbprint}",
                $"Yanki:Files:ShareUnc={ShareRoot()}");
            refused = await Assert.ThrowsAsync<ListenerBindRefusedException>(() => ServeCommand.ServeAsync(app, CancellationToken.None).WaitAsync(Limit));
        }
        finally
        {
            Environment.SetEnvironmentVariable(passwordVariable, null);
        }

        Assert.StartsWith(
            "Yanki cannot listen on 127.0.0.1:61060 (Yanki:Cluster:MeshPort 61060 on Yanki:Cluster:MeshListenAddress 127.0.0.1) and " +
            "does not start: Windows refused the port (socket error 10013, access denied). Windows has reserved TCP port 61060",
            refused.Message,
            StringComparison.Ordinal);
        await AssertLoggedOnceWithoutStackAsync(refused.Message);
    }

    [Fact]
    public async Task The_command_line_ends_a_refused_start_with_exit_code_1()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        int port = ((IPEndPoint)holder.LocalEndpoint).Port;

        string[] args =
        [
            "serve", "--urls", $"http://127.0.0.1:{port}", "--data-dir", _dataDirectory, "--environment", "Production",
            .. Settings.SelectMany(setting => new[] { "--set", setting }),
            "--set", $"Yanki:Logging:Directory={Path.Combine(_dataDirectory, "logs")}",
            "--set", $"Yanki:Search:IndexDirectory={Path.Combine(_dataDirectory, "search")}",
        ];

        Assert.Equal(ExitCode.Failure, await YankiCommandLine.RunAsync(args, CancellationToken.None).WaitAsync(Limit));
        Assert.Contains(RefusedEvent, await ReadLogAsync(), StringComparison.Ordinal);
    }

    private WebApplication Build(string url, Action<IServiceCollection>? replace)
    {
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: "all",
            Urls: [url],
            Settings:
            [
                .. Settings,
                $"Yanki:Logging:Directory={Path.Combine(_dataDirectory, "logs")}",
                $"Yanki:Search:IndexDirectory={Path.Combine(_dataDirectory, "search")}",
                $"Yanki:Files:ShareUnc={ShareRoot()}",
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = _dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        replace?.Invoke(builder.Services);
        Modules.AddModules(builder);
        builder.Services.AddHostedService<DrainHostedService>();

        var app = builder.Build();
        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);
        return app;
    }

    /// <summary>
    /// A share folder that exists, so that the file share monitor runs its timer when the bind is refused (the background
    /// service whose cancellation the laboratory's service logged as a failure).
    /// </summary>
    private string ShareRoot() => Directory.CreateDirectory(Path.Combine(_dataDirectory, "share")).FullName;

    /// <summary>The line is in the node's log once, with 3854, and nothing of the socket exception is (read after disposal).</summary>
    private async Task AssertLoggedOnceWithoutStackAsync(string line)
    {
        string log = await ReadLogAsync();
        Assert.Contains(RefusedEvent, log, StringComparison.Ordinal);
        Assert.Single(log.Split('\n'), entry => entry.Contains(RefusedEvent, StringComparison.Ordinal));
        Assert.Contains("\"Line\":\"" + line[..40], log, StringComparison.Ordinal);
        Assert.DoesNotContain("SocketException", log, StringComparison.Ordinal);
        Assert.DoesNotContain("AddressInUse", log, StringComparison.Ordinal);
        Assert.DoesNotContain("Hosting failed to start", log, StringComparison.Ordinal);

        // M4 (m4-lab2-findings): nothing else at Error or above, also with the background services running when the bind is
        // refused (the file share monitor's timer); the laboratory's service wrote three more lines with stacks on every
        // attempt ("BackgroundService failed", "StopHost", "An error occurred stopping the application").
        string[] severe = [.. log.Split('\n').Where(static entry => entry.Contains("\"@l\":\"Error\"", StringComparison.Ordinal) ||
            entry.Contains("\"@l\":\"Fatal\"", StringComparison.Ordinal))];
        Assert.True(severe.Length == 1, "Lines at Error or above: " + string.Join('\n', severe));
        Assert.DoesNotContain("BackgroundService failed", log, StringComparison.Ordinal);
    }

    private async Task<string> ReadLogAsync()
    {
        string directory = Path.Combine(_dataDirectory, "logs");
        var text = new System.Text.StringBuilder();
        foreach (string file in Directory.Exists(directory) ? Directory.GetFiles(directory, "*.log") : [])
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text.Append(await reader.ReadToEndAsync());
        }

        return text.ToString();
    }

    /// <summary>
    /// Refuses a bind with 10013, as Windows does for a port in a range it reserved: every bind, or only the binds of one port
    /// (the others go to Kestrel's socket transport).
    /// </summary>
    private sealed class RefusingTransport(int? onlyPort = null) : IConnectionListenerFactory
    {
        private readonly SocketTransportFactory _sockets = new(Options.Create(new SocketTransportOptions()), NullLoggerFactory.Instance);

        public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default) =>
            onlyPort is { } port && endpoint is IPEndPoint ip && ip.Port != port
                ? _sockets.BindAsync(endpoint, cancellationToken)
                : throw new SocketException((int)SocketError.AccessDenied);
    }

    private sealed class FixedReader(PortRangeReading reading) : IPortRangeReader
    {
        public Task<PortRangeReading> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(reading);
    }
}
