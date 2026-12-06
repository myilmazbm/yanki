using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// A node opens exactly the endpoints and starts exactly the background services of its roles
/// (docs/configuration.md "Roller"); <c>all</c> keeps everything M0 and M1 built.
/// </summary>
public sealed class RoleGatingTests : IDisposable
{
    /// <summary>Hosted services that run on every node, whatever its roles.</summary>
    private static readonly string[] Ungated =
    [
        "GenericWebHostService",       // Kestrel
        "HealthCheckPublisherHostedService", // framework; no publisher is registered
        "DataProtectionHostedService", // framework; loads the key ring
        "DrainHostedService",          // the host's drain
        "MigrateOnStartupHostedService", // no-op unless Yanki:Database:MigrateOnStartup
        "KeyRingStartupLog",           // one startup line
        "OidcStartupLog",              // one startup line
        "InstrumentDumpService",       // no-op unless Yanki:Realtime:InstrumentDumpPath (every role)
        "MinuteMetricsService",        // M3 (T11): the minute metrics listener runs on every node
        "HostExitMonitor",             // M3 (T11): the exit code, decided when the host stops
        "NodeRecordService",           // this node's cluster_nodes row, every role (the mesh's loop writes it on a mesh api node)
        "FileShareMonitor",            // M4: returns at once unless the node runs api or worker (the gate needs every flag of its role)
        "LoopbackGuardService",        // test-only (LoopbackGuard): refuses a test host that would listen beyond loopback
    ];

    private static readonly Dictionary<string, NodeRole> GatedRoles = new(StringComparer.Ordinal)
    {
        ["RealtimeSweepService"] = NodeRole.Api,
        ["RealtimeDrainService"] = NodeRole.Api,
        ["RemovedSettingWarning"] = NodeRole.Api,
        ["SessionEndPoller"] = NodeRole.Api,
        ["SessionActivityWriter"] = NodeRole.Api,
        ["SessionSweeper"] = NodeRole.Worker,
        ["DirectorySyncWorker"] = NodeRole.Worker,
        ["OidcHandoffPurgeService"] = NodeRole.Worker,
        ["ClientErrorWriter"] = NodeRole.Api,
        ["LossAuditWriter"] = NodeRole.Api,
        ["RetentionSweeper"] = NodeRole.Worker,

        // M4 (m4-files-integration): the check job and the sweeper on worker nodes, the verdict's publication on api nodes.
        ["FileCheckWorker"] = NodeRole.Worker,
        ["FileSweeper"] = NodeRole.Worker,
        ["VerdictPublishWorker"] = NodeRole.Api,
    };

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "roles-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [Theory]
    [InlineData("all", true)]
    [InlineData("api", true)]
    [InlineData("worker", false)]
    [InlineData("search,push-relay", false)]
    public async Task Client_endpoints_are_mapped_on_api_nodes_only(string roles, bool servesClients)
    {
        await using var app = RoleHost.Build(roles, _dataDirectory);

        var patterns = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty)
            .ToList();

        // Every node answers the probes.
        Assert.Contains("/healthz", patterns);
        Assert.Contains("/readyz", patterns);
        Assert.Contains("/api/v1/ping", patterns);

        Assert.Equal(servesClients, patterns.Contains("/ws"));
        Assert.Equal(servesClients, patterns.Any(p => p.StartsWith("/api/v1/auth", StringComparison.Ordinal)));
        Assert.Equal(servesClients, patterns.Any(p => p.StartsWith("/api/v1/admin", StringComparison.Ordinal)));
        Assert.Equal(servesClients, patterns.Contains("/api/v1/sync"));

        // Without Yanki:Cluster:Enabled nothing of the mesh is mapped, on any port.
        Assert.DoesNotContain(patterns, p => p.Contains("MeshService", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_background_service_is_gated_by_its_role()
    {
        await using var app = RoleHost.Build("all", _dataDirectory);

        var found = new Dictionary<string, NodeRole>(StringComparer.Ordinal);
        foreach (var service in app.Services.GetServices<IHostedService>())
        {
            var type = service.GetType();
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(RoleGatedHostedService<>))
            {
                found[type.GetGenericArguments()[0].Name] = (NodeRole)type.GetProperty(nameof(RoleGatedHostedService<IHostedService>.Role))!.GetValue(service)!;
                continue;
            }

            // A new background service must choose a role (AddHostedServiceForRole), or be listed here.
            Assert.Contains(type.Name, Ungated);
        }

        foreach (var (name, role) in GatedRoles)
        {
            Assert.True(found.TryGetValue(name, out var actual), $"{name} is not role-gated.");
            Assert.Equal(role, actual);
        }
    }
}
