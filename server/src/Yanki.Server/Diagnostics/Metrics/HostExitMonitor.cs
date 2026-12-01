using System.ServiceProcess;
using Yanki.Core.Hosting;
using Yanki.Server.Cli;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>
/// T11: tells the service manager why the process ended. When the host begins to stop, the monitor looks at every
/// background service (registered directly or behind the role gate): if one has failed, the stop is that failure's,
/// and the process ends with <see cref="ExitCode.ServiceFailed"/> instead of 0. As a Windows service the failure is also
/// reported to the service control manager in the final <c>SERVICE_STOPPED</c> status (the process's return value is
/// not what the SCM reads), as <see cref="ServiceFailedWin32ExitCode"/>, so the service's recovery actions restart it;
/// a stop the SCM or an operator asked for stays 0.
/// </summary>
/// <remarks>
/// The decision is taken once, at the moment the stop begins (<see cref="IHostApplicationLifetime.ApplicationStopping"/>):
/// a service that fails afterwards, while the host is already stopping, does not turn a requested stop into a failure.
/// A fault that is not a background service's execute task (a mesh loop's guard, which logs at Critical and stops the
/// host itself) marks <see cref="HostFault"/> before it stops the host; the monitor reads that flag the same way.
/// </remarks>
public sealed partial class HostExitMonitor(
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    ILogger<HostExitMonitor> logger,
    HostFault? fault = null) : IHostedService
{
    /// <summary>
    /// The exit code reported to the service control manager when a failure ends the node: ERROR_PROCESS_ABORTED (1067).
    /// It differs from the process exit code (<see cref="ExitCode.ServiceFailed"/>, 4) on purpose: <see cref="ServiceBase"/>
    /// reports its code as a Win32 error (<c>dwWin32ExitCode</c>), and the SCM writes that error's system text in event
    /// 7023. For 4 the text is "The system cannot open the file", which sends an administrator after a file problem;
    /// 1067's text, "The process terminated unexpectedly", is true. With the service's failure flag set, any non-zero
    /// code runs the recovery actions.
    /// </summary>
    public const int ServiceFailedWin32ExitCode = 1067;

    private int _exitCode = Cli.ExitCode.Success;
    private string? _failed;

    /// <summary>The code the process should end with: <see cref="ExitCode.Success"/> unless a background service failed.</summary>
    public int ExitCode => Volatile.Read(ref _exitCode);

    /// <summary>What the stop was decided on: the host fault's source or the failed service's type name; null for a requested stop.</summary>
    public string? FailedSource => Volatile.Read(ref _failed);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStopping.Register(static state => ((HostExitMonitor)state!).Decide(), this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Looks for a host fault or a failed background service and records the exit code; as a Windows service it also
    /// sets <see cref="ServiceFailedWin32ExitCode"/> on the service status.
    /// </summary>
    internal void Decide()
    {
        if ((fault?.Source ?? FindFailedService()) is not { } failed)
        {
            return;
        }

        Volatile.Write(ref _failed, failed);
        Volatile.Write(ref _exitCode, Cli.ExitCode.ServiceFailed);
        LogServiceFailed(logger, failed, Cli.ExitCode.ServiceFailed);
        if (OperatingSystem.IsWindows() && services.GetService<IHostLifetime>() is ServiceBase service)
        {
            service.ExitCode = ServiceFailedWin32ExitCode;
        }
    }

    /// <summary>
    /// The name of a background service whose execute task ended other than successfully (faulted, or cancelled before
    /// any stop: this runs as the stop begins, before the host cancels its services); null when none did.
    /// </summary>
    internal string? FindFailedService()
    {
        foreach (IHostedService hosted in services.GetServices<IHostedService>())
        {
            BackgroundService? background = hosted as BackgroundService ?? Inner(hosted);
            if (background?.ExecuteTask is { IsCompleted: true, IsCompletedSuccessfully: false })
            {
                return background.GetType().Name;
            }
        }

        return null;
    }

    /// <summary>The started inner service of a role gate (<c>RoleGatedHostedService&lt;T&gt;</c>), when it is a background service.</summary>
    private BackgroundService? Inner(IHostedService hosted)
    {
        Type type = hosted.GetType();
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(RoleGatedHostedService<>))
        {
            return null;
        }

        // IsActive: the gate resolved and started the inner singleton; asking for it otherwise would construct it.
        bool active = (bool)(type.GetProperty(nameof(RoleGatedHostedService<IHostedService>.IsActive))?.GetValue(hosted) ?? false);
        return active ? services.GetService(type.GetGenericArguments()[0]) as BackgroundService : null;
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.OperationsFirst + 51, Level = LogLevel.Critical,
        Message = "The host stops because {Service} failed; the process ends with exit code {ExitCode} so that the service manager restarts it.")]
    private static partial void LogServiceFailed(ILogger logger, string service, int exitCode);
}
