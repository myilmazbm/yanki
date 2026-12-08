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
/// sample alone as the whole buffer, as the product's proof is since m4-files-av, scanned once, recorded for this node). No antivirus test string
/// exists anywhere in this process.
/// </summary>
/// <remarks>
/// <para>The verdict hold (the test node's only control; the product has nothing like it): while the file named by
/// <c>--scan-hold-file</c> exists, a scan waits before it reads the buffer, so a flow sees a file "scanning" for as long as
/// it needs and then its verdict arriving live when it deletes the file. A hold left behind ends by itself after
/// <see cref="MostHeld"/> (a line on the console says so), so a flow that failed before its release cannot stop the verdicts of
/// the flows after it; the flows' fixture also deletes the file after every flow.</para>
/// </remarks>
internal static class FakeScanning
{
    /// <summary>The harmless bytes the fake scanner calls harmful (a flow writes them into a file of its own).</summary>
    public static readonly byte[] Marker = Encoding.ASCII.GetBytes("YANKI-FAKE-HARMFUL-MARKER");

    /// <summary>The longest a hold keeps one scan waiting.</summary>
    public static readonly TimeSpan MostHeld = TimeSpan.FromSeconds(60);

    /// <summary>Replaces the scanner and the sample, and makes the proof when the node starts.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="holdFile">The verdict hold's file, or null for no hold.</param>
    public static void Register(IServiceCollection services, string? holdFile)
    {
        services.RemoveAll<IMalwareScanner>();
        services.AddSingleton<IMalwareScanner>(_ => new MarkerScanner(holdFile, TimeProvider.System));
        services.RemoveAll<IScannerTestSample>();
        services.AddSingleton<IScannerTestSample, MarkerSample>();
        services.AddHostedService<ProofAtStart>();
    }

    private sealed class MarkerScanner(string? holdFile, TimeProvider time) : IMalwareScanner
    {
        private static readonly ScannerProvider Provider = new("{00000000-0000-0000-0000-0000000000AB} Test node fake provider", "1.0.0.0 fake.dll");

        public ScannerProvider? ReadProvider() => Provider;

        public ScanResult Scan(ScanBuffer buffer, string contentName)
        {
            WaitWhileHeld();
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

        /// <summary>Waits while the hold file exists, at most <see cref="MostHeld"/> (the scanner's call is synchronous).</summary>
        private void WaitWhileHeld()
        {
            if (holdFile is null)
            {
                return;
            }

            long started = time.GetTimestamp();
            while (File.Exists(holdFile))
            {
                if (time.GetElapsedTime(started) >= MostHeld)
                {
                    Console.WriteLine("yanki-testnode: a verdict hold was not released; the scan goes on");
                    return;
                }

                Thread.Sleep(50);
            }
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
