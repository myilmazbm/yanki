using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>
/// <c>yanki doctor</c>'s <c>files-scanner</c> check (M4 exit lines 3 and 10; plan T10 "Yayın", T13): is scanning on, is an
/// antimalware provider registered, does this node hold a valid proof and for what size, which live nodes scan (with their
/// proofs) and which publish, and how many files could not be scanned or were not scanned in the last 24 hours. It scans
/// nothing; the proof is made by <c>yanki doctor --prove-scanner</c> (<see cref="ScannerProofAction"/>).
/// </summary>
public sealed class FileScannerDoctorCheck(
    IOptions<FilesOptions> options,
    INodeInfo node,
    IMalwareScanner scanner,
    ScannerProofStore proofs,
    FilePolicyReader policies,
    FileCheckStore checks,
    IServiceProvider services,
    TimeProvider time) : IDoctorCheck
{
    /// <summary>The window of the "could not be scanned" signal.</summary>
    public static readonly TimeSpan SignalWindow = TimeSpan.FromHours(24);

    /// <summary>How long a node counts as live for the scanners and publishers lists (cluster heartbeat).</summary>
    public static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(2);

    /// <inheritdoc />
    public string Name => "files-scanner";

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A doctor check never throws; a failed read is reported as the check's result.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        bool scanning = options.Value.ScanWithAmsi;
        bool worker = node.HasRole(NodeRole.Worker);
        details["scanning"] = scanning ? "on" : "off";
        details["thisNodeScans"] = worker ? "yes" : "no (no worker role)";
        details["thisNodePublishes"] = !worker
            ? "n/a"
            : node.HasRole(NodeRole.Api) ? "directly (api role)" : "through file-verdict-publish jobs taken by api nodes";

        ScannerProvider? provider = scanner.ReadProvider();
        details["provider"] = provider?.Identity ?? "none registered";
        details["providerVersion"] = provider?.Version ?? "-";

        ScannerProof? own;
        EffectiveFilePolicy policy;
        IReadOnlyList<ScannerProof> all;
        try
        {
            policy = await policies.GetAsync(cancellationToken).ConfigureAwait(false);
            own = await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
            all = await proofs.ReadAllAsync(cancellationToken).ConfigureAwait(false);
            await DescribeClusterAsync(details, all, policy, cancellationToken).ConfigureAwait(false);
            await SignalAsync(details, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DoctorResult.Error($"The scanner's state could not be read from SQL ({ex.GetType().Name}); see the sql check.", details);
        }

        details["fileLimitBytes"] = policy.MaxFileBytes.ToString(CultureInfo.InvariantCulture);
        ProofStatus status = ScannerProofs.Evaluate(own, provider, policy.MaxFileBytes);
        details["proof"] = ScannerProofs.Describe(status);
        if (own is not null)
        {
            details["provenBytes"] = own.ProvenSizeBytes.ToString(CultureInfo.InvariantCulture);
            details["proofCheckedAt"] = own.CheckedAt.ToString("u", CultureInfo.InvariantCulture);

            // Shown only: no maximum age is enforced yet (a decision of the lead after the laboratory, K8). The registration a
            // proof is matched to does not change when real-time protection is turned off or the engine is updated.
            TimeSpan age = time.GetUtcNow().UtcDateTime - DateTime.SpecifyKind(own.CheckedAt, DateTimeKind.Utc);
            details["proofAgeDays"] = Math.Max(0, (int)age.TotalDays).ToString(CultureInfo.InvariantCulture);
        }

        if (!worker)
        {
            return DoctorResult.Ok("Not a worker node: files are checked and scanned on worker nodes.", details);
        }

        if (!scanning)
        {
            return DoctorResult.Warning(
                "Scanning is off (Yanki:Files:ScanWithAmsi): files end 'not scanned' and are downloadable only if the file policy allows it.",
                details);
        }

        if (provider is null)
        {
            return DoctorResult.Error("No antimalware (AMSI) provider is registered: files end 'not scanned'.", details);
        }

        if (status != ProofStatus.Valid)
        {
            return DoctorResult.Error(
                $"No valid scanner proof on this node ({ScannerProofs.Describe(status)}): files end 'not scanned'. Run 'yanki doctor --prove-scanner'.",
                details);
        }

        if (details.TryGetValue("failedLast24h", out string? failed) && failed != "0")
        {
            return DoctorResult.Warning(
                $"{failed} file(s) could not be scanned in the last 24 hours (admin panel: files that could not be scanned).",
                details);
        }

        return DoctorResult.Ok(
            string.Create(CultureInfo.InvariantCulture, $"Scanning is on and proven up to {own!.ProvenSizeBytes:N0} bytes on this node."),
            details);
    }

    private async Task DescribeClusterAsync(
        Dictionary<string, string> details,
        IReadOnlyList<ScannerProof> all,
        EffectiveFilePolicy policy,
        CancellationToken cancellationToken)
    {
        if (services.GetService<IClusterNodeRegistry>() is not { } registry)
        {
            return;
        }

        IReadOnlyList<ClusterNodeInfo> live = await registry.ListAliveAsync(LiveWindow, cancellationToken).ConfigureAwait(false);
        var byNode = all.ToDictionary(static p => p.NodeId, StringComparer.Ordinal);

        // Another node's provider is not readable from here; its proof is judged by its row (detected, size) only, and
        // the provider it names is shown so an operator can compare.
        details["scanners"] = Join(live
            .Where(static n => (n.Roles & NodeRole.Worker) == NodeRole.Worker)
            .Select(n => byNode.TryGetValue(n.NodeId, out ScannerProof? p)
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{n.NodeId} (proof {(p.Detected ? "detected" : "NOT detected")}, {p.ProvenSizeBytes:N0} bytes{(p.ProvenSizeBytes < policy.MaxFileBytes ? ", below the file limit" : string.Empty)})")
                : n.NodeId + " (no proof)"));
        details["publishers"] = Join(live.Where(static n => (n.Roles & NodeRole.Api) == NodeRole.Api).Select(static n => n.NodeId));
    }

    private async Task SignalAsync(Dictionary<string, string> details, CancellationToken cancellationToken)
    {
        DateTime since = time.GetUtcNow().UtcDateTime - SignalWindow;
        details["failedLast24h"] = (await checks.CountSinceAsync(ScanStatus.Failed, since, cancellationToken).ConfigureAwait(false))
            .ToString(CultureInfo.InvariantCulture);
        details["notScannedLast24h"] = (await checks.CountSinceAsync(ScanStatus.Skipped, since, cancellationToken).ConfigureAwait(false))
            .ToString(CultureInfo.InvariantCulture);
    }

    private static string Join(IEnumerable<string> values)
    {
        string joined = string.Join(", ", values);
        return joined.Length == 0 ? "none live" : joined;
    }
}
