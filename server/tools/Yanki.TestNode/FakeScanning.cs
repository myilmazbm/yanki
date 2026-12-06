using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Yanki.Files.Scanning;

namespace Yanki.TestNode;

/// <summary>
/// The fakes, the way <c>FilePathTests</c> makes them: a scanner that calls a buffer harmful when it holds a harmless
/// marker, a proof sample that is that marker, and, at the start, the proof <c>yanki doctor --prove-scanner</c> makes (the
/// sample at the end of a buffer of the file limit's size, scanned once, recorded for this node). No antivirus test string
/// exists anywhere in this process.
/// </summary>
internal static class FakeScanning
{
    /// <summary>The harmless bytes the fake scanner calls harmful (a flow writes them into a file of its own).</summary>
    public static readonly byte[] Marker = Encoding.ASCII.GetBytes("YANKI-FAKE-HARMFUL-MARKER");

    /// <summary>Replaces the scanner and the sample, and makes the proof when the node starts.</summary>
    /// <param name="services">The host's services.</param>
    public static void Register(IServiceCollection services)
    {
        services.RemoveAll<IMalwareScanner>();
        services.AddSingleton<IMalwareScanner, MarkerScanner>();
        services.RemoveAll<IScannerTestSample>();
        services.AddSingleton<IScannerTestSample, MarkerSample>();
        services.AddHostedService<ProofAtStart>();
    }

    private sealed class MarkerScanner : IMalwareScanner
    {
        private static readonly ScannerProvider Provider = new("{00000000-0000-0000-0000-0000000000AB} Test node fake provider", "1.0.0.0 fake.dll");

        public ScannerProvider? ReadProvider() => Provider;

        public ScanResult Scan(ScanBuffer buffer, string contentName)
        {
            byte[] block = new byte[1 << 20];
            long overlap = Marker.Length - 1;
            for (long offset = 0; offset < buffer.Length; offset += block.Length - overlap)
            {
                int count = (int)Math.Min(block.Length, buffer.Length - offset);
                buffer.Read(offset, block, 0, count);
                if (block.AsSpan(0, count).IndexOf(Marker) >= 0)
                {
                    return new ScanResult(ScanVerdict.Malware, 0, AmsiResults.Detected);
                }

                if (offset + count >= buffer.Length)
                {
                    break;
                }
            }

            return new ScanResult(ScanVerdict.NoDetection, 0, AmsiResults.NotDetected);
        }
    }

    internal sealed class MarkerSample : IScannerTestSample
    {
        public byte[] CreateBytes() => (byte[])Marker.Clone();
    }

    /// <summary>
    /// The proof, before any hosted service starts (so before the node answers): what an operator runs once after
    /// installation. A node with scanning on that cannot make it stops, rather than calling every file "not scanned".
    /// </summary>
    internal sealed class ProofAtStart(ScannerProofAction action, IConfiguration configuration) : IHostedLifecycleService
    {
        public async Task StartingAsync(CancellationToken cancellationToken)
        {
            if (!configuration.GetValue("Yanki:Files:ScanWithAmsi", true))
            {
                return;
            }

            ProofAttempt attempt = await action.RunAsync(cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"yanki-testnode: fake scanner proof: {attempt.Message}");
            if (attempt.Attempted && !attempt.Detected)
            {
                throw new InvalidOperationException("The fake scanner proof was not made: " + attempt.Message);
            }
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
