using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The fault drill (<c>Yanki:Operations:FaultDrillAfterSeconds</c>): absent or 0 it does not exist on the node; set, it
/// ends a started node through the exit monitor with the failure exit code, as a failed background service does.
/// </summary>
public sealed class FaultDrillTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "drill-" + Guid.NewGuid().ToString("N"));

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
    [InlineData(null)]
    [InlineData("0")]
    public async Task Absent_or_zero_registers_no_drill(string? value)
    {
        string[] settings = value is null ? [] : [$"{FaultDrillService.Key}={value}"];
        await using var app = RoleHost.Build("all", _dataDirectory, settings);

        Assert.DoesNotContain(app.Services.GetServices<IHostedService>(), service => service is FaultDrillService);
    }

    [Fact]
    public async Task A_set_drill_ends_the_started_node_through_the_exit_monitor_with_code_4()
    {
        await using var app = RoleHost.Build("push-relay", _dataDirectory, $"{FaultDrillService.Key}=1");
        var monitor = app.Services.GetRequiredService<HostExitMonitor>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await app.StartAsync(timeout.Token);
        await app.WaitForShutdownAsync(timeout.Token);

        Assert.False(timeout.IsCancellationRequested, "The node did not stop on its own.");
        Assert.Equal((ExitCode.ServiceFailed, nameof(FaultDrillService)), (monitor.ExitCode, monitor.FailedSource));
    }
}
