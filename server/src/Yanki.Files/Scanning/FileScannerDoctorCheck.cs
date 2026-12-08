using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>
/// <c>yanki doctor</c>'s <c>files-scanner</c> check (M4 exit lines 3 and 10; plan T10 "Yayın", T13): is scanning on, is an
/// antimalware provider registered, does this node hold a valid proof and for what size, which live nodes scan (with their
/// proofs) and which publish, when the proof expires, Microsoft Defender's own status where the provider is Defender alone,
/// how many files could not be scanned or were not scanned in the last 24 hours, and whether the running service has
/// provider calls stuck past their deadline (its minute series <see cref="StuckCallsSeries"/>), and whether the node
/// renews its proof by itself (<see cref="ScannerProofRenewal"/>, <c>proofRenewal</c>). It scans nothing; the proof is
/// made by the running worker itself or by <c>yanki doctor --prove-scanner</c> (<see cref="ScannerProofAction"/>).
/// </summary>
/// <remarks>
/// M4 (m4-lab-findings (e)): the line is not stricter than the <c>files-share</c> line. While no file share is configured
/// on this node (<c>Yanki:Files:ShareUnc</c> empty: files are off, uploads and downloads answer 503) nothing can reach the
/// scanner, so what would be an Error is a Warning that says so and keeps the reason; with a share configured the line is
/// what it was.
/// </remarks>
public sealed class FileScannerDoctorCheck(
    IOptions<FilesOptions> options,
    INodeInfo node,
    IMalwareScanner scanner,
    ScannerProofStore proofs,
    DefenderStatusMonitor defender,
    FilePolicyReader policies,
    FileCheckStore checks,
    IServiceProvider services,
    TimeProvider time,
    IBlobStore store,
    IHostEnvironment? environment = null) : IDoctorCheck
{
    /// <summary>The window of the "could not be scanned" signal.</summary>
    public static readonly TimeSpan SignalWindow = TimeSpan.FromHours(24);

    /// <summary>How long a node counts as live for the scanners and publishers lists (cluster heartbeat).</summary>
    public static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The minute series (<c>metrics_1m</c>) of <see cref="Core.Diagnostics.YankiInstruments.Files.ScanStuckCalls"/>: how the
    /// running service tells this command about its stuck provider calls.
    /// </summary>
    public const string StuckCallsSeries = "files.scan_stuck_calls";

    /// <summary>A stuck-calls row older than this says nothing about now (a minute is written within about two).</summary>
    public static readonly TimeSpan StuckCallsRecent = TimeSpan.FromMinutes(5);

    /// <summary>How far back "stuck since" is looked for.</summary>
    public static readonly TimeSpan StuckCallsLookBack = TimeSpan.FromDays(7);

    /// <inheritdoc />
    public string Name => "files-scanner";

    /// <inheritdoc />
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        DoctorResult result = await RunCoreAsync(cancellationToken).ConfigureAwait(false);
        if (result.Severity != DoctorSeverity.Error || store.IsConfigured)
        {
            return result;
        }

        var details = result.Details is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(result.Details, StringComparer.Ordinal);
        details["share"] = "not configured";
        return DoctorResult.Warning(
            "Files are off on this node (Yanki:Files:ShareUnc is not set), so nothing is scanned here; once a share is configured " +
            "this is an error: " + result.Message,
            details);
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A doctor check never throws; a failed read is reported as the check's result.")]
    private async Task<DoctorResult> RunCoreAsync(CancellationToken cancellationToken)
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
        (int Count, DateTime? Since)? stuck = null;
        try
        {
            policy = await policies.GetAsync(cancellationToken).ConfigureAwait(false);
            own = await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
            all = await proofs.ReadAllAsync(cancellationToken).ConfigureAwait(false);
            await DescribeClusterAsync(details, all, cancellationToken).ConfigureAwait(false);
            await SignalAsync(details, cancellationToken).ConfigureAwait(false);
            if (worker)
            {
                DateTime now = time.GetUtcNow().UtcDateTime;
                stuck = await checks.ReadStuckCallsAsync(node.NodeId, StuckCallsSeries, now - StuckCallsRecent, now - StuckCallsLookBack, cancellationToken)
                    .ConfigureAwait(false);
                details["stuckCalls"] = stuck is { } s
                    ? s.Count.ToString(CultureInfo.InvariantCulture)
                    : "unknown (the service wrote no minute row lately: not running, or SQL unreachable)";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DoctorResult.Error($"The scanner's state could not be read from SQL ({ex.GetType().Name}); see the sql check.", details);
        }

        details["fileLimitBytes"] = policy.MaxFileBytes.ToString(CultureInfo.InvariantCulture);

        // Defender's status is read now (not the job's cached read): doctor shows the state at this moment.
        var conditions = new ProofConditions(
            time.GetUtcNow().UtcDateTime,
            TimeSpan.FromDays(options.Value.ScannerProofMaxAgeDays),
            defender.Get(provider, fresh: true));
        details["defenderStatus"] = conditions.Defender.Describe();
        details["proofMaxAgeDays"] = options.Value.ScannerProofMaxAgeDays.ToString(CultureInfo.InvariantCulture);
        bool switchedOn = ScannerProofRenewal.IsEnabled(options.Value, environment);
        bool pinned = services.GetService<IConfiguration>() is { } configuration && ScannerProofRenewal.IsNodeIdPinned(configuration);
        bool renewsItself = switchedOn && pinned;
        details["proofRenewal"] = renewsItself
            ? "automatic: the running worker renews the proof itself when it is missing, stale or near its age (Yanki:Files:ScannerProofAutomatic)"
            : switchedOn
                ? "CANNOT RUN: Yanki:Files:ScannerProofAutomatic is on but Yanki:Node:Id is not set, so the worker refuses to make a proof; only 'yanki doctor --prove-scanner' can, and it needs Yanki:Node:Id too"
                : "off: only 'yanki doctor --prove-scanner' makes the proof (Yanki:Files:ScannerProofAutomatic)";
        string makeIt = renewsItself
            ? "The running worker makes the proof by itself (retrying with a growing pause; its health says when it keeps failing); 'yanki doctor --prove-scanner' makes it now."
            : "Run 'yanki doctor --prove-scanner'.";
        const string NotScanned = "files in which the provider detects nothing end 'not scanned' (a detection still ends a file harmful)";
        ProofStatus status = ScannerProofs.Evaluate(own, provider, conditions);
        details["proof"] = ScannerProofs.Describe(status);
        int? daysLeft = null;
        if (own is not null)
        {
            details["provenBytes"] = own.ProvenSizeBytes.ToString(CultureInfo.InvariantCulture);
            details["proofCheckedAt"] = own.CheckedAt.ToString("u", CultureInfo.InvariantCulture);
            TimeSpan age = conditions.Now - DateTime.SpecifyKind(own.CheckedAt, DateTimeKind.Utc);
            details["proofAgeDays"] = Math.Max(0, (int)age.TotalDays).ToString(CultureInfo.InvariantCulture);
            details["proofExpiresAt"] = ScannerProofs.ExpiresAt(own, conditions.MaxAge).ToString("u", CultureInfo.InvariantCulture);
            daysLeft = FileCheckProcessor.DaysToExpiry(own, conditions);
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

        if (stuck is { Count: > 0 } calls)
        {
            string since = calls.Since is { } at ? at.ToString("u", CultureInfo.InvariantCulture) : "more than " + StuckCallsLookBack.TotalDays.ToString(CultureInfo.InvariantCulture) + " days";
            details["stuckSince"] = since;
            return DoctorResult.Error(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{calls.Count} antimalware provider call(s) on this node are stuck (still running past their file's scan deadline) since {since}: those files ended 'could not be scanned' and the node scans with fewer slots, none when both are held. Restart the service (docs/operations.md §14.6)."),
                details);
        }

        if (provider is null)
        {
            return DoctorResult.Error("No antimalware (AMSI) provider is registered: files are not scanned and end 'not scanned'.", details);
        }

        if (status == ProofStatus.Expired)
        {
            return DoctorResult.Error(
                $"The scanner proof on this node EXPIRED at {details["proofExpiresAt"]} (older than {details["proofMaxAgeDays"]} days): {NotScanned}. {makeIt}",
                details);
        }

        if (status is ProofStatus.DefenderRealTimeProtectionOff or ProofStatus.DefenderNotRunningNormally)
        {
            return DoctorResult.Error(
                $"Microsoft Defender's status makes the scanner proof invalid ({conditions.Defender.Describe()}): {NotScanned}. Turn real-time protection on / bring Defender back to normal (active) mode; the proof counts again then.",
                details);
        }

        if (status != ProofStatus.Valid)
        {
            return DoctorResult.Error(
                $"No valid scanner proof on this node ({ScannerProofs.Describe(status)}): {NotScanned}. {makeIt}",
                details);
        }

        if (!renewsItself && daysLeft is int left && left <= FileCheckProcessor.ExpiryWarningDays)
        {
            return DoctorResult.Warning(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The scanner proof on this node expires at {details["proofExpiresAt"]} (in {left} day(s)); after that files end 'not scanned'. Run 'yanki doctor --prove-scanner' before then."),
                details);
        }

        if (conditions.Defender.Activity == DefenderActivity.Unknown)
        {
            return DoctorResult.Warning(
                $"Microsoft Defender's status could not be read ({conditions.Defender.Describe()}): the proof is used, and its maximum age is the only safeguard against a Defender that stopped scanning.",
                details);
        }

        if (details.TryGetValue("failedLast24h", out string? failed) && failed != "0")
        {
            return DoctorResult.Warning(
                $"{failed} file(s) could not be scanned in the last 24 hours (admin panel: files that could not be scanned).",
                details);
        }

        return DoctorResult.Ok(
            renewsItself
                ? "Scanning is on and proven on this node; the worker renews the proof itself before it expires."
                : "Scanning is on and proven on this node.",
            details);
    }

    private async Task DescribeClusterAsync(
        Dictionary<string, string> details,
        IReadOnlyList<ScannerProof> all,
        CancellationToken cancellationToken)
    {
        if (services.GetService<IClusterNodeRegistry>() is not { } registry)
        {
            return;
        }

        IReadOnlyList<ClusterNodeInfo> live = await registry.ListAliveAsync(LiveWindow, cancellationToken).ConfigureAwait(false);
        var byNode = all.ToDictionary(static p => p.NodeId, StringComparer.Ordinal);

        // Another node's provider is not readable from here; its proof is judged by its row (detected) only, and the
        // provider it names is shown so an operator can compare.
        details["scanners"] = Join(live
            .Where(static n => (n.Roles & NodeRole.Worker) == NodeRole.Worker)
            .Select(n => byNode.TryGetValue(n.NodeId, out ScannerProof? p)
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{n.NodeId} (proof {(p.Detected ? "detected" : "NOT detected")} at {p.CheckedAt:u})")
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
