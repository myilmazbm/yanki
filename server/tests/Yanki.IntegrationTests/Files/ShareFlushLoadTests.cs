using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Yanki.Core.Configuration;
using Yanki.Core.Files;
using Yanki.Files;
using Yanki.IntegrationTests.Host;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// m4-share-silence, the lead's decisions D1 to D3: a busy but healthy share (a local folder whose flushes are slowed to what
/// an 8 MiB part's flush can take on SMB) under many clients at once, with the share check running every second beside them.
/// Shows that the check measures the share, not the requests' queue (its own lane), and what the default bound of request
/// workers costs. A kept measurement: runs only with <c>YANKI_FILES_MEASURE=1</c>.
/// </summary>
public sealed class ShareFlushLoadTests(ITestOutputHelper output) : IDisposable
{
    private static readonly byte[] Block = new byte[1024 * 1024];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "flush-load-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_root);

    /// <summary>
    /// Clients doing create, open, 1 MiB write, flush, close and delete back to back for 15 s; every flush (the check's too)
    /// takes the given delay more; a check every second, awaited within the limit as the node's monitor does. The store has
    /// the shipped defaults (<c>ShareCallWorkers</c>, <c>ShareProbeTimeoutSeconds</c>). <c>YANKI_FLUSH_LOAD</c> picks the
    /// runs as <c>clients:delayMs</c> pairs (default <c>50:200,50:500,200:200,200:500</c>). <c>YANKI_FLUSH_WRITE_DELAY_MS</c>
    /// (default 0; m4-share-writes) makes every write, the check's too, block the thread that issues it that long, as a write
    /// a healthy share completes synchronously.
    /// </summary>
    [Fact]
    public async Task Measure_a_busy_healthy_share_with_the_check_beside_it()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("YANKI_FILES_MEASURE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        string runs = Environment.GetEnvironmentVariable("YANKI_FLUSH_LOAD") ?? "50:200,50:500,200:200,200:500";
        var writeDelay = TimeSpan.FromMilliseconds(int.Parse(Environment.GetEnvironmentVariable("YANKI_FLUSH_WRITE_DELAY_MS") ?? "0", CultureInfo.InvariantCulture));
        foreach (string run in runs.Split(','))
        {
            string[] pair = run.Split(':');
            int clients = int.Parse(pair[0], CultureInfo.InvariantCulture);
            var delay = TimeSpan.FromMilliseconds(int.Parse(pair[1], CultureInfo.InvariantCulture));
            output.WriteLine(await RunAsync(clients, delay, writeDelay, TimeSpan.FromSeconds(15)));
        }
    }

    private async Task<string> RunAsync(int clients, TimeSpan flushDelay, TimeSpan writeDelay, TimeSpan length)
    {
        string root = Path.Combine(_root, $"{clients}-{flushDelay.TotalMilliseconds:0}");
        Directory.CreateDirectory(root);
        var defaults = new FilesOptions();
        var limit = TimeSpan.FromSeconds(defaults.ShareProbeTimeoutSeconds);
        var status = new FileShareStatus();
        status.Record(new FileShareProbeResult(true, null, null, TimeSpan.FromMilliseconds(1), null), DateTimeOffset.UtcNow);
        var slow = new SlowFlush(flushDelay, writeDelay);
        var store = new ShareBlobStore(root, status, defaults.ShareCallWorkers, limit, TimeProvider.System, logger: null)
        {
            Hook = slow,
        };

        var parts = new ConcurrentBag<double>();
        var checks = new ConcurrentBag<(double Ms, bool Passed, string Outcome)>();
        int noWorker = 0;
        int otherFailures = 0;
        var clock = Stopwatch.StartNew();

        async Task ClientAsync()
        {
            await Task.Yield();
            while (clock.Elapsed < length)
            {
                long started = Stopwatch.GetTimestamp();
                string key = BlobKeys.Temporary(Guid.CreateVersion7());
                try
                {
                    await store.CreateTemporaryAsync(key, CancellationToken.None);
                    IBlobWriter writer = await store.OpenWriterAsync(key, CancellationToken.None);
                    await using (writer)
                    {
                        await writer.WriteAsync(0, Block, CancellationToken.None);
                        await writer.FlushAsync(CancellationToken.None);
                    }

                    _ = await store.DeleteAsync(key, CancellationToken.None);
                    parts.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (BlobStoreUnavailableException ex) when (ex.InnerException is ShareCallTimeoutException { Ran: false })
                {
                    Interlocked.Increment(ref noWorker);
                }
                catch (BlobStoreException)
                {
                    Interlocked.Increment(ref otherFailures);
                }
            }
        }

        async Task ChecksAsync()
        {
            while (clock.Elapsed < length)
            {
                long started = Stopwatch.GetTimestamp();
                FileShareProbeResult result;
                try
                {
                    result = await FileShareProbe.RunAsync(store, CancellationToken.None).WaitAsync(limit);
                }
                catch (TimeoutException)
                {
                    result = FileShareProbeResult.TimedOut(limit);
                }

                string outcome = result.Available ? "passed" : result.NotRun ? "not-run" : result.FailedStep?.ToString() ?? "failed";
                checks.Add((Stopwatch.GetElapsedTime(started).TotalMilliseconds, result.Available, outcome));
                TimeSpan rest = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(started);
                if (rest > TimeSpan.Zero)
                {
                    await Task.Delay(rest);
                }
            }
        }

        Task[] all = [.. Enumerable.Range(0, clients).Select(_ => Task.Run(ClientAsync)), Task.Run(ChecksAsync)];
        await Task.WhenAll(all);

        double[] p = [.. parts.Order()];
        double[] c = [.. checks.Select(static x => x.Ms).Order()];
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"== {clients} clients, flush +{flushDelay.TotalMilliseconds:0} ms, write +{writeDelay.TotalMilliseconds:0} ms (on pool threads {slow.PoolWrites} of {slow.Writes}), {length.TotalSeconds:0} s, workers {defaults.ShareCallWorkers} + check lane {ShareBlobStore.CheckLaneWorkers}, limit {limit.TotalSeconds:0} s, {Environment.ProcessorCount} logical processors ==\n");
        text.Append(CultureInfo.InvariantCulture, $"checks n={c.Length} passed={checks.Count(static x => x.Passed)} outcomes [{string.Join(' ', checks.GroupBy(static x => x.Outcome).Select(static g => $"{g.Key}x{g.Count()}"))}] ms min {At(c, 0):0} p50 {At(c, 0.5):0} max {At(c, 1):0} (limit {limit.TotalMilliseconds:0})\n");
        text.Append(CultureInfo.InvariantCulture, $"parts done={p.Length} ({p.Length / length.TotalSeconds:0.0}/s) ms p50 {At(p, 0.5):0} p99 {At(p, 0.99):0} max {At(p, 1):0}; 503 no-worker={noWorker}; other failures={otherFailures}\n");
        text.Append(CultureInfo.InvariantCulture, $"store threads max {store.Workers.MaxThreads} (requests) + {store.CheckLane.MaxThreads} (check lane)\n");
        return text.ToString();
    }

    private static double At(double[] sorted, double q) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];

    /// <summary>
    /// A healthy share whose flushes take <paramref name="delay"/> more, on the thread that flushes (a worker), and whose
    /// writes block the thread that issues them <paramref name="writeDelay"/> (counted, and how many of them on a pool thread).
    /// </summary>
    private sealed class SlowFlush(TimeSpan delay, TimeSpan writeDelay) : ShareCallHook
    {
        private int _writes;
        private int _poolWrites;

        public int Writes => Volatile.Read(ref _writes);

        public int PoolWrites => Volatile.Read(ref _poolWrites);

        public override void Enter(ShareOperation operation, string key)
        {
            if (operation == ShareOperation.Flush)
            {
                Thread.Sleep(delay);
            }
        }

        public override ValueTask EnterIoAsync(ShareOperation operation, string key)
        {
            if (operation == ShareOperation.Write && writeDelay > TimeSpan.Zero)
            {
                Interlocked.Increment(ref _writes);
                if (Thread.CurrentThread.IsThreadPoolThread)
                {
                    Interlocked.Increment(ref _poolWrites);
                }

                Thread.Sleep(writeDelay);
            }

            return ValueTask.CompletedTask;
        }
    }
}
