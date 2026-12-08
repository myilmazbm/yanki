using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Files.Scanning;

namespace Yanki.TestNode;

/// <summary>
/// The scanner of M4's line-8 measurement (<c>--testnode-scanner amsi-measure</c>; docs/m4-plan.md T13: "in the
/// measurement only the verdict is fake, the buffer is real"). Every buffer the product's file check hands over goes to
/// the product's own <see cref="AmsiScanner"/> (the registered provider, the real call, the whole buffer); its answer is
/// returned unchanged. The one thing replaced is the proof: the product proves a provider by scanning the standard
/// antivirus test string, which is never created on a development machine (K8), so the proof's sample is the harmless
/// marker of <see cref="FakeScanning"/> (the proof's buffer is that marker alone, as the product's proof is the test
/// string alone since m4-files-av) and a buffer that ENDS with it is called malware after the real scan has run.
/// No test string exists in this process; no setting of the antimalware product is read or changed beyond what the
/// product itself reads (its registration, and Defender's status).
/// </summary>
internal static class MeasureScanning
{
    /// <summary>Replaces the scanner and the sample, and makes the proof when the node starts.</summary>
    /// <param name="services">The host's services (the product's registrations are already in).</param>
    public static void Register(IServiceCollection services)
    {
        services.TryAddSingleton<AmsiScanner>();
        services.RemoveAll<IMalwareScanner>();
        services.AddSingleton<IMalwareScanner>(static sp => new RealBufferScanner(sp.GetRequiredService<AmsiScanner>()));
        services.RemoveAll<IScannerTestSample>();
        services.AddSingleton<IScannerTestSample, FakeScanning.MarkerSample>();
        services.AddHostedService<FakeScanning.ProofAtStart>();
    }

    /// <summary>True when the last bytes of <paramref name="buffer"/> are the marker (the proof's buffer, which is the marker alone, or a file that ends with it).</summary>
    internal static bool EndsWithMarker(ScanBuffer buffer)
    {
        int length = FakeScanning.Marker.Length;
        if (buffer.Length < length)
        {
            return false;
        }

        byte[] tail = new byte[length];
        buffer.Read(buffer.Length - length, tail, 0, length);
        return tail.AsSpan().SequenceEqual(FakeScanning.Marker);
    }

    private sealed class RealBufferScanner(AmsiScanner amsi) : IMalwareScanner
    {
        public ScannerProvider? ReadProvider() => amsi.ReadProvider();

        public ScanResult Scan(ScanBuffer buffer, string contentName)
        {
            // The real provider sees the whole buffer every time, the proof's included.
            ScanResult real = amsi.Scan(buffer, contentName);
            return real.Verdict == ScanVerdict.NoDetection && EndsWithMarker(buffer)
                ? new ScanResult(ScanVerdict.Malware, 0, AmsiResults.Detected)
                : real;
        }
    }
}
