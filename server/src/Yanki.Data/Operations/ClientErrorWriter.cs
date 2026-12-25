using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Yanki.Core.Operations;

namespace Yanki.Data.Operations;

/// <summary>
/// The node's queue of accepted client error reports (<see cref="IClientErrorSink"/>): the intake scrubs a report and
/// hands it over here; <see cref="ClientErrorWriter"/> writes the queue in batches. Never blocks: a full queue refuses
/// (the intake answers 503 and the client may send again later).
/// </summary>
public sealed class ClientErrorSink : IClientErrorSink
{
    /// <summary>Reports waiting for the writer.</summary>
    internal const int Capacity = 4_096;

    private readonly Channel<ClientErrorReport> _channel = Channel.CreateBounded<ClientErrorReport>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    /// <inheritdoc />
    public bool TryAccept(ClientErrorReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (_channel.Writer.TryWrite(report))
        {
            return true;
        }

        OperationsMetrics.ClientError(report.Kind, "dropped");
        return false;
    }

    internal ChannelReader<ClientErrorReport> Reader => _channel.Reader;
}

/// <summary>
/// Writes queued client error reports to <c>client_errors</c> (api nodes), up to
/// <see cref="BatchSize"/> per statement, off the request path. A transient failure keeps the batch for
/// <see cref="MaxAttempts"/> rounds; then it is given up and counted as dropped.
/// </summary>
public sealed class ClientErrorWriter(
    ClientErrorSink queue,
    SqlOperationsStore store,
    TimeProvider time,
    ILogger<ClientErrorWriter> logger) : BackgroundService
{
    /// <summary>Most reports one statement inserts.</summary>
    internal const int BatchSize = 200;

    /// <summary>Rounds a batch is tried before it is given up.</summary>
    internal const int MaxAttempts = 5;

    /// <summary>Wait after a failed write.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly List<ClientErrorReport> _batch = new(BatchSize);
    private int _attempts;

    /// <summary>Writes one batch: the kept one, or what is queued now. Returns the reports written.</summary>
    public async Task<int> FlushOnceAsync(CancellationToken cancellationToken)
    {
        while (_batch.Count < BatchSize && queue.Reader.TryRead(out ClientErrorReport? report))
        {
            _batch.Add(report);
        }

        if (_batch.Count == 0)
        {
            return 0;
        }

        try
        {
            await store.WriteClientErrorsAsync(_batch, cancellationToken);
        }
        catch (Exception ex) when (ex is Core.Data.DataUnavailableException or Microsoft.Data.SqlClient.SqlException)
        {
            OperationsLog.WriteFailed(logger, "client error reports", _batch.Count, ex);
            if (ex is Core.Data.DataUnavailableException && ++_attempts < MaxAttempts)
            {
                throw;
            }

            CountAndClear("dropped");
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Not a failure of SQL Server's (a cancellation that is not the stop, say): kept and given up as a transient one is.
            string error = ex.GetType().Name;
            if (++_attempts < MaxAttempts)
            {
                OperationsLog.WriteKept(logger, _batch.Count, "client error reports", error);
                throw;
            }

            string reason = "every attempt failed, the last with " + error;
            OperationsLog.Dropped(logger, _batch.Count, "client error reports", reason);
            CountAndClear("dropped");
            throw;
        }

        int written = _batch.Count;
        CountAndClear("stored");
        return written;
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed batch is kept or given up and counted; the writer must not stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (_batch.Count > 0 || await queue.Reader.WaitToReadAsync(stoppingToken))
            {
                try
                {
                    await FlushOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(RetryDelay, time, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: queued reports are lost with the process (diagnostics, not data).
        }
    }

    private void CountAndClear(string result)
    {
        foreach (IGrouping<string, ClientErrorReport> kind in _batch.GroupBy(static r => r.Kind, StringComparer.Ordinal))
        {
            OperationsMetrics.ClientError(kind.Key, result, kind.Count());
        }

        _batch.Clear();
        _attempts = 0;
    }
}
