using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;

namespace Yanki.Data.Lineage;

/// <summary>
/// <see cref="IHistoryLineage"/>: reads the store when the node starts and then every <see cref="RefreshInterval"/>
/// (<see cref="RetryInterval"/> while it has no value), never for a request. A failed read keeps the last value.
/// </summary>
public sealed partial class HistoryLineage(IHistoryLineageStore store, TimeProvider timeProvider, ILogger<HistoryLineage> logger)
    : BackgroundService, IHistoryLineage
{
    /// <summary>How long a node may serve the value of before.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>The wait after a failed read while the node has no value to serve.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    private readonly TaskCompletionSource _firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _started;
    private volatile string? _current;
    private bool _failing;

    /// <inheritdoc />
    public ValueTask<string?> GetAsync(CancellationToken cancellationToken) =>
        !_started || _firstRead.Task.IsCompleted ? new ValueTask<string?>(_current) : WaitAsync(cancellationToken);

    /// <inheritdoc />
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _started = true;
        return base.StartAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await RefreshAsync(stoppingToken);
                _firstRead.TrySetResult();
                await Task.Delay(_current is null ? RetryInterval : RefreshInterval, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The node stops.
        }
        finally
        {
            _firstRead.TrySetResult();
        }
    }

    private async ValueTask<string?> WaitAsync(CancellationToken cancellationToken)
    {
        await _firstRead.Task.WaitAsync(cancellationToken);
        return _current;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The value of before stays; the next interval reads again.")]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            HistoryLineageRead read = await store.ReadAsync(cancellationToken);
            if (read.RestoreNoticed)
            {
                LogRestoreNoticed(logger);
            }

            _current = read.Value;
            _failing = false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (!_failing)
            {
                LogReadFailed(logger, ex);
            }

            _failing = true;
        }
    }

    [LoggerMessage(EventId = YankiLogEventIds.OperationsFirst + 7, Level = LogLevel.Warning,
        Message = "The database was restored since the nodes last ran on it: every client drops its stored conversations and loads them again.")]
    private static partial void LogRestoreNoticed(ILogger logger);

    [LoggerMessage(EventId = YankiLogEventIds.OperationsFirst + 8, Level = LogLevel.Warning,
        Message = "Whether the database was restored could not be read; /sync keeps the last known lineage (none before the first read). Tried again; written once until a read succeeds.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);
}
