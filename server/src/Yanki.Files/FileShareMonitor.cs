using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files;

/// <summary>
/// Probes the file share every <c>Yanki:Files:ShareProbeIntervalSeconds</c> on <c>api</c> and <c>worker</c> nodes and keeps
/// <see cref="FileShareStatus"/> (M4 exit criterion 10). Each result is also written to <c>file_share_checks</c> when it
/// changes and at least once a minute, so <c>yanki doctor</c> can report access with the service's identity; a store call
/// that finds the share unreachable between two probes has its finding written then, once per change of state (M4,
/// m4-lab2-findings).
/// </summary>
/// <remarks>
/// A probe is awaited at most <c>ShareProbeTimeoutSeconds</c>: a dead SMB share can block a file system call far longer.
/// Its file system calls run on the store's check lane (a worker of its own, never behind request calls), each within the same
/// limit (m4-share-silence), so no thread-pool thread waits in them. A probe still running when the next tick comes is not
/// doubled; the share stays unavailable until a probe passes. A probe that could not run (its worker still held by an
/// earlier probe's call, <see cref="FileShareProbeResult.NotRun"/>) changes nothing.
/// </remarks>
public sealed partial class FileShareMonitor(
    IBlobStore store,
    FileShareStatus status,
    FileShareCheckStore checks,
    IOptions<FilesOptions> options,
    INodeInfo node,
    TimeProvider time,
    ILogger<FileShareMonitor> logger) : BackgroundService
{
    /// <summary>The row in <c>file_share_checks</c> is rewritten at least this often while nothing changes.</summary>
    public static readonly TimeSpan RecordInterval = TimeSpan.FromMinutes(1);

    private Task<FileShareProbeResult>? _running;
    private bool? _lastAvailable;
    private DateTimeOffset _lastRecorded = DateTimeOffset.MinValue;
    private bool _recordFailing;
    private bool? _recordedAvailable;
    private readonly LogRateGate _turnGate = new(TimeSpan.FromMinutes(1), time);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!node.HasRole(NodeRole.Api) && !node.HasRole(NodeRole.Worker))
        {
            return;
        }

        if (!store.IsConfigured)
        {
            status.SetNotConfigured();
            return;
        }

        FilesOptions settings = options.Value;
        var timeout = TimeSpan.FromSeconds(settings.ShareProbeTimeoutSeconds);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.ShareProbeIntervalSeconds), time);
        await ProbeSafelyAsync(timeout, stoppingToken).ConfigureAwait(false);
        Task<bool>? tick = null;
        while (true)
        {
            // Between two probes, a store call that changes the known state to unavailable has its finding recorded at
            // once (M4, m4-lab2-findings); the probe's own rule is unchanged.
            tick ??= timer.WaitForNextTickAsync(stoppingToken).AsTask();
            Task outage = status.CallOutageSignal;
            if (await Task.WhenAny(tick, outage).ConfigureAwait(false) == outage)
            {
                await RecordCallOutageAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            bool more = await tick.ConfigureAwait(false);
            tick = null;
            if (!more)
            {
                return;
            }

            await ProbeSafelyAsync(timeout, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>One turn of the loop: a check that fails in a way it does not expect says nothing about the share, and the next one runs.</summary>
    private async Task ProbeSafelyAsync(TimeSpan timeout, CancellationToken stoppingToken)
    {
        try
        {
            await ProbeOnceAsync(timeout, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            if (_turnGate.TryEnter(out long suppressed))
            {
                string error = ex.GetType().Name;
                LogCheckFailed(logger, error, suppressed);
            }
        }
    }

    /// <summary>
    /// Records what a store call found when it changed the node's known state to unavailable (the row of
    /// <c>file_share_checks</c> that <c>yanki doctor</c> reads), once per change; nothing when a probe recorded a newer
    /// state meanwhile. The monitor's loop calls it when the status signals; tests call it directly.
    /// </summary>
    public async Task RecordCallOutageAsync(CancellationToken cancellationToken)
    {
        if (status.TakeCallOutage() is not { } found)
        {
            return;
        }

        await RecordAsync(found, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One probe, its status and its record (the loop calls it every interval; tests call it directly).</summary>
    public async Task ProbeOnceAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_running is { IsCompleted: false })
        {
            // The previous probe is still blocked in the file system: the share stays unavailable.
            status.MarkUnavailable();
            return;
        }

        _running = Task.Run(() => FileShareProbe.RunAsync(store, CancellationToken.None), CancellationToken.None);
        FileShareProbeResult result;
        try
        {
            result = await _running.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            result = FileShareProbeResult.TimedOut(timeout);
        }

        if (result.NotRun)
        {
            // The check's own worker is still held by a call of an earlier check (one that exceeded its limit, so the share
            // is already unavailable and recorded so): nothing was learnt about the share; status, events and record stay.
            return;
        }

        DateTimeOffset now = time.GetUtcNow();

        // A store call over its limit (event 4003) made the share unavailable since the last check: a passing check answers
        // it with 4001 even when the last check passed too (m4-share-silence).
        bool timeoutOpen = result.Available && status.TakeOpenTimeout();
        status.Record(result, now);
        bool changed = _lastAvailable != result.Available;
        if (changed || timeoutOpen)
        {
            if (result.Available)
            {
                // 4001 reaches the Application log by its id. It is written at the process's first passing check (once
                // per start: a process cannot know whether the one before it left a 4000 open) and after that only to
                // answer a 4000; so a 4000 of a node is closed by that node's next 4001 (m4-lab2-findings, the lead's
                // decision).
                long elapsedMs = (long)result.Elapsed.TotalMilliseconds;
                bool firstCheck = _lastAvailable is null;
                LogAvailable(logger, elapsedMs, firstCheck);
            }
            else
            {
                string step = result.FailedStep?.ToString() ?? "unknown";
                int code = result.ErrorCode ?? 0;
                LogUnavailable(logger, step, code);
            }

            _lastAvailable = result.Available;
        }

        // The row is written when it would say something else than the probe found (a store call may have recorded an
        // outage since the last probe), and at least once a minute.
        if (changed || _recordedAvailable != result.Available || now - _lastRecorded >= RecordInterval)
        {
            await RecordAsync(result, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RecordAsync(FileShareProbeResult result, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await checks.WriteAsync(node.NodeId, ProcessIdentity.Name(), result, cancellationToken).ConfigureAwait(false);
            _lastRecorded = now;
            _recordedAvailable = result.Available;
            _recordFailing = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The record is for yanki doctor only; the status above is what the node acts on.
            if (!_recordFailing)
            {
                string error = ex.GetType().Name;
                LogRecordFailed(logger, error);
                _recordFailing = true;
            }
        }
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FilesStoreFirst, Level = LogLevel.Warning, Message = "The file share became unavailable (step {Step}, 0x{Code:X8}); uploads and downloads answer 503 until a check passes.")]
    private static partial void LogUnavailable(ILogger logger, string step, int code);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileShareAvailableAgain, Level = LogLevel.Information, Message = "The file share is available (check took {ElapsedMs} ms; the process's first check: {FirstCheck}).")]
    private static partial void LogAvailable(ILogger logger, long elapsedMs, bool firstCheck);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FilesStoreFirst + 2, Level = LogLevel.Warning, Message = "The file share check could not be recorded in SQL ({Error}); yanki doctor will see an old row.")]
    private static partial void LogRecordFailed(ILogger logger, string error);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FilesStoreFirst + 4, Level = LogLevel.Warning, Message = "A check of the file share failed unexpectedly ({Error}); the share's state stays and the next check runs at its time ({Suppressed} more since the last line).")]
    private static partial void LogCheckFailed(ILogger logger, string error, long suppressed);
}

/// <summary>The Windows identity of this process, as <c>DOMAIN\name</c>.</summary>
internal static class ProcessIdentity
{
    public static string Name()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return identity.Name;
        }

        return $@"{Environment.UserDomainName}\{Environment.UserName}";
    }
}
