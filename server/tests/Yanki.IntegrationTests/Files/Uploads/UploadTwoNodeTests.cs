using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Yanki.Core.Files;
using Yanki.Files;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics.Metrics;
using Yanki.Server.Hosting;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Files.Uploads;

/// <summary>
/// M4 exit criterion 2, the node change (docs/m4-plan.md §1.3): two nodes share SQL and the share; the parts of one
/// upload alternate between them, one part is cut by the network in the middle, one node goes away while it is receiving
/// a part (whose resend the other node accepts) and comes back, and the complete lands on the other.
/// What it shows is the server's state across the node change, as each node reports it: the part cut on B and the half
/// part A was receiving when it went are not recorded (B reports part 1 only); B accepts the resend and reports parts 1
/// and 2; A, back, reports the same and accepts part 3; the complete on B and its repeat on A answer the same attachment;
/// the stored file's SHA-256 is the source's and the temporary object is gone. The test is the client and decides what
/// it sends next, so it does not show that a client sends nothing finished again: that is the product client's
/// behaviour, shown on one node by the cut flows (clients/apps/desktop/harness/cut.ts, shell and web).
/// What it does show from the nodes' side is that a recorded part is not accepted twice across the node change
/// (docs/protocol.md: a recorded part's second send is answered from SQL, nothing is written): every node's share is
/// wrapped by test code that logs each write to the upload's temporary object, and once B has recorded part 2 the test
/// sends part 1 again to B (recorded on A) and part 2 again to A, back (recorded on B); both answer 204 and no node
/// writes into the range of part 1 or 2 from then on.
/// </summary>
public sealed class UploadTwoNodeTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const int P = FileContract.PartBytes;

    [RequiresSqlServerFact]
    public Task An_upload_survives_a_cut_part_and_a_node_going_away_mid_part_and_completes_on_the_other_node() =>
        RunAsync(orderly: false);

    /// <summary>
    /// The same, with node A stopped in an orderly way (a service stop) while it is receiving the part: the drain, then the
    /// web server waits for the part in flight until the node's shutdown time ends and cuts it. The stop returns without
    /// an exception within that time (a requested stop that ran out of time is still a requested stop, ending with 0).
    /// </summary>
    [RequiresSqlServerFact]
    public Task An_upload_survives_an_orderly_stop_of_the_node_receiving_a_part() =>
        RunAsync(orderly: true);

    private async Task RunAsync(bool orderly)
    {
        string share = Path.Combine(Path.GetTempPath(), "yanki-tests", "share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        UploadNode? a = null;
        UploadNode? b = null;
        try
        {
            // Every node's share logs its writes to the temporary object (test code; the product is unchanged), and node
            // A's tells when it writes, so the node is known to be receiving the part when it goes.
            var writes = new WriteLog();
            WriteSignalStore? storeOfA = null;
            a = await UploadNode.StartAsync(
                fixture.ConnectionString,
                share,
                "two-a-" + suffix,
                "api",
                services => services.AddSingleton<IBlobStore>(sp =>
                    storeOfA = new WriteSignalStore(ActivatorUtilities.CreateInstance<ShareBlobStore>(sp), writes)),
                "Yanki:Server:DrainSeconds=" + (orderly ? "1" : "0"));
            _ = a.App.Services.GetRequiredService<IBlobStore>();
            b = await UploadNode.StartAsync(fixture.ConnectionString, share, "two-b-" + suffix, "api", LoggedShare(writes));
            Guid[] users = await fixture.CreateUsersAsync(2, "two-" + suffix + "-", CancellationToken.None);
            string token = await a.IssueTokenAsync(users[0]);
            using HttpClient ownerOnA = a.Http(token);
            using HttpClient onB = b.Http(token);
            Guid conversation = await CreateGroupAsync(ownerOnA, users[1]);

            byte[] file = Content((2 * P) + (3 * 1024 * 1024), seed: 10);
            Guid id = await OpenFileAsync(ownerOnA, conversation, file.Length, "kayit.mp4", "video/mp4");

            // Part 1 on node A.
            Assert.Equal(204, (await PutPartAsync(ownerOnA, id, 1, Part(file, 1))).Status);

            // Part 2 on node B, cut by the network half way: nothing of it is recorded.
            await SendCutAsync(b.Address, token, id, 2, Part(file, 2), cutAfter: 4 * 1024 * 1024);

            // Node A goes away while it is receiving part 2 (half of it sent, its gate held, half a range written on the
            // share): the client asks the state on node B and sends part 2 there; nothing only node A could free stops it.
            Task writing = storeOfA!.NextWrite();
            Task<HttpResponseMessage> onDyingNode = await SendHalfAsync(a.Address, token, id, 2, Part(file, 2), writing);
            if (orderly)
            {
                // A short drain (1 s), then the web server waits for the part in flight up to the shutdown time
                // (drain + 15 s) and cuts it. The stop must return, without an exception, within that time.
                TimeSpan shutdown = a.App.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
                Assert.Equal(TimeSpan.FromSeconds(1 + YankiHostFactory.ShutdownTimeoutHeadroomSeconds), shutdown);
                HostExitMonitor exit = a.App.Services.GetRequiredService<HostExitMonitor>(); // resolved before the stop, as serve does
                var watch = Stopwatch.StartNew();
                Exception? thrown = await Record.ExceptionAsync(() => a.StopAsync().WaitAsync(shutdown + TimeSpan.FromSeconds(10)));
                watch.Stop();
                Assert.Null(thrown);
                Assert.True(watch.Elapsed < shutdown + TimeSpan.FromSeconds(5), $"the stop took {watch.Elapsed}");
                // The stop ran to the end of its time (the part held it), so the stop methods after the web server got the
                // cancelled token: that is the path this variant is for. A stop that ends early tests nothing here.
                Assert.True(watch.Elapsed >= shutdown - TimeSpan.FromSeconds(1), $"the stop took only {watch.Elapsed}");
                Assert.Equal(ExitCode.Success, exit.ExitCode); // serve returns this: a requested stop ends with 0
            }

            await a.CrashAsync();
            a = null;
            await Assert.ThrowsAnyAsync<Exception>(() => onDyingNode.WaitAsync(TimeSpan.FromSeconds(60)));
            Assert.Equal(new[] { 1 }, ReceivedParts(await GetAsync(onB, id)));
            Assert.Equal(204, (await PutPartAsync(onB, id, 2, Part(file, 2))).Status);
            Assert.Equal(new[] { 1, 2 }, ReceivedParts(await GetAsync(onB, id)));
            int recorded = writes.Count;

            // Node A is back: it reports what node B received, and takes the part still missing.
            a = await UploadNode.StartAsync(fixture.ConnectionString, share, "two-a-" + suffix, "api", LoggedShare(writes));
            using HttpClient onA = a.Http(token);
            Assert.Equal(new[] { 1, 2 }, ReceivedParts(await GetAsync(onA, id)));

            // A recorded part is not accepted twice across the node change: part 1 (recorded on A) sent again to B and
            // part 2 (recorded on B) sent again to A are answered without a write.
            Assert.Equal(204, (await PutPartAsync(onB, id, 1, Part(file, 1))).Status);
            Assert.Equal(204, (await PutPartAsync(onA, id, 2, Part(file, 2))).Status);
            Assert.Equal(204, (await PutPartAsync(onA, id, 3, Part(file, 3))).Status);
            WriteLog.Write[] after = writes.Since(recorded);
            Assert.DoesNotContain(after, w => w.Offset < 2L * P);
            Assert.Contains(after, w => w.Offset >= 2L * P);

            // The complete lands on node B; its repeat on node A answers the same attachment.
            Answer completed = await CompleteAsync(onB, id);
            Assert.Equal(200, completed.Status);
            Answer repeated = await CompleteAsync(onA, id);
            Assert.Equal(completed.Body, repeated.Body);

            Assert.Equal(SHA256.HashData(file), SHA256.HashData(await File.ReadAllBytesAsync(PathOf(share, BlobKeys.Final(id)))));
            Assert.False(File.Exists(PathOf(share, BlobKeys.Temporary(id))));
        }
        finally
        {
            if (a is not null)
            {
                await a.DisposeAsync();
            }

            if (b is not null)
            {
                await b.DisposeAsync();
            }

            try
            {
                Directory.Delete(share, recursive: true);
            }
            catch (IOException)
            {
                // Best effort, under temp.
            }
        }
    }

    /// <summary>
    /// Sends <paramref name="cutAfter"/> bytes of a part over a connection of its own, then drops the connection (the
    /// client cancels: the socket is closed under the request).
    /// </summary>
    private static async Task SendCutAsync(Uri address, string token, Guid id, int part, ReadOnlyMemory<byte> bytes, int cutAfter)
    {
        using var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.Zero };
        using var http = new HttpClient(handler) { BaseAddress = address };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var cut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/uploads/{id:D}/parts/{part}", UriKind.Relative))
        {
            Content = new CutContent(bytes, cutAfter, cut),
            Version = HttpVersion.Version11,
        };
        request.Headers.TryAddWithoutValidation("Content-Digest", Digest(bytes.Span));
        using var cancel = new CancellationTokenSource();
        Task<HttpResponseMessage> sending = http.SendAsync(request, cancel.Token);
        await cut.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(200);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
    }

    /// <summary>
    /// Sends half of a part over a connection of its own and keeps the request open (the client is still there; the node
    /// is about to go). Returns the request in flight.
    /// </summary>
    private static async Task<Task<HttpResponseMessage>> SendHalfAsync(
        Uri address, string token, Guid id, int part, ReadOnlyMemory<byte> bytes, Task nodeWrote)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.Zero };
        var http = new HttpClient(handler) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(120) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        int half = bytes.Length / 2;
        var cut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/uploads/{id:D}/parts/{part}", UriKind.Relative))
        {
            Content = new CutContent(bytes, half, cut),
            Version = HttpVersion.Version11,
        };
        request.Headers.TryAddWithoutValidation("Content-Digest", Digest(bytes.Span));
        Task<HttpResponseMessage> sending = SendAndDisposeAsync(http, request);
        await cut.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await nodeWrote.WaitAsync(TimeSpan.FromSeconds(30)); // the node holds the part's gate and has written to the share
        return sending;

        static async Task<HttpResponseMessage> SendAndDisposeAsync(HttpClient http, HttpRequestMessage request)
        {
            using (http)
            using (request)
            {
                return await http.SendAsync(request, CancellationToken.None);
            }
        }
    }

    /// <summary>Registers a node's share wrapped so that its writes to the temporary object go to <paramref name="writes"/>.</summary>
    private static Action<IServiceCollection> LoggedShare(WriteLog writes) =>
        services => services.AddSingleton<IBlobStore>(sp =>
            new WriteSignalStore(ActivatorUtilities.CreateInstance<ShareBlobStore>(sp), writes));

    /// <summary>The writes of every node to an upload's temporary object, in the order they completed.</summary>
    private sealed class WriteLog
    {
        private readonly List<Write> _writes = [];

        public int Count
        {
            get
            {
                lock (_writes)
                {
                    return _writes.Count;
                }
            }
        }

        public void Add(long offset, int length)
        {
            lock (_writes)
            {
                _writes.Add(new Write(offset, length));
            }
        }

        public Write[] Since(int index)
        {
            lock (_writes)
            {
                return _writes.Skip(index).ToArray();
            }
        }

        public readonly record struct Write(long Offset, int Length);
    }

    /// <summary>
    /// The node's share: a local folder whose writes to an upload's temporary object are logged and complete
    /// <see cref="NextWrite"/>.
    /// </summary>
    private sealed class WriteSignalStore(IBlobStore inner, WriteLog log) : IBlobStore
    {
        private TaskCompletionSource _write = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsConfigured => inner.IsConfigured;

        public WriteLog Log => log;

        /// <summary>A task that completes at the next write to an upload's temporary object from now on.</summary>
        public Task NextWrite()
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _write, next);
            return next.Task;
        }

        public Task CreateTemporaryAsync(string key, CancellationToken cancellationToken) => inner.CreateTemporaryAsync(key, cancellationToken);

        public async Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken) =>
            key.StartsWith(BlobKeys.TemporaryPrefix, StringComparison.Ordinal)
                ? new Writer(this, await inner.OpenWriterAsync(key, cancellationToken))
                : await inner.OpenWriterAsync(key, cancellationToken);

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);

        public Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken) => inner.GetInfoAsync(key, cancellationToken);

        public Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken) =>
            inner.MoveAsync(sourceKey, destinationKey, cancellationToken);

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);

        public IAsyncEnumerable<BlobInfo> ListAsync(string prefix, CancellationToken cancellationToken) => inner.ListAsync(prefix, cancellationToken);

        private sealed class Writer(WriteSignalStore store, IBlobWriter inner) : IBlobWriter
        {
            public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            {
                await inner.WriteAsync(offset, data, cancellationToken);
                store.Log.Add(offset, data.Length);
                Volatile.Read(ref store._write).TrySetResult();
            }

            public ValueTask FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class CutContent(ReadOnlyMemory<byte> bytes, int cutAfter, TaskCompletionSource cut) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(bytes[..cutAfter], cancellationToken);
            await stream.FlushAsync(cancellationToken);
            cut.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }
}
