using System.Globalization;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>
/// The fault drill (<see cref="OperationsOptions.FaultDrillAfterSeconds"/>): a background service that fails on purpose
/// that many seconds after the host started, so that the restart rehearsal can see a healthy node end with exit code 4
/// and the service manager start it again. It takes the path a real failure takes: its execute task faults, the host
/// stops itself (the default <c>BackgroundServiceExceptionBehavior.StopHost</c>) and <see cref="HostExitMonitor"/>
/// finds the failed service and sets the code. Registered only when the option is above 0 (<see cref="IsArmed"/>), so
/// a node without it carries nothing of the drill; one instance per host, so it fires at most once per process.
/// </summary>
public sealed partial class FaultDrillService(
    IOptions<OperationsOptions> options,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<FaultDrillService> logger) : BackgroundService
{
    /// <summary>The configuration key of the drill (for messages; never a value).</summary>
    public const string Key = OperationsOptions.SectionName + ":" + nameof(OperationsOptions.FaultDrillAfterSeconds);

    /// <summary>
    /// Whether the configuration asks for the drill: the key holds a whole number above 0. A value that does not parse
    /// or is out of range is not armed here; binding and validation refuse it at start (exit code 3).
    /// </summary>
    public static bool IsArmed(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return int.TryParse(configuration[Key], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds) && seconds > 0;
    }

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        LogArmed(logger, Key, options.Value.FaultDrillAfterSeconds);
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int seconds = options.Value.FaultDrillAfterSeconds;
        if (seconds <= 0)
        {
            return;
        }

        // "After it started": counted from ApplicationStarted (every hosted service started, the listeners bound), so a
        // slow start (migrations, the search index) does not eat the interval and the failure never lands in StartAsync.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (lifetime.ApplicationStarted.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), started))
        {
            await started.Task.WaitAsync(stoppingToken);
        }

        await Task.Delay(TimeSpan.FromSeconds(seconds), time, stoppingToken);
        LogFiring(logger, Key);
        throw new InvalidOperationException(
            $"Fault drill: {Key} is set, so this node fails on purpose {seconds.ToString(CultureInfo.InvariantCulture)} s after it started. Remove the setting for normal operation.");
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.OperationsFirst + 52, Level = LogLevel.Warning,
        Message = "FAULT DRILL ARMED: {Key} is {Seconds}; this node will stop itself with exit code 4 that many seconds after every start. It exists for the restart rehearsal only; remove it for normal operation.")]
    private static partial void LogArmed(ILogger logger, string key, int seconds);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.OperationsFirst + 53, Level = LogLevel.Warning,
        Message = "FAULT DRILL: the node fails now on purpose ({Key}).")]
    private static partial void LogFiring(ILogger logger, string key);
}
