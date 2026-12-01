using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Hosting;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.UnitTests.Operations;

/// <summary>T11: a fault raised outside a background service's execute task (the mesh loops' guard) ends the process with the failure code.</summary>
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
