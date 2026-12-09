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
/// <para>The decision is taken once, at the moment the stop begins (<see cref="IHostApplicationLifetime.ApplicationStopping"/>):
/// a service that fails afterwards, while the host is already stopping, does not turn a requested stop into a failure.
/// A fault that is not a background service's execute task (a mesh loop's guard, which logs at Critical and stops the
/// host itself) marks <see cref="HostFault"/> before it stops the host; the monitor reads that flag the same way.</para>
/// <para>M4 (m4-lab-findings (a)): a stop that arrives while the node is still starting is a requested stop too. While
/// the host starts, its start token is linked to <see cref="IHostApplicationLifetime.ApplicationStopping"/>, and every
/// background service started from then on gets that cancelled token: its execute task ends cancelled because of the
/// stop. So the monitor must see the stop when it begins, not after. It is registered as the first hosted service
/// (<see cref="MetricsRegistration"/>), so it watches before any service starts; the host's link to the start token was
/// registered before the monitor's callback and the cancellation runs the newest callback first, so the decision sees the
/// services as they were when the stop began (<c>StopDuringStartTests</c> pins this at three moments of the start). A
/// stop that began before the monitor itself started (the service manager stopped the node before any hosted service
/// started) cannot have been caused by a failed service: only a raised <see cref="HostFault"/> fails it
/// (<see cref="DecideStopBeforeMonitorStarted"/>). One rule with the stop that runs out of its time
/// (m4-audit-fixes-server): a requested stop ends with 0 whenever it arrives and however long it takes
/// (<see cref="Cli.ServeCommand.ServeAsync"/>).</para>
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
    private int _decided;
    private int _startFailed;

    /// <summary>The code the process should end with: <see cref="ExitCode.Success"/> unless a background service failed.</summary>
    public int ExitCode => Volatile.Read(ref _exitCode);

    /// <summary>What the stop was decided on: the host fault's source or the failed service's type name; null for a requested stop.</summary>
    public string? FailedSource => Volatile.Read(ref _failed);

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // The stop began before this first hosted service started: no service has run, none can have failed.
            DecideStopBeforeMonitorStarted();
            return Task.CompletedTask;
        }

        lifetime.ApplicationStopping.Register(static state => ((HostExitMonitor)state!).Decide(), this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The decision for a stop that began before the monitor watched (the host's start was cancelled before this, its
    /// first hosted service, started; or the monitor started after the stop had begun): only a raised host fault fails
    /// it, because no service ran before the stop. Does nothing once a decision was taken.
    /// </summary>
    internal void DecideStopBeforeMonitorStarted()
    {
        if (Volatile.Read(ref _decided) != 0 || fault?.Source is not { } failed)
        {
            Volatile.Write(ref _decided, 1);
            return;
        }

        Fail(failed);
    }

    /// <summary>
    /// The host's start failed for its own reason (M4, m4-lab2-findings): the stop that follows is that failure's, whose
    /// exception gives the process its exit code; the monitor takes no decision for it and writes no 3851.
    /// </summary>
    internal void StartFailed()
    {
        Volatile.Write(ref _startFailed, 1);
        Volatile.Write(ref _decided, 1);
    }

    /// <summary>
    /// Looks for a host fault or a failed background service and records the exit code; as a Windows service it also
    /// sets <see cref="ServiceFailedWin32ExitCode"/> on the service status.
    /// </summary>
    internal void Decide()
    {
        if (Volatile.Read(ref _startFailed) != 0)
        {
            // The start failed for its own reason and its exception ends the process (ServeCommand.EndFailedStart).
            return;
        }

        Volatile.Write(ref _decided, 1);
        if ((fault?.Source ?? FindFailedService()) is not { } failed)
        {
            return;
        }

        Fail(failed);
    }

    private void Fail(string failed)
    {
        Volatile.Write(ref _decided, 1);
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
