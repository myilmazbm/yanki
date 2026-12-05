using System.Security.Cryptography;
using Yanki.Core.Domain;
using Yanki.Files.Scanning;

namespace Yanki.UnitTests.Files.Scanning;

/// <summary>
/// The two rules a regression would turn into a silent "clean" (M4 plan T13): how an AMSI answer is read, and when a
/// node's proof is valid. Plus one harmless call to the real AMSI where a provider is registered (no test string).
/// </summary>
public sealed class ScannerRuleTests
{
    private static readonly ScannerProvider Provider = new("{2781761E-28E0-4109-99FE-B9D127C57AFE} Example", "4.18.1.0 example.dll");

    [Theory]
    [InlineData(0, 0, ScanVerdict.NoDetection)] // AMSI_RESULT_CLEAN
    [InlineData(0, 1, ScanVerdict.NoDetection)] // AMSI_RESULT_NOT_DETECTED
    [InlineData(0, 2, ScanVerdict.RiskReported)] // a provider risk level is not "no detection"
    [InlineData(0, 0x3FFF, ScanVerdict.RiskReported)]
    [InlineData(0, 0x4000, ScanVerdict.BlockedByAdmin)]
    [InlineData(0, 0x4FFF, ScanVerdict.BlockedByAdmin)]
    [InlineData(0, 0x5000, ScanVerdict.RiskReported)]
    [InlineData(0, 32767, ScanVerdict.RiskReported)]
    [InlineData(0, 32768, ScanVerdict.Malware)] // AMSI_RESULT_DETECTED and above
    [InlineData(0, 40000, ScanVerdict.Malware)]
    [InlineData(0, int.MinValue, ScanVerdict.Malware)] // unsigned in amsi.h: 0x80000000 is above 32768
    [InlineData(unchecked((int)0x80070057), 1, ScanVerdict.Error)] // a failed call is an error whatever the result says
    [InlineData(1, 0, ScanVerdict.Error)] // S_FALSE is not S_OK
    public void An_AMSI_answer_is_read_by_the_documented_rule(int hresult, int result, ScanVerdict expected) =>
        Assert.Equal(expected, AmsiResults.Interpret(hresult, result));

    [Fact]
    public void A_proof_is_valid_only_when_detected_for_the_same_provider_and_large_enough()
    {
        const long Limit = 100L << 20;
        ScannerProof Proof(bool detected = true, string? identity = null, string? version = null, long size = Limit) => new()
        {
            NodeId = "n1",
            Provider = identity ?? Provider.Identity,
            ProviderVersion = version ?? Provider.Version,
            ProvenSizeBytes = size,
            Detected = detected,
            CheckedAt = DateTime.UtcNow,
        };

        Assert.Equal(ProofStatus.Valid, ScannerProofs.Evaluate(Proof(), Provider, Limit));
        Assert.Equal(ProofStatus.NoProvider, ScannerProofs.Evaluate(Proof(), null, Limit));
        Assert.Equal(ProofStatus.NoProof, ScannerProofs.Evaluate(null, Provider, Limit));
        Assert.Equal(ProofStatus.NotDetected, ScannerProofs.Evaluate(Proof(detected: false), Provider, Limit));
        Assert.Equal(ProofStatus.ProviderChanged, ScannerProofs.Evaluate(Proof(version: "4.18.2.0 example.dll"), Provider, Limit));
        Assert.Equal(ProofStatus.ProviderChanged, ScannerProofs.Evaluate(Proof(identity: "{00000000-0000-0000-0000-000000000000} Other"), Provider, Limit));
        Assert.Equal(ProofStatus.SizeNotCovered, ScannerProofs.Evaluate(Proof(size: Limit - 1), Provider, Limit));
        Assert.Equal(
            ProofStatus.ProviderUnreadable,
            ScannerProofs.Evaluate(Proof(version: ScannerProofs.UnknownVersion), Provider with { Version = ScannerProofs.UnknownVersion }, Limit));
    }

    [Fact]
    public void The_real_scanner_reads_a_harmless_buffer_without_calling_it_anything_but_no_detection()
    {
        using var scanner = new AmsiScanner();
        ScannerProvider? provider = scanner.ReadProvider();
        if (provider is null)
        {
            return; // No AMSI provider on this machine: nothing to call (the job then ends files "not scanned").
        }

        using ScanBuffer buffer = ScanBuffer.Allocate(4096);
        byte[] harmless = RandomNumberGenerator.GetBytes(4096);
        buffer.Write(0, harmless, 0, harmless.Length);

        ScanResult result = scanner.Scan(buffer, "yanki-unit-test");

        Assert.Equal(0, result.HResult);
        Assert.Equal(ScanVerdict.NoDetection, result.Verdict);
        Assert.Equal(provider, scanner.ReadProvider());
    }
}
