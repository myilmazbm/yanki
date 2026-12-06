using System.Diagnostics;
using System.Globalization;
using Xunit.Abstractions;
using Yanki.Core.Files;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Integration;
using Yanki.Testing.Realtime;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Files.Uploads;

/// <summary>
/// Diagnostic numbers for the upload path (not a recorded measurement): ten concurrent 100 MiB uploads against one
/// node on loopback, per-part time, allocation per part (the whole test process: server and client), the process's
/// working set, the thread pool, and a chat send's send→ack latency on the same node before and during the uploads.
/// Runs only with <c>YANKI_BENCH=1</c>; the share is <c>YANKI_UPLOAD_BENCH_SHARE</c> (a folder; default under temp).
/// </summary>
public sealed class UploadLoadMeasurement(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Uploads = 10;
    private const int Rounds = 8;
    private const int FileBytes = 100 * 1024 * 1024;
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(120);

    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    [RequiresSqlServerFact]
    public async Task Ten_concurrent_100_MiB_uploads_and_a_chat_send_probe()
    {
        if (!Enabled)
        {
            return;
        }

        string root = Environment.GetEnvironmentVariable("YANKI_UPLOAD_BENCH_SHARE") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Path.GetTempPath(), "yanki-tests");
        string share = Path.Combine(root, "bench-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        try
        {
            await using UploadNode node = await UploadNode.StartAsync(fixture.ConnectionString, share, "bench-" + Guid.NewGuid().ToString("N")[..6], "api,worker");
            Guid[] users = await fixture.CreateUsersAsync(Uploads + 2, "bench-" + Guid.NewGuid().ToString("N")[..6] + "-", CancellationToken.None);
            string ownerToken = await node.IssueTokenAsync(users[0]);
            using HttpClient owner = node.Http(ownerToken);
            Guid conversation = await CreateGroupAsync(owner, users[1..]);
            var clients = new HttpClient[Uploads];
            for (int i = 0; i < Uploads; i++)
            {
                clients[i] = node.Http(await node.IssueTokenAsync(users[i + 1]));
            }

            byte[] file = Content(FileBytes, seed: 42);
            await using RealtimeTestClient chat = await ConnectAsync(node, ownerToken);

            // Warm-up: one upload, some sends.
            await UploadOneAsync(clients[0], conversation, file, []);
            for (int i = 0; i < 20; i++)
            {
                _ = await SeamCluster.SendAsync(chat, conversation, "warm", CancellationToken.None);
                await Task.Delay(ProbeInterval);
            }

            List<double> idle = await ProbeAsync(chat, conversation, TimeSpan.FromSeconds(5), () => false);

            var parts = new System.Collections.Concurrent.ConcurrentBag<double>();
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            int gen2Before = GC.CollectionCount(2);
            using var process = Process.GetCurrentProcess();
            long peakWorkingSet = 0;
            int peakThreads = 0;
            long peakPending = 0;
            bool done = false;
            var sampler = Task.Run(async () =>
            {
                while (!Volatile.Read(ref done))
                {
                    process.Refresh();
                    peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
                    peakThreads = Math.Max(peakThreads, ThreadPool.ThreadCount);
                    peakPending = Math.Max(peakPending, ThreadPool.PendingWorkItemCount);
                    await Task.Delay(50);
                }
            });

            var watch = Stopwatch.StartNew();
            Task uploads = Task.WhenAll(clients.Select(async client =>
            {
                // Each of the ten clients uploads Rounds files one after the other: ten uploads run at every moment.
                for (int round = 0; round < Rounds; round++)
                {
                    await UploadOneAsync(client, conversation, file, parts);
                }
            }));
            List<double> busy = await ProbeAsync(chat, conversation, TimeSpan.FromHours(1), () => uploads.IsCompleted);
            await uploads;
            double seconds = watch.Elapsed.TotalSeconds;
            Volatile.Write(ref done, true);
            await sampler;
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            int partCount = parts.Count;

            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"cpus {Environment.ProcessorCount}; {Uploads} concurrent x {Rounds} rounds x {FileBytes / 1048576} MiB in {seconds:F1} s ({Uploads * Rounds * (FileBytes / 1048576.0) / seconds:F0} MiB/s)"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"part (client view, PUT to 204): p50 {Percentile(parts, 50):F1} ms, p95 {Percentile(parts, 95):F1} ms, p99 {Percentile(parts, 99):F1} ms, n {partCount}"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"allocated per part (whole process): {allocated / (double)partCount / 1024:F0} KiB; gen2 collections {GC.CollectionCount(2) - gen2Before}"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"peak working set {peakWorkingSet / 1048576.0:F0} MiB; peak pool threads {peakThreads}; peak pending work items {peakPending}"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"send->ack idle: p50 {Percentile(idle, 50):F2} ms, p99 {Percentile(idle, 99):F2} ms, n {idle.Count}"));
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"send->ack during uploads: p50 {Percentile(busy, 50):F2} ms, p99 {Percentile(busy, 99):F2} ms, max {busy.Max():F2} ms, n {busy.Count}"));

            foreach (HttpClient client in clients)
            {
                client.Dispose();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(share, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    /// <summary>
    /// m4-upload-stall: one 100 MiB upload at a time to a local folder share, a warm-up and then three timed runs (whole
    /// upload and allocation of the whole process per run), to show what the part body's stall rule costs a healthy upload.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task One_100_MiB_upload_three_times()
    {
        if (!Enabled)
        {
            return;
        }

        string share = Path.Combine(Path.GetTempPath(), "yanki-tests", "bench-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        try
        {
            await using UploadNode node = await UploadNode.StartAsync(fixture.ConnectionString, share, "bench1-" + Guid.NewGuid().ToString("N")[..6], "api");
            Guid[] users = await fixture.CreateUsersAsync(2, "bench1-" + Guid.NewGuid().ToString("N")[..6] + "-", CancellationToken.None);
            using HttpClient owner = node.Http(await node.IssueTokenAsync(users[0]));
            Guid conversation = await CreateGroupAsync(owner, users[1]);
            byte[] file = Content(FileBytes, seed: 43);
            await UploadOneAsync(owner, conversation, file, []);
            for (int run = 1; run <= 3; run++)
            {
                var parts = new System.Collections.Concurrent.ConcurrentBag<double>();
                long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                long started = Stopwatch.GetTimestamp();
                await UploadOneAsync(owner, conversation, file, parts);
                double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"run {run}: 100 MiB in {ms:F0} ms ({FileBytes / 1048576.0 / (ms / 1000):F0} MiB/s); part p50 {Percentile(parts, 50):F1} ms, max {parts.Max():F1} ms; allocated {allocated / 1048576.0:F1} MiB (whole process)"));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(share, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    private static async Task UploadOneAsync(HttpClient http, Guid conversation, byte[] file, System.Collections.Concurrent.ConcurrentBag<double> parts)
    {
        Guid id = await OpenFileAsync(http, conversation, file.Length, "bench.bin", "application/octet-stream");
        try
        {
            await SendPartsAsync(http, id, file, parts);
        }
        finally
        {
            // The share holds one file per client at a time (ten uploads), not the whole run.
            _ = await CancelAsync(http, id);
        }
    }

    private static async Task SendPartsAsync(HttpClient http, Guid id, byte[] file, System.Collections.Concurrent.ConcurrentBag<double> parts)
    {
        int count = FileContract.PartCount(file.Length);
        for (int part = 1; part <= count; part++)
        {
            long started = Stopwatch.GetTimestamp();
            Answer answer = await PutPartAsync(http, id, part, Part(file, part));
            parts.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Assert.Equal(204, answer.Status);
        }

        Assert.Equal(200, (await CompleteAsync(http, id)).Status);
    }

    /// <summary>One send every 120 ms (inside the default per-user send budget of 10 a second), send→ack each, until <paramref name="stop"/> or <paramref name="duration"/>.</summary>
    private static async Task<List<double>> ProbeAsync(RealtimeTestClient chat, Guid conversation, TimeSpan duration, Func<bool> stop)
    {
        var latencies = new List<double>();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < duration && !stop())
        {
            long started = Stopwatch.GetTimestamp();
            _ = await SeamCluster.SendAsync(chat, conversation, "probe", CancellationToken.None);
            latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            await Task.Delay(ProbeInterval);
        }

        return latencies;
    }

    private static async Task<RealtimeTestClient> ConnectAsync(UploadNode node, string token)
    {
        var socket = new System.Net.WebSockets.ClientWebSocket();
        await socket.ConnectAsync(new UriBuilder(node.Address) { Scheme = "ws", Path = "/ws" }.Uri, CancellationToken.None);
        var client = new RealtimeTestClient(socket);
        await client.HandshakeAsync(token, CancellationToken.None);
        return client;
    }

    private static double Percentile(IEnumerable<double> values, int percentile)
    {
        double[] sorted = values.Order().ToArray();
        return sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(percentile / 100.0 * sorted.Length) - 1)];
    }
}
