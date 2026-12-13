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
    private const int DownloadBytes = 100 * 1024 * 1024;

    private static readonly byte[] Block = new byte[1024 * 1024];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "flush-load-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_root);

    /// <summary>
    /// Clients doing create, open, 1 MiB write, flush, close and delete back to back for 15 s; every flush (the check's too)
    /// takes the given delay more; a check every second, awaited within the limit as the node's monitor does. The store has
    /// the shipped defaults (<c>ShareCallWorkers</c>, <c>ShareProbeTimeoutSeconds</c>). <c>YANKI_FLUSH_LOAD</c> picks the
    /// runs as <c>clients:delayMs</c> pairs (default <c>50:200,50:500,200:200,200:500</c>). <c>YANKI_FLUSH_WRITE_DELAY_MS</c>
    /// (default 0; m4-share-writes) makes every write, the check's too, block the thread that issues it that long, as a write
    /// a healthy share completes synchronously. <c>YANKI_FLUSH_SIDE=1</c> (m4-share-writes fix round) runs 100 MiB downloads
    /// and two writers of 8 MiB parts beside the clients.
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
        bool side = string.Equals(Environment.GetEnvironmentVariable("YANKI_FLUSH_SIDE"), "1", StringComparison.Ordinal);
        foreach (string run in runs.Split(','))
        {
            string[] pair = run.Split(':');
            int clients = int.Parse(pair[0], CultureInfo.InvariantCulture);
            var delay = TimeSpan.FromMilliseconds(int.Parse(pair[1], CultureInfo.InvariantCulture));
            output.WriteLine(await RunAsync(clients, delay, writeDelay, side, TimeSpan.FromSeconds(15)));
        }
    }

    private async Task<string> RunAsync(int clients, TimeSpan flushDelay, TimeSpan writeDelay, bool side, TimeSpan length)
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

        // Beside the load (YANKI_FLUSH_SIDE=1; m4-share-writes fix round): one download of a 100 MiB object after another in
        // 64 KiB reads, as the download endpoint copies, cut off when the load ends (what counts is its rate under the load),
        // and two writers of 8 MiB parts (one write of 8 MiB, a flush, back to back), as the upload's part endpoint.
        var downloads = new ConcurrentBag<double>();
        var bigParts = new ConcurrentBag<double>();
        long downloadBytes = 0;
        double downloadMs = 0;
        int downloadNoWorker = 0, downloadFailures = 0, bigNoWorker = 0, bigFailures = 0, readsAtStart = slow.Reads;
        string? bigKey = null;
        if (side)
        {
            bigKey = BlobKeys.Temporary(Guid.CreateVersion7());
            await store.CreateTemporaryAsync(bigKey, CancellationToken.None);
            IBlobWriter writer = await store.OpenWriterAsync(bigKey, CancellationToken.None);
            await using (writer)
            {
                await writer.WriteAsync(0, new byte[DownloadBytes], CancellationToken.None);
                await writer.FlushAsync(CancellationToken.None);
            }

            readsAtStart = slow.Reads;
            clock.Restart();
        }

        async Task DownloadsAsync()
        {
            await Task.Yield();
            byte[] buffer = new byte[64 * 1024];
            long runStarted = Stopwatch.GetTimestamp();
            while (clock.Elapsed < length)
            {
                long started = Stopwatch.GetTimestamp();
                long read = 0;
                try
                {
                    Stream stream = await store.OpenReadAsync(bigKey!, CancellationToken.None);
                    await using (stream)
                    {
                        int n;
                        while (clock.Elapsed < length && (n = await stream.ReadAsync(buffer, CancellationToken.None)) > 0)
                        {
                            read += n;
                            Interlocked.Add(ref downloadBytes, n);
                        }
                    }

                    if (read == DownloadBytes)
                    {
                        downloads.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    }
                }
                catch (BlobStoreUnavailableException ex) when (ex.InnerException is ShareCallTimeoutException { Ran: false })
                {
                    Interlocked.Increment(ref downloadNoWorker);
                }
                catch (BlobStoreException)
                {
                    Interlocked.Increment(ref downloadFailures);
                }
            }

            downloadMs = Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds;
        }

        async Task BigPartsAsync()
        {
            await Task.Yield();
            byte[] part = new byte[8 * 1024 * 1024];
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
                        await writer.WriteAsync(0, part, CancellationToken.None);
                        await writer.FlushAsync(CancellationToken.None);
                    }

                    _ = await store.DeleteAsync(key, CancellationToken.None);
                    bigParts.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (BlobStoreUnavailableException ex) when (ex.InnerException is ShareCallTimeoutException { Ran: false })
                {
                    Interlocked.Increment(ref bigNoWorker);
                }
                catch (BlobStoreException)
                {
                    Interlocked.Increment(ref bigFailures);
                }
            }
        }

        Task[] all = [
            .. Enumerable.Range(0, clients).Select(_ => Task.Run(ClientAsync)),
            Task.Run(ChecksAsync),
            .. side ? [Task.Run(DownloadsAsync), Task.Run(BigPartsAsync), Task.Run(BigPartsAsync)] : Array.Empty<Task>(),
        ];
        await Task.WhenAll(all);
        if (bigKey is not null)
        {
            _ = await store.DeleteAsync(bigKey, CancellationToken.None);
        }

        double[] p = [.. parts.Order()];
        double[] c = [.. checks.Select(static x => x.Ms).Order()];
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"== {clients} clients, flush +{flushDelay.TotalMilliseconds:0} ms, write +{writeDelay.TotalMilliseconds:0} ms (on pool threads {slow.PoolWrites}, on the I/O lane {slow.IoLaneWrites} of {slow.Writes}), {length.TotalSeconds:0} s, workers {defaults.ShareCallWorkers} + I/O lane {defaults.ShareCallWorkers} + check lane {ShareBlobStore.CheckLaneWorkers}, limit {limit.TotalSeconds:0} s, {Environment.ProcessorCount} logical processors ==\n");
        text.Append(CultureInfo.InvariantCulture, $"checks n={c.Length} passed={checks.Count(static x => x.Passed)} outcomes [{string.Join(' ', checks.GroupBy(static x => x.Outcome).Select(static g => $"{g.Key}x{g.Count()}"))}] ms min {At(c, 0):0} p50 {At(c, 0.5):0} max {At(c, 1):0} (limit {limit.TotalMilliseconds:0})\n");
        text.Append(CultureInfo.InvariantCulture, $"parts done={p.Length} ({p.Length / length.TotalSeconds:0.0}/s) ms p50 {At(p, 0.5):0} p99 {At(p, 0.99):0} max {At(p, 1):0}; 503 no-worker={noWorker}; other failures={otherFailures}\n");
        text.Append(CultureInfo.InvariantCulture, $"store threads max {store.Workers.MaxThreads} (requests) + {store.IoLane.MaxThreads} (I/O lane) + {store.CheckLane.MaxThreads} (check lane)\n");
        if (side)
        {
            double[] d = [.. downloads.Order()];
            double[] b = [.. bigParts.Order()];
            double mib = downloadBytes / (1024.0 * 1024.0);
            text.Append(CultureInfo.InvariantCulture, $"beside: 100 MiB downloads done={d.Length} ms p50 {At(d, 0.5):0} max {At(d, 1):0}; read {mib:0} MiB in {downloadMs:0} ms ({mib / (downloadMs / 1000):0.0} MiB/s), {slow.Reads - readsAtStart} share reads (incl. the checks'); 503 no-worker={downloadNoWorker}; other failures={downloadFailures}\n");
            text.Append(CultureInfo.InvariantCulture, $"beside: 8 MiB parts (2 writers) done={b.Length} ms p50 {At(b, 0.5):0} p99 {At(b, 0.99):0} max {At(b, 1):0}; 503 no-worker={bigNoWorker}; other failures={bigFailures}\n");
        }

        return text.ToString();
    }

    private static double At(double[] sorted, double q) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];

    /// <summary>
    /// A healthy share whose flushes take <paramref name="delay"/> more, on the thread that flushes (a worker), and whose
    /// writes block the thread that issues them <paramref name="writeDelay"/> (counted, and how many of them on a pool thread
    /// and on the store's I/O lane).
    /// </summary>
    private sealed class SlowFlush(TimeSpan delay, TimeSpan writeDelay) : ShareCallHook
    {
        private int _writes;
        private int _poolWrites;
        private int _ioLaneWrites;
        private int _reads;

        public int Writes => Volatile.Read(ref _writes);

        public int Reads => Volatile.Read(ref _reads);

        public int PoolWrites => Volatile.Read(ref _poolWrites);

        public int IoLaneWrites => Volatile.Read(ref _ioLaneWrites);

        public override void Enter(ShareOperation operation, string key)
        {
            if (operation == ShareOperation.Flush)
            {
                Thread.Sleep(delay);
            }
        }

        public override ValueTask EnterIoAsync(ShareOperation operation, string key)
        {
            if (operation == ShareOperation.Read)
            {
                Interlocked.Increment(ref _reads);
            }

            if (operation == ShareOperation.Write && writeDelay > TimeSpan.Zero)
            {
                Interlocked.Increment(ref _writes);
                if (Thread.CurrentThread.IsThreadPoolThread)
                {
                    Interlocked.Increment(ref _poolWrites);
                }

                if (Thread.CurrentThread.Name == "yanki-share-io")
                {
                    Interlocked.Increment(ref _ioLaneWrites);
                }

                Thread.Sleep(writeDelay);
            }

            return ValueTask.CompletedTask;
        }
    }
}
