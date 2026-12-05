using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yanki.Core.Files;
using Yanki.IntegrationTests.Data;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Files.Uploads;

/// <summary>
/// M4 exit criterion 2, the node change (docs/m4-plan.md §1.3): two nodes share SQL and the share; the parts of one
/// upload alternate between them, one part is cut by the network in the middle, one node is restarted in the middle,
/// and the complete lands on the other. Nothing finished is sent again (bytes sent ≤ file + two parts) and the stored
/// file's SHA-256 is the source's.
/// </summary>
public sealed class UploadTwoNodeTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const int P = FileContract.PartBytes;

    [RequiresSqlServerFact]
    public async Task An_upload_survives_a_cut_part_and_a_node_restart_and_completes_on_the_other_node()
    {
        string share = Path.Combine(Path.GetTempPath(), "yanki-tests", "share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(share);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        UploadNode? a = null;
        UploadNode? b = null;
        try
        {
            a = await UploadNode.StartAsync(fixture.ConnectionString, share, "two-a-" + suffix);
            b = await UploadNode.StartAsync(fixture.ConnectionString, share, "two-b-" + suffix);
            Guid[] users = await fixture.CreateUsersAsync(2, "two-" + suffix + "-", CancellationToken.None);
            string token = await a.IssueTokenAsync(users[0]);
            using HttpClient ownerOnA = a.Http(token);
            using HttpClient onB = b.Http(token);
            Guid conversation = await CreateGroupAsync(ownerOnA, users[1]);

            byte[] file = Content((2 * P) + (3 * 1024 * 1024), seed: 10);
            long sent = 0;
            Guid id = await OpenFileAsync(ownerOnA, conversation, file.Length, "kayit.mp4", "video/mp4");

            // Part 1 on node A.
            Assert.Equal(204, (await PutPartAsync(ownerOnA, id, 1, Part(file, 1))).Status);
            sent += P;

            // Part 2 on node B, cut by the network half way: nothing of it is recorded.
            sent += await SendCutAsync(b.Address, token, id, 2, Part(file, 2), cutAfter: 4 * 1024 * 1024);

            // Node A restarts; the client asks the state (here, on the restarted node) and sends only what is missing.
            await a.DisposeAsync();
            a = await UploadNode.StartAsync(fixture.ConnectionString, share, "two-a-" + suffix);
            using HttpClient onA = a.Http(token);
            Answer state = await GetAsync(onA, id);
            Assert.Equal(new[] { 1 }, ReceivedParts(state));
            Assert.Equal(204, (await PutPartAsync(onA, id, 2, Part(file, 2))).Status);
            sent += P;
            Assert.Equal(204, (await PutPartAsync(onB, id, 3, Part(file, 3))).Status);
            sent += Part(file, 3).Length;

            // The complete lands on node B; its repeat on node A answers the same attachment.
            Answer completed = await CompleteAsync(onB, id);
            Assert.Equal(200, completed.Status);
            Answer repeated = await CompleteAsync(onA, id);
            Assert.Equal(completed.Body, repeated.Body);

            Assert.InRange(sent, file.Length, file.Length + (2L * P));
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
    /// client cancels: the socket is closed under the request). Returns the bytes sent.
    /// </summary>
    private static async Task<long> SendCutAsync(Uri address, string token, Guid id, int part, ReadOnlyMemory<byte> bytes, int cutAfter)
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
        return cutAfter;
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
