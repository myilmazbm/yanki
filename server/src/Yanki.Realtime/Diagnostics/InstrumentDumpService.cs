using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Realtime.Configuration;

namespace Yanki.Realtime.Diagnostics;

/// <summary>
/// Runs the <see cref="YankiInstrumentDump"/> of a load or chaos run when <c>Yanki:Realtime:InstrumentDumpPath</c> is
/// set: listens from start and writes the JSON totals to that file at stop (docs/m2-plan.md section 6). Does nothing
/// when the key is unset. A process that is killed writes nothing; the chaos driver reads the survivors' dumps.
/// </summary>
internal sealed partial class InstrumentDumpService(IOptions<RealtimeOptions> options, ILogger<InstrumentDumpService> logger)
    : IHostedService, IDisposable
{
    private readonly string? _path = string.IsNullOrWhiteSpace(options.Value.InstrumentDumpPath) ? null : options.Value.InstrumentDumpPath;
    private YankiInstrumentDump? _dump;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_path is not null)
        {
            _dump = new YankiInstrumentDump();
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

        try
        {
            // Written next to the target first, then moved over it: a reader never sees half a dump.
            string temporary = _path + ".tmp";
            await File.WriteAllTextAsync(temporary, _dump.ToJson(), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogWriteFailed(logger, ex);
        }
    }

    public void Dispose() => _dump?.Dispose();

    [LoggerMessage(EventId = 1580, Level = LogLevel.Information,
        Message = "Instrument dump is on (Yanki:Realtime:InstrumentDumpPath); the totals are written when the node stops.")]
    private static partial void LogStarted(ILogger logger);

    [LoggerMessage(EventId = 1581, Level = LogLevel.Warning, Message = "The instrument dump could not be written.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);
}
