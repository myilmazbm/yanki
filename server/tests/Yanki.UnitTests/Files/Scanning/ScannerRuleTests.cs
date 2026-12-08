using System.Globalization;
using System.Security.Cryptography;
using Yanki.Core.Domain;
using Yanki.Files.Scanning;

namespace Yanki.UnitTests.Files.Scanning;

/// <summary>
/// The two rules a regression would turn into a silent "clean" (M4 plan T13): how an AMSI answer is read, and when a
/// node's proof is valid. Plus one harmless call to the real AMSI where a provider is registered (no test string).
/// </summary>
public sealed class ScannerRuleTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>HRESULT_FROM_WIN32(ERROR_NOT_READY): what AMSI answers when Defender is registered with real-time protection off.</summary>
    private const int DeviceNotReady = unchecked((int)0x80070015);

    private static readonly DefenderStatusReading Active = new("Normal", true, true, true);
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
    [InlineData(unchecked((int)0x80070015), 0, ScanVerdict.Error)] // "the device is not ready" (a provider that is off) with a CLEAN result
    [InlineData(unchecked((int)0x80070015), 1, ScanVerdict.Error)] // ... or with NOT_DETECTED: still no scan
    public void An_AMSI_answer_is_read_by_the_documented_rule(int hresult, int result, ScanVerdict expected) =>
        Assert.Equal(expected, AmsiResults.Interpret(hresult, result));

    [Fact]
    public void A_proof_is_valid_only_when_detected_for_the_same_provider_young_enough_and_Defender_on_whatever_its_size()
    {
        const long Limit = 100L << 20;
        DateTime now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        TimeSpan maxAge = TimeSpan.FromDays(30);
        ScannerProof Proof(bool detected = true, string? identity = null, string? version = null, long size = Limit, TimeSpan? age = null) => new()
        {
            NodeId = "n1",
            Provider = identity ?? Provider.Identity,
            ProviderVersion = version ?? Provider.Version,
            ProvenSizeBytes = size,
            Detected = detected,
            CheckedAt = now - (age ?? TimeSpan.FromDays(1)),
        };
        ProofConditions On(DefenderStatus? defender = null) => new(now, maxAge, defender ?? DefenderStatus.Classify(Active));
        ProofStatus Evaluate(ScannerProof? proof, ScannerProvider? provider = null, ProofConditions? conditions = null) =>
            ScannerProofs.Evaluate(proof, provider ?? Provider, conditions ?? On());

        Assert.Equal(ProofStatus.Valid, Evaluate(Proof()));
        Assert.Equal(ProofStatus.NoProvider, ScannerProofs.Evaluate(Proof(), null, On()));
        Assert.Equal(ProofStatus.NoProof, Evaluate(null));
        Assert.Equal(ProofStatus.NotDetected, Evaluate(Proof(detected: false)));
        Assert.Equal(ProofStatus.ProviderChanged, Evaluate(Proof(version: "4.18.2.0 example.dll")));
        Assert.Equal(ProofStatus.ProviderChanged, Evaluate(Proof(identity: "{00000000-0000-0000-0000-000000000000} Other")));
        // m4-files-av (a): the sample alone (68 bytes) is the proof; the size of a row (the old rule's limit-sized buffer) plays no part.
        Assert.Equal(ProofStatus.Valid, Evaluate(Proof(size: StandardScannerTestSample.Length)));
        Assert.Equal(ProofStatus.Valid, Evaluate(Proof(size: Limit - 1)));
        Assert.Equal(
            ProofStatus.ProviderUnreadable,
            Evaluate(Proof(version: ScannerProofs.UnknownVersion), Provider with { Version = ScannerProofs.UnknownVersion }));

        // The maximum age: one day too old is expired; its last day is still valid.
        Assert.Equal(ProofStatus.Expired, Evaluate(Proof(age: TimeSpan.FromDays(31))));
        Assert.Equal(ProofStatus.Valid, Evaluate(Proof(age: TimeSpan.FromDays(29.9))));

        // Defender's status: off or passive invalidates, unknown and "not applicable" leave the proof to its age.
        Assert.Equal(ProofStatus.DefenderRealTimeProtectionOff, Evaluate(Proof(), conditions: On(DefenderStatus.Classify(Active with { RealTimeProtectionEnabled = false }))));
        Assert.Equal(ProofStatus.DefenderNotRunningNormally, Evaluate(Proof(), conditions: On(DefenderStatus.Classify(Active with { AMRunningMode = "Passive" }))));
        Assert.Equal(ProofStatus.Valid, Evaluate(Proof(), conditions: On(DefenderStatus.Classify(DefenderStatusReading.Unreadable("access denied")))));
        Assert.Equal(ProofStatus.Valid, Evaluate(Proof(), conditions: On(DefenderStatus.NotApplicable)));
    }

    [Fact]
    public void Defender_counts_as_active_only_in_normal_mode_with_every_protection_on()
    {
        Assert.Equal(DefenderActivity.Active, DefenderStatus.Classify(Active).Activity);
        Assert.Equal(DefenderActivity.RealTimeProtectionOff, DefenderStatus.Classify(Active with { RealTimeProtectionEnabled = false }).Activity);
        Assert.Equal(DefenderActivity.RealTimeProtectionOff, DefenderStatus.Classify(Active with { AntivirusEnabled = false }).Activity);
        Assert.Equal(DefenderActivity.NotRunningNormally, DefenderStatus.Classify(Active with { AMRunningMode = "Passive" }).Activity);
        Assert.Equal(DefenderActivity.NotRunningNormally, DefenderStatus.Classify(Active with { AMRunningMode = "EDR Block Mode" }).Activity);
        Assert.Equal(DefenderActivity.NotRunningNormally, DefenderStatus.Classify(Active with { AMRunningMode = "SxS Passive Mode" }).Activity);
        Assert.Equal(DefenderActivity.NotRunningNormally, DefenderStatus.Classify(Active with { AMServiceEnabled = false }).Activity);

        // An "off" field wins even when another is missing; missing fields alone are unknown, never active.
        Assert.Equal(DefenderActivity.RealTimeProtectionOff, DefenderStatus.Classify(Active with { AMRunningMode = null, RealTimeProtectionEnabled = false }).Activity);
        Assert.Equal(DefenderActivity.Unknown, DefenderStatus.Classify(Active with { AMRunningMode = null }).Activity);
        Assert.Equal(DefenderActivity.Unknown, DefenderStatus.Classify(DefenderStatusReading.Unreadable("access denied")).Activity);
    }

    [Fact]
    public void Defender_status_is_read_only_for_Defender_alone_and_at_most_once_a_minute()
    {
        var reader = new CountingReader();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var monitor = new DefenderStatusMonitor(reader, time, Microsoft.Extensions.Logging.Abstractions.NullLogger<DefenderStatusMonitor>.Instance);
        var defender = new ScannerProvider(DefenderStatusMonitor.DefenderProviderClsid + " Windows Defender IOfficeAntiVirus implementation", "4.18.1.0 MpOav.dll");
        var both = new ScannerProvider("{00000000-0000-0000-0000-0000000000AA} Other;" + defender.Identity, "1.0 other.dll;4.18.1.0 MpOav.dll");

        Assert.Equal(DefenderActivity.NotApplicable, monitor.Get(new ScannerProvider("{00000000-0000-0000-0000-0000000000AA} Other", "1.0")).Activity);
        Assert.Equal(DefenderActivity.NotApplicable, monitor.Get(both).Activity);
        Assert.Equal(DefenderActivity.NotApplicable, monitor.Get(null).Activity);
        Assert.Equal(0, reader.Reads);

        Assert.Equal(DefenderActivity.Active, monitor.Get(defender).Activity);
        monitor.Get(defender);
        Assert.Equal(1, reader.Reads);
        time.Advance(DefenderStatusMonitor.RefreshInterval);
        monitor.Get(defender);
        monitor.Get(defender, fresh: true);
        Assert.Equal(3, reader.Reads);
    }

    [Fact]
    public void The_real_Defender_status_is_read_without_error_where_its_class_exists()
    {
        DefenderStatusReading reading = new WmiDefenderStatusReader().Read();
        if (reading.Failure is { } failure
            && (failure.Contains("absent", StringComparison.Ordinal) || failure.Contains("access denied", StringComparison.Ordinal) || failure == "not Windows"))
        {
            return; // No Defender (or no right to read it) here: the node treats that as "status unknown".
        }

        Assert.Null(reading.Failure);
        Assert.NotNull(reading.RealTimeProtectionEnabled);
        Assert.NotNull(reading.AMServiceEnabled);
    }

    private sealed class CountingReader : IDefenderStatusReader
    {
        public int Reads { get; private set; }

        public DefenderStatusReading Read()
        {
            Reads++;
            return Active;
        }
    }

    /// <summary>
    /// A harmless buffer is never called harmful, and never called anything but an error when the provider did not
    /// scan. Where the provider answers (S_OK), the answer must be "no detection". Where it is registered but answers
    /// with an error (a GitHub-hosted runner: Defender is installed with real-time protection off, and AMSI answers
    /// 0x80070015, "the device is not ready"), the scanner's result must be the error verdict: that is what makes the
    /// product end the case as a machine without a working scanner (docs/operations.md 14; K5): the proof attempt
    /// records "not detected", so files end "not scanned", and a check job that meets the error with a proof in hand
    /// ends the file "could not be scanned". Which case ran is written to the test's output.
    /// </summary>
    /// <remarks>
    /// What an "S_OK, not detected" from a provider that did not really scan would mean is not this test's to decide:
    /// that is why "no detection" is never "clean" without the node's proof (<see cref="ScannerProofs"/>).
    /// </remarks>
    [Fact]
    public void The_real_scanner_answers_a_harmless_buffer_with_no_detection_or_with_an_error_never_anything_else()
    {
        using var scanner = new AmsiScanner();
        ScannerProvider? provider = scanner.ReadProvider();
        if (provider is null)
        {
            output.WriteLine("No AMSI provider is registered here: nothing to call (the job then ends files \"not scanned\").");
            return;
        }

        using ScanBuffer buffer = ScanBuffer.Allocate(4096);
        byte[] harmless = RandomNumberGenerator.GetBytes(4096);
        buffer.Write(0, harmless, 0, harmless.Length);

        ScanResult result = scanner.Scan(buffer, "yanki-unit-test");

        Assert.Equal(provider, scanner.ReadProvider());
        if (result.HResult == 0)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"The provider answered: AMSI_RESULT {result.Result}, verdict {result.Verdict}."));
            Assert.Equal(ScanVerdict.NoDetection, result.Verdict);
            return;
        }

        // Only the one error a registered provider that is off gives is accepted: any other HRESULT (E_INVALIDARG from a
        // broken call, for example) would turn every scan into "could not be scanned" and must fail here.
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"The provider did not scan: HRESULT 0x{result.HResult:X8}, verdict {result.Verdict}."));
        Assert.Equal(DeviceNotReady, result.HResult);
        Assert.Equal(ScanVerdict.Error, result.Verdict);
    }
}
