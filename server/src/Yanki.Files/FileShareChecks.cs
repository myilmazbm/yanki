using System.Globalization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files;

/// <summary>
/// Readiness of the file share (<c>/readyz</c>, tag <c>ready</c>; M4 exit criterion 10). Never unhealthy: with the share
/// gone the node stays ready as <em>degraded</em> (HTTP 200), file endpoints answer 503 and chat goes on. No share
/// configured, or not checked yet: healthy.
/// </summary>
public sealed class FileShareHealthCheck(IFileShareStatus status) : IHealthCheck
{
    /// <summary>Name of the check.</summary>
    public const string Name = "files-share";

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(status.State switch
        {
            FileShareState.Available => HealthCheckResult.Healthy(string.Create(
                CultureInfo.InvariantCulture,
                $"The file share is available (last check {status.Latency?.TotalMilliseconds ?? 0:0} ms).")),
            FileShareState.Unavailable => HealthCheckResult.Degraded(
                "The file share is unavailable: uploads and downloads answer 503; chat is not affected."),
            FileShareState.NotConfigured => HealthCheckResult.Healthy("No file share is configured: files are off on this node."),
            _ => HealthCheckResult.Healthy("The file share has not been checked yet."),
        });
}

/// <summary>
/// <c>yanki doctor</c>'s <c>files-share</c> check (M4 exit criterion 10), on <c>api</c> and <c>worker</c> nodes: the share
/// check (root, write, flush, rename, read, delete, latency) with the identity doctor runs as, and the last check the
/// running service recorded with its own identity (<c>file_share_checks</c>). What it finds is said in its result only:
/// it writes none of the node's share events.
/// </summary>
public sealed class FileShareDoctorCheck(
    IBlobStore store,
    IOptions<FilesOptions> options,
    INodeInfo node,
    FileShareCheckStore checks) : IDoctorCheck
{
    /// <summary>A check slower than this is a warning: every part of an upload pays it at least once.</summary>
    public static readonly TimeSpan SlowLatency = TimeSpan.FromMilliseconds(500);

    /// <summary>A service record older than this is stale (the service is not running, or cannot write to SQL).</summary>
    public static readonly TimeSpan StaleRecord = TimeSpan.FromMinutes(5);

    /// <inheritdoc />
    public string Name => "files-share";

    /// <inheritdoc />
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        if (!node.HasRole(NodeRole.Api) && !node.HasRole(NodeRole.Worker))
        {
            return DoctorResult.Ok("Not an api or worker node: the file share is not used here.");
        }

        if (!store.IsConfigured)
        {
            return DoctorResult.Warning("Yanki:Files:ShareUnc is not set: files are off on this node (uploads and downloads answer 503).");
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["share"] = options.Value.ShareUnc,
            ["checkedAs"] = ProcessIdentity.Name(),
        };

        // doctor runs in its own process and writes into the node's log folder: what its check finds goes into its own
        // result below, never into the node's events (a call over its limit writes no 4003 here; m4-share-outage-polish,
        // the lead's decision 2). The node's other share events (4000, 4001, 4002) come from its monitor only, which a
        // doctor process does not start. Ends with this method.
        ShareBlobStore.EnterDiagnosticFlow();
        FileShareProbeResult own = await FileShareProbe.RunAsync(store, cancellationToken).ConfigureAwait(false);
        details["latencyMs"] = Milliseconds(own.Elapsed);
        DoctorResult service = await ServiceRecordAsync(details, cancellationToken).ConfigureAwait(false);

        if (own.NotRun)
        {
            // No free worker for the check is never evidence about the share (m4-share-silence).
            return DoctorResult.Warning($"The file share was not checked for {details["checkedAs"]}: {own.Error} Run doctor again.", details);
        }

        if (!own.Available)
        {
            details["failedStep"] = own.FailedStep?.ToString() ?? "unknown";
            if (own.ErrorCode is { } code)
            {
                details["error"] = string.Create(CultureInfo.InvariantCulture, $"0x{code:X8}");
            }

            return DoctorResult.Error(
                $"The file share failed at step {details["failedStep"]} for {details["checkedAs"]}: {own.Error}",
                details);
        }

        if (service.Severity != DoctorSeverity.Ok)
        {
            return service with { Details = details };
        }

        if (own.Elapsed > SlowLatency)
        {
            return DoctorResult.Warning(
                $"The file share works but is slow: one check took {details["latencyMs"]} ms (more than {SlowLatency.TotalMilliseconds:0} ms).",
                details);
        }

        return DoctorResult.Ok("The file share can be written, renamed, read and deleted.", details);
    }

    private async Task<DoctorResult> ServiceRecordAsync(Dictionary<string, string> details, CancellationToken cancellationToken)
    {
        (Core.Domain.FileShareCheck Check, TimeSpan Age)? record;
        try
        {
            record = await checks.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            details["service"] = "not read (SQL is unreachable; see the sql check)";
            return DoctorResult.Ok(string.Empty);
        }

        if (record is not { } found)
        {
            details["service"] = "no record";
            return DoctorResult.Warning(
                "This identity can use the file share, but the service has recorded no share check yet (it has not run since M4): " +
                "start it and run doctor again to see the service account's access.");
        }

        details["serviceIdentity"] = found.Check.Identity;
        details["serviceCheckedAgo"] = string.Create(CultureInfo.InvariantCulture, $"{found.Age.TotalSeconds:0} s");
        if (!found.Check.Available)
        {
            details["serviceFailedStep"] = found.Check.FailedStep?.ToString() ?? "unknown";
            return DoctorResult.Error(
                $"The service ({found.Check.Identity}) cannot use the file share: its last check failed at step {details["serviceFailedStep"]}.");
        }

        details["serviceLatencyMs"] = found.Check.LatencyMs?.ToString(CultureInfo.InvariantCulture) ?? "?";
        return found.Age > StaleRecord
            ? DoctorResult.Warning(
                $"The service's last share check is {details["serviceCheckedAgo"]} old: the service is not running or cannot write to SQL.")
            : DoctorResult.Ok(string.Empty);
    }

    private static string Milliseconds(TimeSpan elapsed) =>
        Math.Ceiling(elapsed.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
}
