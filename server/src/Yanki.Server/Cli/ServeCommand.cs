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
    /// <returns>
    /// <see cref="ExitCode.Success"/> after a requested shutdown; <see cref="ExitCode.ServiceFailed"/> when the host
    /// stopped because a background service failed (<see cref="Diagnostics.Metrics.HostExitMonitor"/>).
    /// </returns>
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

        // Resolved before the host runs: whoever owns the host (a test factory, say) may dispose its services as it
        // stops it, and the monitor's decision is a field of the singleton that outlives the container.
        var exitMonitor = app.Services.GetService<Diagnostics.Metrics.HostExitMonitor>();

        await app.StartAsync(cancellationToken);
        await app.WaitForShutdownAsync(cancellationToken);

        return exitMonitor?.ExitCode ?? ExitCode.Success;
    }
}
