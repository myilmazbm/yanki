using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>A provider call still running past its deadline.</summary>
/// <param name="AttachmentId">The file being scanned (<see cref="Guid.Empty"/> for the node's own proof call).</param>
/// <param name="StartedAt">When the call started.</param>
/// <param name="Deadline">The file's scan deadline (completion + <c>Yanki:Files:ScanDeadlineMinutes</c>), or the proof call's
/// (<see cref="ScannerProofAction.ProofCallDeadline"/> after its start).</param>
/// <param name="IsProof">True for the scan of the node's proof (<see cref="ScannerProofAction"/>), not a file's.</param>
public sealed record StuckScanCall(Guid AttachmentId, DateTimeOffset StartedAt, DateTimeOffset Deadline, bool IsProof = false);

/// <summary>
/// The antimalware provider calls running on this node (closing audit, line 3: a scan that hangs). A provider call is
/// synchronous and cannot be cancelled (<see cref="IMalwareScanner.Scan"/>); a call still running at its file's scan
/// deadline is <em>stuck</em>. The file is ended "could not be scanned" (timed out) by the worker's maintenance while the
/// call is still blocked; of the call's later answer only "harmful" is written, every other answer is discarded
/// (<see cref="FileCheckProcessor"/>). Nothing
/// abandons the call's thread or opens another slot: the way out of a stuck provider is a restart of the service.
/// </summary>
/// <remarks>
/// A call counts as stuck from its deadline until it returns, computed on every read: it never clears before the call
/// returns and always clears when it does. The gauge <see cref="YankiInstruments.Files.ScanStuckCalls"/> (minute series
/// <c>files.scan_stuck_calls</c>, which <c>yanki doctor</c> reads) and the <c>files-scanner</c> health entry read it.
/// Singleton, thread-safe.
/// </remarks>
public sealed class ScanCallWatch
{
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Call> _calls = [];
    private long _next;

    /// <summary>Creates the watch and its gauge (reported on <c>worker</c> nodes only).</summary>
    public ScanCallWatch(TimeProvider time, INodeInfo node, IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(meterFactory);
        _time = time;
        Meter meter = meterFactory.Create(YankiInstruments.Meters.Files);
        bool worker = node.HasRole(NodeRole.Worker);
        meter.CreateObservableGauge(
            YankiInstruments.Files.ScanStuckCalls,
            () => worker ? [new Measurement<long>(Stuck().Count)] : Array.Empty<Measurement<long>>(),
            "{call}",
            "Antimalware provider calls running past their file's scan deadline.");
    }

    /// <summary>Records a call about to start. Pass the returned handle to <see cref="End"/> when it returns.</summary>
    public long Begin(Guid attachmentId, DateTimeOffset deadline) => Add(attachmentId, deadline, proof: false);

    /// <summary>
    /// Records the scan of the node's own proof about to start (<see cref="ScannerProofAction"/>): stuck from
    /// <see cref="ScannerProofAction.ProofCallDeadline"/> after its start, like a file's call (health, gauge, doctor), and
    /// said by its own event (4323). Pass the returned handle to <see cref="End"/> when it returns.
    /// </summary>
    public long BeginProof() => Add(Guid.Empty, _time.GetUtcNow() + ScannerProofAction.ProofCallDeadline, proof: true);

    private long Add(Guid attachmentId, DateTimeOffset deadline, bool proof)
    {
        lock (_gate)
        {
            long handle = ++_next;
            _calls[handle] = new Call(attachmentId, _time.GetUtcNow(), deadline, proof);
            return handle;
        }
    }

    /// <summary>Records that the call returned.</summary>
    public void End(long handle)
    {
        lock (_gate)
        {
            _calls.Remove(handle);
        }
    }

    /// <summary>
    /// True while a provider call for <paramref name="attachmentId"/> is running on this node, stuck or not: a second call
    /// for the same file must not start beside it (its claim went stale while the call blocked, and the job came back).
    /// </summary>
    public bool IsRunning(Guid attachmentId)
    {
        lock (_gate)
        {
            foreach (Call call in _calls.Values)
            {
                if (!call.IsProof && call.AttachmentId == attachmentId)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The calls running past their deadline now, oldest deadline first.</summary>
    public IReadOnlyList<StuckScanCall> Stuck()
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_gate)
        {
            return [.. _calls.Values
                .Where(c => c.Deadline <= now)
                .OrderBy(static c => c.Deadline)
                .Select(static c => new StuckScanCall(c.AttachmentId, c.StartedAt, c.Deadline, c.IsProof))];
        }
    }

    /// <summary>
    /// The calls that became stuck since the last call of this method (each one is returned once): the worker's
    /// maintenance writes event 4316 for each.
    /// </summary>
    public IReadOnlyList<StuckScanCall> NewlyStuck()
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_gate)
        {
            var found = new List<StuckScanCall>();
            foreach (Call call in _calls.Values)
            {
                if (call.Deadline <= now && !call.Reported)
                {
                    call.Reported = true;
                    found.Add(new StuckScanCall(call.AttachmentId, call.StartedAt, call.Deadline, call.IsProof));
                }
            }

            return found;
        }
    }

    private sealed class Call(Guid attachmentId, DateTimeOffset startedAt, DateTimeOffset deadline, bool isProof)
    {
        public bool IsProof { get; } = isProof;

        public Guid AttachmentId { get; } = attachmentId;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public DateTimeOffset Deadline { get; } = deadline;

        public bool Reported { get; set; }
    }
}

/// <summary>
/// The scanner's part of the node's health (<c>/readyz</c>, tag <c>ready</c>): degraded while a provider call is stuck
/// (<see cref="ScanCallWatch"/>), while the node's automatic scanner proof keeps failing or cannot run (<see cref="ScannerProofRenewal"/>),
/// never unhealthy: chat does not depend on scanning, files that cannot be scanned end "could not be scanned" at their
/// deadline, and without a proof a detection still counts. Healthy otherwise and on a node that does not scan.
/// </summary>
public sealed class FileScannerHealthCheck(ScanCallWatch watch, ScannerProofRenewal? renewal = null) : IHealthCheck
{
    /// <summary>Name of the check.</summary>
    public const string Name = "files-scanner";

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<StuckScanCall> stuck = watch.Stuck();
        if (stuck.Count > 0)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{stuck.Count} antimalware provider call(s) stuck since {stuck[0].Deadline:u}{(stuck.Any(static c => c.IsProof) ? " (one is the node's own scanner proof)" : string.Empty)}: new files end 'could not be scanned' at their deadline. Restart the service; chat is not affected."),
                data: new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["stuckCalls"] = stuck.Count,
                    ["stuckSince"] = stuck[0].Deadline.UtcDateTime,
                }));
        }

        if (renewal?.FailingSince is { } since)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"The node's automatic scanner proof has been failing since {since:u}: files in which the provider detects nothing end 'not scanned' (detections still count). See 'yanki doctor'."),
                data: new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["proofFailingSince"] = since,
                }));
        }

        if (renewal?.CannotRunReason is { } reason)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                $"The node cannot renew its scanner proof by itself ({reason}): nothing warns before the proof expires, then files in which the provider detects nothing end 'not scanned'. See 'yanki doctor'.",
                data: new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["proofCannotRun"] = reason,
                }));
        }

        return Task.FromResult(HealthCheckResult.Healthy("No antimalware provider call is stuck."));
    }
}
