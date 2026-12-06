using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files;

/// <summary>
/// Probes the file share every <c>Yanki:Files:ShareProbeIntervalSeconds</c> on <c>api</c> and <c>worker</c> nodes and keeps
/// <see cref="FileShareStatus"/> (M4 exit criterion 10). Each result is also written to <c>file_share_checks</c> when it
/// changes and at least once a minute, so <c>yanki doctor</c> can report access with the service's identity.
/// </summary>
/// <remarks>
/// A probe runs on a thread-pool thread and is awaited at most <c>ShareProbeTimeoutSeconds</c>: a dead SMB share can block
/// a file system call far longer. A probe still blocked when the next tick comes is not doubled; the share stays
/// unavailable until a probe passes.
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
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.ShareProbeIntervalSeconds), time);
        do
        {
            await ProbeOnceAsync(TimeSpan.FromSeconds(settings.ShareProbeTimeoutSeconds), stoppingToken).ConfigureAwait(false);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>One probe, its status and its record (the loop calls it every interval; tests call it directly).</summary>
    public async Task ProbeOnceAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (_running is { IsCompleted: false })
        {
            // The previous probe is still blocked in the file system: the share stays unavailable.
            status.ReportUnavailable();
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

        DateTimeOffset now = time.GetUtcNow();
        status.Record(result, now);
        bool changed = _lastAvailable != result.Available;
        if (changed)
        {
            if (result.Available)
            {
                LogAvailable(logger, (long)result.Elapsed.TotalMilliseconds);
            }
            else
            {
                LogUnavailable(logger, result.FailedStep?.ToString() ?? "unknown", result.ErrorCode ?? 0);
            }

            _lastAvailable = result.Available;
        }

        if (changed || now - _lastRecorded >= RecordInterval)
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
            _recordFailing = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The record is for yanki doctor only; the status above is what the node acts on.
            if (!_recordFailing)
            {
                LogRecordFailed(logger, ex.GetType().Name);
                _recordFailing = true;
            }
        }
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FilesStoreFirst, Level = LogLevel.Warning, Message = "The file share became unavailable (step {Step}, 0x{Code:X8}); uploads and downloads answer 503 until a check passes.")]
    private static partial void LogUnavailable(ILogger logger, string step, int code);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FilesStoreFirst + 1, Level = LogLevel.Information, Message = "The file share is available (check took {ElapsedMs} ms).")]
    private static partial void LogAvailable(ILogger logger, long elapsedMs);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FilesStoreFirst + 2, Level = LogLevel.Warning, Message = "The file share check could not be recorded in SQL ({Error}); yanki doctor will see an old row.")]
    private static partial void LogRecordFailed(ILogger logger, string error);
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
