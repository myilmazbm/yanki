using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Yanki.Files.Scanning;
using Yanki.Server.Cli;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// <c>yanki doctor --prove-scanner</c> through the real command line (closing audit, line 3 G3): the option is bound and
/// reaches the proof action, which records this node's proof. The scanner and the sample are fakes put into the host the
/// command builds (a harmless marker; K8: the standard test string is never made on a development machine). Before the
/// proof is asked for, a plain <c>doctor</c> run shows that the fakes are in place, so the real sample cannot be made
/// even if the hook ever stopped working.
/// </summary>
public sealed class DoctorProveScannerTests
{
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes("YANKI-FAKE-HARMFUL-MARKER");
    private static readonly ScannerProvider Provider = new("{00000000-0000-0000-0000-0000000000AC} Command line fake provider", "1.0.0.0 fake.dll");

    static DoctorProveScannerTests() => YankiTestEnvironment.Ensure();

    [Fact]
    public async Task The_doctor_command_with_prove_scanner_makes_and_records_the_proof()
    {
        string nodeId = "prove-" + Guid.NewGuid().ToString("N")[..8];
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Assert.Equal(ExitCode.Success, await YankiCommandLine.RunAsync(["migrate"], cancel.Token));

        using var hook = FakeScanningHook.Install(nodeId);
        string[] common = ["--role", "worker", "--set", "Yanki:Node:Id=" + nodeId, "--set", "Yanki:Files:ScanWithAmsi=true"];

        // The fakes are in the host the command builds, and nothing was proven yet.
        await YankiCommandLine.RunAsync(["doctor", .. common], cancel.Token);
        Assert.True(hook.Applied, "The fake scanner was not put into the doctor's host: the proof is not asked for.");
        Assert.Equal(0, hook.Scans);
        Assert.Null(await ReadProofAsync(nodeId));

        int exit = await YankiCommandLine.RunAsync(["doctor", DoctorCommand.ProveScannerOption, .. common], cancel.Token);

        Assert.Equal(1, hook.Scans);
        (bool detected, string provider, long size) = (await ReadProofAsync(nodeId))!.Value;
        Assert.True(detected);
        Assert.Equal(Provider.Identity, provider);
        Assert.Equal(Marker.Length, size); // the sample alone, whatever the file limit (m4-files-av (a))

        // Other checks of this machine may fail (no share, no certificate); the exit code then says so, as for any doctor.
        Assert.Contains(exit, new[] { ExitCode.Success, ExitCode.Failure });
    }

    private static async Task<(bool Detected, string Provider, long Size)?> ReadProofAsync(string nodeId)
    {
        await using var connection = new SqlConnection(Environment.GetEnvironmentVariable("YANKI_Database__ConnectionString"));
        await connection.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand("SELECT detected, provider, proven_size_bytes FROM scanner_proofs WHERE node_id = @node", connection);
        command.Parameters.AddWithValue("@node", nodeId);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(CancellationToken.None);
        return await reader.ReadAsync(CancellationToken.None)
            ? (reader.GetBoolean(0), reader.GetString(1), reader.GetInt64(2))
            : null;
    }

    /// <summary>
    /// Replaces the scanner and the sample in every host whose configuration names <c>nodeId</c> (the hosting library's
    /// <c>HostBuilding</c> event, as <c>WebApplicationFactory</c> and the test node use it). Hosts of other tests running
    /// meanwhile are left alone.
    /// </summary>
    private sealed class FakeScanningHook : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _nodeId;
        private readonly List<IDisposable> _subscriptions = [];
        private int _applied;
        private int _scans;

        private FakeScanningHook(string nodeId) => _nodeId = nodeId;

        public bool Applied => Volatile.Read(ref _applied) > 0;

        public int Scans => Volatile.Read(ref _scans);

        public static FakeScanningHook Install(string nodeId)
        {
            var hook = new FakeScanningHook(nodeId);
            hook._subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(hook));
            return hook;
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.Extensions.Hosting")
            {
                lock (_subscriptions)
                {
                    _subscriptions.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == "HostBuilding" && value.Value is IHostBuilder builder)
            {
                builder.ConfigureServices((context, services) =>
                {
                    if (context.Configuration["Yanki:Node:Id"] != _nodeId)
                    {
                        return;
                    }

                    services.RemoveAll<IMalwareScanner>();
                    services.AddSingleton<IMalwareScanner>(new MarkerScanner(this));
                    services.RemoveAll<IScannerTestSample>();
                    services.AddSingleton<IScannerTestSample, MarkerSample>();
                    Interlocked.Increment(ref _applied);
                });
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            lock (_subscriptions)
            {
                foreach (IDisposable subscription in _subscriptions)
                {
                    subscription.Dispose();
                }

                _subscriptions.Clear();
            }
        }

        private sealed class MarkerScanner(FakeScanningHook hook) : IMalwareScanner
        {
            public ScannerProvider? ReadProvider() => Provider;

            public ScanResult Scan(ScanBuffer buffer, string contentName)
            {
                Interlocked.Increment(ref hook._scans);
                byte[] tail = new byte[Marker.Length];
                buffer.Read(buffer.Length - tail.Length, tail, 0, tail.Length);
                return tail.AsSpan().SequenceEqual(Marker)
                    ? new ScanResult(ScanVerdict.Malware, 0, AmsiResults.Detected)
                    : new ScanResult(ScanVerdict.NoDetection, 0, AmsiResults.NotDetected);
            }
        }

        private sealed class MarkerSample : IScannerTestSample
        {
            public byte[] CreateBytes() => (byte[])Marker.Clone();
        }
    }
}
