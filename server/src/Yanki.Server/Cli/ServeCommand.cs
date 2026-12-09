using Yanki.Server.Diagnostics.Metrics;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki serve</c> — and the default command, so the Windows service command line carries only
/// options (<c>--data-dir</c>) and no command.
/// </summary>
internal static class ServeCommand
{
    /// <summary>Builds the host, wires the modules and serves until shutdown.</summary>
    /// <param name="arguments">Parsed command line values.</param>
    /// <param name="cancellationToken">Cancelled on Ctrl+C or service stop.</param>
    /// <returns>The exit code of <see cref="ServeAsync"/>.</returns>
    public static async Task<int> RunAsync(HostStartupArguments arguments, CancellationToken cancellationToken)
    {
        var builder = YankiHostFactory.CreateBuilder(arguments);

        Modules.AddModules(builder);

        // The drain runs in StoppingAsync, which the host awaits on every hosted service before any
        // StopAsync (Kestrel's included), so the node drains while it still serves.
        builder.Services.AddHostedService<DrainHostedService>();

        await using var app = builder.Build();

        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);

        return await ServeAsync(app, cancellationToken);
    }

    /// <summary>Starts a built node, serves until it stops and returns the process's exit code.</summary>
    /// <param name="app">The built, configured and mapped node.</param>
    /// <param name="cancellationToken">Cancelled on Ctrl+C or service stop.</param>
    /// <returns>
    /// <see cref="ExitCode.Success"/> after a requested stop, also one that arrives while the node is still starting or
    /// one that runs out of time; <see cref="ExitCode.ServiceFailed"/> when the host stopped because a background service
    /// or a mesh loop failed (<see cref="HostExitMonitor"/>).
    /// </returns>
    /// <remarks>
    /// One rule for every stop (M4, m4-lab-findings (a), with m4-audit-fixes-server's stop that runs out of time): once a
    /// stop has begun, a cancellation that surfaces from the host is that stop's, and the exit code is the monitor's
    /// decision, taken at the moment the stop began. A start that is cancelled although no stop has begun (a hosted
    /// service's own timeout, say) is not a stop: it is reported as a failure. A listener's bind that Windows refused
    /// (10013, 10048) ends the start as a <see cref="ListenerBindRefusedException"/> whose message is the one line of event
    /// 3854 (M4, m4-bind-refused). Any other exception from the start (a certificate that cannot be used, a hosted service
    /// that throws) propagates unchanged to the command line, which reports it with its own exit code.
    /// </remarks>
    internal static async Task<int> ServeAsync(WebApplication app, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Resolved before the host runs: whoever owns the host (a test factory, say) may dispose its services as it
        // stops it, and the monitor's decision is a field of the singleton that outlives the container.
        var exitMonitor = app.Services.GetService<HostExitMonitor>();
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        bool StopBegan() => lifetime.ApplicationStopping.IsCancellationRequested || cancellationToken.IsCancellationRequested;

        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch (OperationCanceledException ex) when (!StopBegan())
        {
            EndFailedStart(exitMonitor, lifetime);
            throw new InvalidOperationException(
                "The node's start was cancelled although no stop was requested; see the exception for what cancelled it.", ex);
        }
        catch (OperationCanceledException)
        {
            // A stop that arrived while the node was still starting: the host gave up the rest of its start. The monitor
            // decided at the moment the stop began; if it had not started yet, nothing but a host fault can fail the stop.
            exitMonitor?.DecideStopBeforeMonitorStarted();
            return exitMonitor?.ExitCode ?? ExitCode.Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // M4 (m4-bind-refused): a listener whose port Windows refused ends the start with one line (event 3854); any
            // other failure propagates unchanged, with its stack trace.
            ListenerBindRefusedException? refused = await ListenerBindReporting.TryReportAsync(app.Services, ex);
            EndFailedStart(exitMonitor, lifetime);
            if (refused is not null)
            {
                throw refused;
            }

            throw;
        }

        try
        {
            await app.WaitForShutdownAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (StopBegan())
        {
            // A stop that ran out of its time: still the stop that was decided when it began.
        }

        return exitMonitor?.ExitCode ?? ExitCode.Success;
    }

    /// <summary>
    /// A start that failed for its own reason (a refused bind, a certificate, a hosted service that threw): the host's stop
    /// begins now, while its services still exist (M4, m4-lab2-findings). The host does not stop itself after a failed start,
    /// so without this the disposal of the container cancelled the background services that were already running (the file
    /// share monitor's timer, say) while no stop had begun: the host logged each cancellation as "BackgroundService failed",
    /// stopped the application because of it, and the exit monitor's stop callback then ran against the disposed container
    /// ("An error occurred stopping the application"): three lines with stacks after every refused bind, which the service
    /// manager retries every thirty seconds. With the stop begun, the host counts those cancellations as the stop's and logs
    /// nothing. The exit code stays the failure's (the exception the command line reports): the monitor takes no decision
    /// for this stop, so it never names a service the start's failure cancelled. A background service that had really
    /// failed before is still logged by the host when it failed. No drain: the node never served.
    /// </summary>
    private static void EndFailedStart(HostExitMonitor? exitMonitor, IHostApplicationLifetime lifetime)
    {
        exitMonitor?.StartFailed();
        lifetime.StopApplication();
    }
}
