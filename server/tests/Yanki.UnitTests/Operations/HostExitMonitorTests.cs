using System.ServiceProcess;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Hosting;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.UnitTests.Operations;

/// <summary>
/// T11: a fault raised outside a background service's execute task (the mesh loops' guard) ends the process with the failure
/// code; as a Windows service the service manager is told ERROR_PROCESS_ABORTED instead.
/// </summary>
public sealed class HostExitMonitorTests
{
    [Fact]
    public void A_raised_host_fault_turns_the_stop_into_the_failure_exit_code()
    {
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        var fault = new HostFault();
        var monitor = new HostExitMonitor(services, new Lifetime(), NullLogger<HostExitMonitor>.Instance, fault);

        monitor.Decide();
        Assert.Equal(ExitCode.Success, monitor.ExitCode);

        fault.Raise("mesh.membership");
        fault.Raise("mesh.maintenance");
        monitor.Decide();
        Assert.Equal((ExitCode.ServiceFailed, "mesh.membership"), (monitor.ExitCode, fault.Source));
    }

    [Fact]
    public void As_a_windows_service_the_failure_reports_error_process_aborted_and_the_process_code_stays_4()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // ServiceBase is Windows only, like the service.
        }

        Assert.Equal(1067, HostExitMonitor.ServiceFailedWin32ExitCode); // ERROR_PROCESS_ABORTED: its system text is true.
        using var service = new ServiceLifetime();
        using ServiceProvider services = new ServiceCollection().AddSingleton<IHostLifetime>(service).BuildServiceProvider();
        var fault = new HostFault();
        var monitor = new HostExitMonitor(services, new Lifetime(), NullLogger<HostExitMonitor>.Instance, fault);

        monitor.Decide();
        Assert.Equal((ExitCode.Success, 0), (monitor.ExitCode, service.ExitCode));

        fault.Raise("mesh.membership");
        monitor.Decide();
        Assert.Equal((ExitCode.ServiceFailed, HostExitMonitor.ServiceFailedWin32ExitCode), (monitor.ExitCode, service.ExitCode));
    }

    /// <summary>Stands in for the .NET Windows service lifetime, which is a <see cref="ServiceBase"/> registered as the host lifetime.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class ServiceLifetime : ServiceBase, IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
