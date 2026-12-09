using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// M4 (m4-lab2-findings, decision 3): a not ready node does not fill the Application log. Through the node's real pipeline
/// (request logging, the health check service, the readiness answer, the node's log filters): sixty healthy probes write
/// the start's one ready line (3857), sixty failing probes write the one readiness line (3855) and nothing else (no request line, no line of the
/// health check service, at any level the node writes). The readiness
/// checks are replaced by one the test switches; the laboratory's node wrote two Error lines per failing probe.
/// </summary>
public sealed class ReadinessProbeLogTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "readiness-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_dataDirectory);

    [Fact]
    public async Task Sixty_failing_probes_write_one_readiness_line_and_healthy_probes_write_only_the_starts_ready_line()
    {
        var check = new SwitchedCheck();
        string marker = "probe-phase-" + Guid.NewGuid().ToString("N");
        await using (var app = RoleHost.Build(
            "api",
            _dataDirectory,
            services: null,
            servicesAfterModules: services => services.Configure<HealthCheckServiceOptions>(options =>
            {
                options.Registrations.Clear();
                options.Registrations.Add(new HealthCheckRegistration("fake", check, HealthStatus.Unhealthy, ["ready"]));
            }),
            "Yanki:Logging:MinimumLevel=Information"))
        {
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(app) };

            // The node's own start writes what it writes; the probes' lines are the ones after this marker.
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("test").LogWarning("{Marker}", marker);

            for (int i = 0; i < 60; i++)
            {
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/readyz", UriKind.Relative))).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/healthz", UriKind.Relative))).StatusCode);
            }

            check.Failing = true;
            for (int i = 0; i < 60; i++)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(new Uri("/readyz", UriKind.Relative))).StatusCode);
            }

            await app.StopAsync();
        }

        string log = await ReadLogAsync();
        string after = log[log.IndexOf(marker, StringComparison.Ordinal)..];
        string[] lines = [.. after.Split('\n').Skip(1).Where(static l => l.Length > 0)];
        // Every line the probes could write: the request lines, the health check service's lines, the readiness lines. The
        // node's background services (whose database is an address that refuses) log their own failures meanwhile; those
        // are not the probes'.
        string[] probeLines = [.. lines.Where(static l => l.Contains("readyz", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("healthz", StringComparison.OrdinalIgnoreCase) || l.Contains("RequestLoggingMiddleware", StringComparison.Ordinal) ||
            l.Contains("Microsoft.Extensions.Diagnostics.HealthChecks", StringComparison.Ordinal) ||
            l.Contains("Yanki.Server.Endpoints.ReadinessLog", StringComparison.Ordinal))];

        // Two lines from 120 probes: the first ready answer of the process (3857, Information: it closes a 3855 an earlier
        // process may have left open), then the change to not ready, with the check and its reason. The other healthy
        // probes wrote nothing.
        Assert.Equal(2, probeLines.Length);
        Assert.Contains("\"EventId\":{\"Id\":3857,", probeLines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\"@l\":", probeLines[0], StringComparison.Ordinal);
        string line = probeLines[1];
        Assert.Contains("\"EventId\":{\"Id\":3855,", line, StringComparison.Ordinal);
        Assert.Contains("fake: The database refuses this node, on purpose", line, StringComparison.Ordinal);
        Assert.Contains("\"@l\":\"Warning\"", line, StringComparison.Ordinal);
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

    private sealed class SwitchedCheck : IHealthCheck
    {
        public volatile bool Failing;

        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(Failing
                ? HealthCheckResult.Unhealthy("The database refuses this node, on purpose.")
                : HealthCheckResult.Healthy("Fine."));
    }
}
