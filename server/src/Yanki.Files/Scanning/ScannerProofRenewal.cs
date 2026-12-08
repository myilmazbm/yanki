using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>What one look of <see cref="ScannerProofRenewal"/> did.</summary>
public enum RenewalOutcome
{
    /// <summary>The automatic proof is off on this node (the switch, scanning off, no share), so nothing was looked at.</summary>
    Off,

    /// <summary>The stored proof needs nothing now (valid and not near its age), or no proof could count now (no provider,
    /// its version unreadable, Defender off or passive): no attempt.</summary>
    NotDue,

    /// <summary>A proof is due but the pause after a failed attempt has not passed.</summary>
    Waiting,

    /// <summary>An attempt was made and the provider detected the sample.</summary>
    Renewed,

    /// <summary>An attempt was made and failed (not detected, or the provider changed during it).</summary>
    Failed,

    /// <summary>The attempt was refused before anything was scanned (for example no pinned <c>Yanki:Node:Id</c>).</summary>
    Refused,
}

/// <summary>
/// The worker's automatic scanner proof (m4-files-av (b); docs/operations.md 14.2, 14.3): on a <c>worker</c> node, run
/// from the check job's maintenance (every 30 s), it makes the proof itself when no stored proof matches the provider's
/// identity and version as the node reads them now (no proof, another provider or version, the last attempt failed), and
/// when the stored proof comes within <see cref="RenewBefore"/> of its maximum age; never merely because the service
/// started (a valid stored proof is left alone at a start). A failed attempt is tried again after a pause that doubles
/// from <see cref="FirstRetry"/> to <see cref="LastRetry"/>, and event 4319 says it once until a proof succeeds; the
/// node's health (<c>files-scanner</c>, degraded) says it while it lasts. Nothing is attempted where no proof could count
/// now (no provider, an unreadable version, Microsoft Defender off or passive): those are the operator's to fix, and
/// doctor says so.
/// </summary>
/// <remarks>
/// <para><b>The switch</b>: <c>Yanki:Files:ScannerProofAutomatic</c> (<see cref="FilesOptions.ScannerProofAutomatic"/>).
/// Unset it is on, except in the Development environment, where a developer's machine never makes the antivirus test
/// string by itself (K8; every test host and rig of this repository runs there or replaces the sample). Off, only
/// <c>yanki doctor --prove-scanner</c> makes the proof. It switches the proof only, never scanning.</para>
/// <para><b>What it leaves on the server</b> (laboratory, docs/m4-measurements.md 10.3 (e)): each successful proof one
/// Defender event 1116 and one 1117 and one protection history entry, under the service's account; a failed attempt
/// leaves nothing in Defender. With the default maximum age of 30 days a healthy node makes about one proof every 29
/// days, plus one after each change of the provider's version (Defender platform updates, about monthly): one to three
/// entries a month per worker node, none in most weeks. With a provider that never detects: one attempt at the first
/// look, then after 1, 2, 4, ... minutes up to one an hour (about 170 attempts a week), none of which leaves anything in
/// Defender; event 4319 once.</para>
/// <para><b>Races</b>: an attempt runs on the maintenance loop, one at a time per node; a check job that scanned while a
/// proof was being written reads the row again before calling a file clean (<see cref="ScannerProofStore.Writes"/>), and a
/// detection always counts whatever the proof says, so an attempt can neither lose a detection nor make a file clean
/// without a valid proof.</para>
/// </remarks>
public sealed class ScannerProofRenewal(
    ScannerProofAction action,
    IMalwareScanner scanner,
    ScannerProofStore proofs,
    DefenderStatusMonitor defender,
    IBlobStore blobs,
    IOptions<FilesOptions> options,
    INodeInfo node,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<ScannerProofRenewal> logger,
    IHostEnvironment? environment = null)
{
    /// <summary>The first pause after a failed attempt.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);

    /// <summary>The longest pause between failed attempts.</summary>
    public static readonly TimeSpan LastRetry = TimeSpan.FromHours(1);

    /// <summary>How long before its maximum age a valid proof is renewed (at most a tenth of the age).</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(1);

    private readonly Lock _gate = new();
    private DateTime? _failingSince;
    private DateTime _nextAttempt = DateTime.MinValue;
    private TimeSpan _pause = TimeSpan.Zero;
    private string? _cannotRun;

    /// <summary>True when the switch (or its default for this environment) has the node renew its proof itself.</summary>
    public bool Enabled => IsEnabled(options.Value, environment);

    /// <summary>
    /// True when the node really renews its proof itself: the switch is on and <c>Yanki:Node:Id</c> is pinned (without it
    /// every attempt is refused, so the expiry warnings must stay on).
    /// </summary>
    public bool RenewsItself => RenewsItselfWith(options.Value, environment, configuration);

    /// <summary>
    /// Why the switch is on but no proof can be made by the node (for example no pinned <c>Yanki:Node:Id</c>), or null. The
    /// node's health says it while it lasts, as it says a failing proof.
    /// </summary>
    public string? CannotRunReason
    {
        get
        {
            lock (_gate)
            {
                return _cannotRun;
            }
        }
    }

    /// <summary>When the automatic proof started failing, or null while it is not failing.</summary>
    public DateTime? FailingSince
    {
        get
        {
            lock (_gate)
            {
                return _failingSince;
            }
        }
    }

    /// <summary>The switch's value with its default: on, except in the Development environment.</summary>
    public static bool IsEnabled(FilesOptions options, IHostEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.ScannerProofAutomatic ?? environment?.IsDevelopment() != true;
    }

    /// <summary>
    /// <see cref="RenewsItself"/> for a reader without an instance (<c>yanki doctor</c>): the switch is on and
    /// <c>Yanki:Node:Id</c> is pinned.
    /// </summary>
    public static bool RenewsItselfWith(FilesOptions options, IHostEnvironment? environment, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return IsEnabled(options, environment) && IsNodeIdPinned(configuration);
    }

    /// <summary>True when <c>Yanki:Node:Id</c> is set (a generated id changes with every process).</summary>
    public static bool IsNodeIdPinned(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return !string.IsNullOrWhiteSpace(configuration["Yanki:Node:Id"]);
    }

    /// <summary>How long before expiry a proof of <paramref name="maxAge"/> is renewed.</summary>
    public static TimeSpan Lead(TimeSpan maxAge) => TimeSpan.FromTicks(Math.Min(RenewBefore.Ticks, maxAge.Ticks / 10));

    /// <summary>One look: makes the proof when it is due and the pause after a failure has passed.</summary>
    public async Task<RenewalOutcome> RenewIfDueAsync(CancellationToken cancellationToken)
    {
        FilesOptions settings = options.Value;
        if (!IsEnabled(settings, environment) || !settings.ScanWithAmsi || !blobs.IsConfigured)
        {
            return RenewalOutcome.Off;
        }

        // The service's proof is keyed by its node id; a generated id changes with every process, so a proof made under it
        // would be renewed at every start.
        if (!IsNodeIdPinned(configuration))
        {
            SayCannotRun("Yanki:Node:Id is not set, so a proof would be lost at every restart");
            return RenewalOutcome.Refused;
        }

        ScannerProvider? provider = scanner.ReadProvider();
        ScannerProof? proof = await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
        DateTime now = time.GetUtcNow().UtcDateTime;
        var conditions = new ProofConditions(now, TimeSpan.FromDays(settings.ScannerProofMaxAgeDays), defender.Get(provider, fresh: false));
        ProofStatus status = ScannerProofs.Evaluate(proof, provider, conditions);
        string? reason = Due(status, proof, conditions);
        if (reason is null)
        {
            if (status == ProofStatus.Valid)
            {
                Recovered();
            }

            return RenewalOutcome.NotDue;
        }

        lock (_gate)
        {
            // The pause also counts from a failed attempt stored before this process started (a restart is not a reason).
            DateTime earliest = _nextAttempt;
            if (status == ProofStatus.NotDetected && proof is not null)
            {
                DateTime fromRow = DateTime.SpecifyKind(proof.CheckedAt, DateTimeKind.Utc) + (_pause > TimeSpan.Zero ? _pause : FirstRetry);
                earliest = fromRow > earliest ? fromRow : earliest;
            }

            if (now < earliest)
            {
                return RenewalOutcome.Waiting;
            }
        }

        ProofAttempt attempt;
        try
        {
            attempt = await action.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failed(now, ex.GetType().Name);
            throw;
        }

        if (!attempt.Attempted)
        {
            Failed(now, attempt.Message);
            return RenewalOutcome.Refused;
        }

        if (!attempt.Detected)
        {
            Failed(now, "the provider did not detect the test sample");
            return RenewalOutcome.Failed;
        }

        Recovered();
        FileScanLog.ProofRenewed(logger, reason);
        return RenewalOutcome.Renewed;
    }

    /// <summary>Why a proof is due now, or null.</summary>
    private static string? Due(ProofStatus status, ScannerProof? proof, ProofConditions conditions) => status switch
    {
        ProofStatus.NoProof => "no proof on this node",
        ProofStatus.NotDetected => "the last attempt did not detect the test sample",
        ProofStatus.ProviderChanged => "the provider or its version changed",
        ProofStatus.Expired => "the proof expired",
        ProofStatus.Valid when conditions.Now >= ScannerProofs.ExpiresAt(proof!, conditions.MaxAge) - Lead(conditions.MaxAge) => string.Create(
            CultureInfo.InvariantCulture,
            $"the proof expires at {ScannerProofs.ExpiresAt(proof!, conditions.MaxAge):u}"),

        // No provider, an unreadable version, Defender off or passive: a proof made now could not count.
        _ => null,
    };

    private void Failed(DateTime now, string reason)
    {
        bool first;
        lock (_gate)
        {
            first = _failingSince is null;
            _failingSince ??= now;
            _pause = _pause == TimeSpan.Zero ? FirstRetry : TimeSpan.FromTicks(Math.Min(_pause.Ticks * 2, LastRetry.Ticks));
            _nextAttempt = now + _pause;
        }

        if (first)
        {
            FileScanLog.ProofRenewalFailing(logger, reason, (int)LastRetry.TotalMinutes);
        }
    }

    private void Recovered()
    {
        lock (_gate)
        {
            _failingSince = null;
            _pause = TimeSpan.Zero;
            _nextAttempt = DateTime.MinValue;
            _cannotRun = null;
        }
    }

    private void SayCannotRun(string reason)
    {
        lock (_gate)
        {
            if (_cannotRun is not null)
            {
                return;
            }

            _cannotRun = reason;
        }

        FileScanLog.ProofRenewalCannotRun(logger, reason);
    }
}
