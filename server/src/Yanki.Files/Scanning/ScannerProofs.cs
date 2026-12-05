using Yanki.Core.Domain;

namespace Yanki.Files.Scanning;

/// <summary>Whether a node may call a file "clean" (M4 plan T13 (b)), and why not.</summary>
public enum ProofStatus
{
    /// <summary>The proof is valid for the current provider and covers the size asked.</summary>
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

    /// <summary>The proof's buffer was smaller than the size asked (the policy's limit, or the file).</summary>
    SizeNotCovered,
}

/// <summary>
/// The proof rule (M4 plan T13 (b); docs/data-model.md <c>scanner_proofs</c>): "clean" only on a node whose row says the
/// test string was detected at the END of a buffer at least as large as the file limit in force (and as the file), made
/// with exactly the provider identity and version registered now. A pure function: the inputs are read by the caller.
/// </summary>
public static class ScannerProofs
{
    /// <summary>The version reported for a provider whose DLL or version resource cannot be read.</summary>
    public const string UnknownVersion = "unknown";

    /// <summary>Evaluates <paramref name="proof"/> against <paramref name="current"/> for <paramref name="requiredBytes"/>.</summary>
    /// <param name="proof">This node's row, or null.</param>
    /// <param name="current">The provider registered now (<see cref="IMalwareScanner.ReadProvider"/>), or null.</param>
    /// <param name="requiredBytes">The size the proof must cover: the larger of the policy's limit and the file.</param>
    public static ProofStatus Evaluate(ScannerProof? proof, ScannerProvider? current, long requiredBytes)
    {
        if (current is null)
        {
            return ProofStatus.NoProvider;
        }

        if (current.Version.Split(';').Any(static v => v == UnknownVersion))
        {
            return ProofStatus.ProviderUnreadable;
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

        return proof.ProvenSizeBytes >= requiredBytes ? ProofStatus.Valid : ProofStatus.SizeNotCovered;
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
        ProofStatus.SizeNotCovered => "the proof does not cover the file limit",
        _ => status.ToString(),
    };
}
