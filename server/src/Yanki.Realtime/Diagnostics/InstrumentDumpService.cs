using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Diagnostics;
using Yanki.Realtime.Configuration;

namespace Yanki.Realtime.Diagnostics;

/// <summary>
/// Runs the <see cref="YankiInstrumentDump"/> of a load or chaos run when <c>Yanki:Realtime:InstrumentDumpPath</c> is
/// set: listens from start and writes the JSON totals to that file at stop (docs/m2-plan.md section 6). With it runs a
/// <see cref="RuntimeMonitor"/> (collections, thread pool, pause detector) whose state ends the dump, and every pause it
/// finds is logged once, about two seconds after it happened (event 1582). Does nothing when the key is unset. A process
/// that is killed writes no dump; the chaos driver reads the survivors' dumps, and the log has the pauses of every start.
/// </summary>
internal sealed partial class InstrumentDumpService(IOptions<RealtimeOptions> options, ILogger<InstrumentDumpService> logger, TimeProvider timeProvider)
    : IHostedService, IDisposable
{
    private static readonly TimeSpan PausePoll = TimeSpan.FromSeconds(1);

    private readonly string? _path = string.IsNullOrWhiteSpace(options.Value.InstrumentDumpPath) ? null : options.Value.InstrumentDumpPath;
    private readonly CancellationTokenSource _stopping = new();
    private YankiInstrumentDump? _dump;
    private RuntimeMonitor? _runtime;
    private Task? _pauseLog;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_path is not null)
        {
            _runtime = new RuntimeMonitor(new RuntimeMonitorOptions { CollectionLogMax = RuntimeMonitorOptions.DumpCollectionLogMax }, timeProvider);
            _dump = new YankiInstrumentDump { Runtime = _runtime };
            _pauseLog = LogPausesAsync(_runtime, _stopping.Token);
            LogStarted(logger);
        }

        return Task.CompletedTask;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A diagnostic dump that cannot be written must not fail the stop of the node.")]
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_dump is null || _path is null)
        {
            return;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_pauseLog is not null)
        {
            await _pauseLog.ConfigureAwait(false);
        }

        if (_runtime is not null)
        {
            // The last SettleDelay's pauses, which the poll did not take yet: logged once, before the dump is written.
            LogPauses(_runtime.TakePauses(all: true));
        }

        try
        {
            // Written next to the target first, then moved over it: a reader never sees half a dump. The write does not
            // follow the stop's token, so that a requested stop whose time ran out still leaves the run's evidence.
            string temporary = _path + ".tmp";
            await File.WriteAllTextAsync(temporary, _dump.ToJson(), CancellationToken.None).ConfigureAwait(false);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            // A dump that cannot be written is given up; nothing leaves the host's stop.
            LogWriteFailed(logger, ex);
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _dump?.Dispose();
        _runtime?.Dispose();
        _stopping.Dispose();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed look at the pauses is logged and the next one runs; the loop's task is awaited by the stop.")]
    private async Task LogPausesAsync(RuntimeMonitor runtime, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(PausePoll, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    LogPauses(runtime.TakePauses());
                }
                catch (Exception ex)
                {
                    LogPausesFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private void LogPauses(IReadOnlyList<RuntimeMonitor.Pause> pauses)
    {
        foreach (RuntimeMonitor.Pause pause in pauses)
        {
            LogPause(logger, Math.Round(pause.DurationMs), pause.Utc, pause.Kind, Math.Round(pause.DedicatedLatenessMs), Math.Round(pause.ThreadPoolLatenessMs), Math.Round(pause.GcPauseMs), pause.GcGeneration, pause.GcReason ?? "none", pause.GcBlocking);
        }
    }

    [LoggerMessage(EventId = 1580, Level = LogLevel.Information,
        Message = "Instrument dump is on (Yanki:Realtime:InstrumentDumpPath); the totals are written when the node stops.")]
    private static partial void LogStarted(ILogger logger);

    [LoggerMessage(EventId = 1581, Level = LogLevel.Warning, Message = "The instrument dump could not be written.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1583, Level = LogLevel.Warning, Message = "The process pauses could not be read for the log; the next look runs in a second.")]
    private static partial void LogPausesFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1582, Level = LogLevel.Warning,
        Message = "Process pause of {DurationMs} ms at {StartUtc:O} ({Kind}): dedicated thread {DedicatedLateMs} ms late, thread-pool timer {ThreadPoolLateMs} ms late, GC pause {GcPauseMs} ms (generation {Generation}, reason {Reason}, blocking {Blocking}).")]
    private static partial void LogPause(ILogger logger, double durationMs, DateTime startUtc, string kind, double dedicatedLateMs, double threadPoolLateMs, double gcPauseMs, int generation, string reason, bool blocking);
}
