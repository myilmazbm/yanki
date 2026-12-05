using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>The outcome of one proof attempt.</summary>
/// <param name="Attempted">False when a precondition stopped it before anything was scanned or written.</param>
/// <param name="Detected">True when the test sample was detected: the node now holds a valid proof.</param>
/// <param name="Message">One English line for the operator.</param>
public sealed record ProofAttempt(bool Attempted, bool Detected, string Message);

/// <summary>
/// The operator's action that makes this node's scanner proof (M4 plan T13 (b), exit line 3; <c>yanki doctor
/// --prove-scanner</c>): an in-memory buffer as large as the file limit in force, zeros with the test sample at its END,
/// scanned in one call; the outcome is stored in <c>scanner_proofs</c> with the provider's identity and version, a failed
/// attempt too. Nothing is written to disk. The service never runs this by itself (T13: no detection event at every
/// start); whether it should renew a stale proof by itself is the lead's decision after the laboratory (K8).
/// </summary>
public sealed class ScannerProofAction(
    IMalwareScanner scanner,
    IScannerTestSample sample,
    ScannerProofStore proofs,
    DefenderStatusMonitor defender,
    FilePolicyReader policies,
    IOptions<FilesOptions> options,
    INodeInfo node,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<ScannerProofAction> logger)
{
    /// <summary>Makes the proof for this node.</summary>
    public async Task<ProofAttempt> RunAsync(CancellationToken cancellationToken)
    {
        if (!node.HasRole(NodeRole.Worker))
        {
            return Refused("This node has no worker role: files are checked on worker nodes only, so it needs no proof.");
        }

        if (!options.Value.ScanWithAmsi)
        {
            return Refused("Yanki:Files:ScanWithAmsi is off on this node: there is nothing to prove.");
        }

        // The proof is keyed by node id; a generated id changes with every process, so the service would never see it.
        if (string.IsNullOrWhiteSpace(configuration["Yanki:Node:Id"]))
        {
            return Refused("Yanki:Node:Id is not set: the service would run under another node id than this command. Set it (the installer does).");
        }

        ScannerProvider? provider = scanner.ReadProvider();
        if (provider is null)
        {
            return Refused("No antimalware (AMSI) provider is registered on this machine.");
        }

        if (provider.Version.Split(';').Any(static v => v == ScannerProofs.UnknownVersion))
        {
            return Refused("The antimalware provider's version cannot be read, so no proof can be tied to it.");
        }

        long size = (await policies.GetAsync(cancellationToken).ConfigureAwait(false)).MaxFileBytes;
        byte[] bytes = sample.CreateBytes();
        ScanResult result;
        try
        {
            if (bytes.Length == 0 || bytes.Length > size)
            {
                return Refused("The file limit is smaller than the test sample.");
            }

            using ScanBuffer buffer = ScanBuffer.Allocate(size);
            buffer.Clear();
            buffer.Write(size - bytes.Length, bytes, 0, bytes.Length);
            result = scanner.Scan(buffer, "yanki-scanner-proof");
            buffer.Clear();
        }
        finally
        {
            Array.Clear(bytes);
        }

        // Read again: a proof is tied to the provider that answered, not to one that was replaced meanwhile.
        bool sameProvider = scanner.ReadProvider() == provider;
        bool detected = result.Verdict == ScanVerdict.Malware && sameProvider;
        await proofs.WriteAsync(
            new ScannerProof
            {
                NodeId = node.NodeId,
                Provider = provider.Identity,
                ProviderVersion = provider.Version,
                ProvenSizeBytes = size,
                Detected = detected,
                CheckedAt = Now(),
            },
            cancellationToken).ConfigureAwait(false);
        FileScanLog.ProofAttempt(logger, node.NodeId, detected, size, provider.Identity, provider.Version);

        string sizeText = string.Create(CultureInfo.InvariantCulture, $"{size:N0} bytes");
        if (detected)
        {
            // The proof is written either way (the laboratory needs to see what AMSI answers in each state), but a Defender
            // that is off or passive keeps it from being used until that is fixed.
            DefenderStatus status = defender.Get(provider, fresh: true);
            int maxAgeDays = options.Value.ScannerProofMaxAgeDays;
            return status.InvalidatesProof
                ? new ProofAttempt(true, true, $"The scanner detected the test sample at the end of a {sizeText} buffer, but Microsoft Defender's status is {status.Describe()}: files on this node end 'not scanned' until that is fixed.")
                : new ProofAttempt(true, true, string.Create(CultureInfo.InvariantCulture, $"The scanner detected the test sample at the end of a {sizeText} buffer: this node may call files clean for {maxAgeDays} day(s) (Yanki:Files:ScannerProofMaxAgeDays)."));
        }

        string why = !sameProvider
            ? "the provider changed during the attempt"
            : result.Verdict switch
            {
                ScanVerdict.Error => string.Create(CultureInfo.InvariantCulture, $"the provider call failed (HRESULT 0x{result.HResult:X8})"),
                _ => string.Create(CultureInfo.InvariantCulture, $"the provider answered {result.Result} ({result.Verdict})"),
            };
        return new ProofAttempt(true, false, $"The scanner did NOT detect the test sample at the end of a {sizeText} buffer ({why}): files on this node end 'not scanned'.");
    }

    private static ProofAttempt Refused(string message) => new(false, false, message);

    private DateTime Now()
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }
}
