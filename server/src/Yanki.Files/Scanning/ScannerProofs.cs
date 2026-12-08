using Yanki.Core.Domain;

namespace Yanki.Files.Scanning;

/// <summary>Whether a node may call a file "clean" (M4 plan T13 (b), corrected by m4-files-av (a)), and why not.</summary>
public enum ProofStatus
{
    /// <summary>The proof is valid for the current provider.</summary>
    Valid,

    /// <summary>No provider is registered.</summary>
    NoProvider,

    /// <summary>A provider is registered but its version could not be read: no proof can be matched to it.</summary>
    ProviderUnreadable,

    /// <summary>This node has no proof row.</summary>
    NoProof,

    /// <summary>The last attempt did not detect the test string.</summary>
    NotDetected,

    /// <summary>The proof was made with another provider or another version of it (stale).</summary>
    ProviderChanged,

    /// <summary>
    /// The file is larger than the provider is shown to read (<see cref="ScanBuffer.MaxLength"/>, T13 (a): a measurement by
    /// time, not a detection). Only a file allowed by an older policy can be; the policy refuses a larger limit.
    /// </summary>
    SizeNotCovered,

    /// <summary>The proof is older than <c>Yanki:Files:ScannerProofMaxAgeDays</c>.</summary>
    Expired,

    /// <summary>The provider is Microsoft Defender alone and its status says real-time protection is off.</summary>
    DefenderRealTimeProtectionOff,

    /// <summary>The provider is Microsoft Defender alone and its antimalware service is not running normally (passive, disabled).</summary>
    DefenderNotRunningNormally,
}

/// <summary>What a proof is judged against besides the provider: the time, the maximum age, Defender's status.</summary>
/// <param name="Now">Now (UTC).</param>
/// <param name="MaxAge">The proof's maximum age (<c>Yanki:Files:ScannerProofMaxAgeDays</c>).</param>
/// <param name="Defender">Defender's status (<see cref="DefenderStatus.NotApplicable"/> for another provider).</param>
public sealed record ProofConditions(DateTime Now, TimeSpan MaxAge, DefenderStatus Defender);

/// <summary>
/// The proof rule (M4 plan T13 (b) as corrected by m4-files-av (a); docs/data-model.md <c>scanner_proofs</c>): "clean" only
/// on a node whose row says the standard test file, the sample alone as the whole buffer, was detected through AMSI with
/// exactly the provider identity and version registered now, no older than the maximum age, and (where the provider is
/// Microsoft Defender alone) while Defender's own status does not say it is off or passive. The proof shows that the
/// registered provider answers detections through AMSI; it says nothing about size (the 128 MiB bound is T13 (a)'s
/// measurement by time), so the row's size and the file limit play no part. A row of the rule before m4-files-av (the
/// sample at the end of a buffer of the file limit's size) that says "detected" proves the same thing and more (the
/// provider found the sample in a harder place), so it is read like any row; one that says "not detected" is a failed
/// attempt like any. A status that cannot be read does not invalidate the proof: the maximum age is the safeguard then.
/// A pure function: the inputs are read by the caller.
/// </summary>
public static class ScannerProofs
{
    /// <summary>The version reported for a provider whose DLL or version resource cannot be read.</summary>
    public const string UnknownVersion = "unknown";

    /// <summary>Evaluates <paramref name="proof"/> against <paramref name="current"/>.</summary>
    /// <param name="proof">This node's row, or null.</param>
    /// <param name="current">The provider registered now (<see cref="IMalwareScanner.ReadProvider"/>), or null.</param>
    /// <param name="conditions">The time, the maximum age and Defender's status.</param>
    public static ProofStatus Evaluate(ScannerProof? proof, ScannerProvider? current, ProofConditions conditions)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        if (current is null)
        {
            return ProofStatus.NoProvider;
        }

        if (current.Version.Split(';').Any(static v => v == UnknownVersion))
        {
            return ProofStatus.ProviderUnreadable;
        }

        switch (conditions.Defender.Activity)
        {
            case DefenderActivity.RealTimeProtectionOff:
                return ProofStatus.DefenderRealTimeProtectionOff;
            case DefenderActivity.NotRunningNormally:
                return ProofStatus.DefenderNotRunningNormally;
        }

        if (proof is null)
        {
            return ProofStatus.NoProof;
        }

        if (!proof.Detected)
        {
            return ProofStatus.NotDetected;
        }

        if (!string.Equals(proof.Provider, current.Identity, StringComparison.Ordinal)
            || !string.Equals(proof.ProviderVersion, current.Version, StringComparison.Ordinal))
        {
            return ProofStatus.ProviderChanged;
        }

        return conditions.Now > ExpiresAt(proof, conditions.MaxAge) ? ProofStatus.Expired : ProofStatus.Valid;
    }

    /// <summary>When <paramref name="proof"/> stops being valid by age.</summary>
    public static DateTime ExpiresAt(ScannerProof proof, TimeSpan maxAge)
    {
        ArgumentNullException.ThrowIfNull(proof);
        return DateTime.SpecifyKind(proof.CheckedAt, DateTimeKind.Utc) + maxAge;
    }

    /// <summary>One English line for doctor and logs.</summary>
    public static string Describe(ProofStatus status) => status switch
    {
        ProofStatus.Valid => "valid",
        ProofStatus.NoProvider => "no antimalware provider is registered",
        ProofStatus.ProviderUnreadable => "the provider's version cannot be read",
        ProofStatus.NoProof => "no proof was made on this node",
        ProofStatus.NotDetected => "the last proof attempt did not detect the test string",
        ProofStatus.ProviderChanged => "the provider changed since the proof was made",
        ProofStatus.SizeNotCovered => "the file is larger than the provider is shown to read (128 MiB)",
        ProofStatus.Expired => "the proof is older than Yanki:Files:ScannerProofMaxAgeDays (expired)",
        ProofStatus.DefenderRealTimeProtectionOff => "Microsoft Defender's real-time protection is off",
        ProofStatus.DefenderNotRunningNormally => "Microsoft Defender's antimalware service is not running normally (passive or disabled)",
        _ => status.ToString(),
    };
}
