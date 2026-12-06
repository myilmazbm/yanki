using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Uploads;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Diagnostics.Metrics;
using Yanki.Server.Endpoints.Files;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Files.Uploads;

/// <summary>
/// The stall rule of a part's body on a real node and real connections (docs/protocol.md "Durgun parça",
/// <see cref="FileContract.PartStallTimeout"/>): the upload path runs on a clock the test moves, the share is a local
/// folder behind a store that tells (and, when asked, holds) the node's writes. The rule's own timing (a trickling line,
/// the confirmation) is pinned by PartBodyWatchTests.
/// </summary>
public sealed class UploadStallTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const int Size = 3 * 1024 * 1024;

    [RequiresSqlServerFact]
    public async Task A_part_whose_client_went_silent_is_ended_and_its_resend_waiting_at_the_gate_is_recorded_once()
    {
        await using var setup = await Setup.StartAsync(fixture);
        byte[] file = Content(Size, seed: 41);
        Guid id = await OpenFileAsync(setup.Alice, setup.Conversation, file.Length);
        using var stalls = new StallCount();

        // The node's minute writer reads the same counter through the catalog's series (closing audit, line 2c G2).
        using var minute = new MinuteMetricsCollector([.. MinuteSeriesCatalog.All.Where(static s => s.Name == "files.upload_stalled_parts")]);
        minute.Start();

        // A client sends half of the part and then nothing, without a reset (its network went away silently).
        using var silent = new TcpClient();
        await silent.ConnectAsync(setup.Node.Address.Host, setup.Node.Address.Port);
        NetworkStream wire = silent.GetStream();
        string head =
            $"PUT /api/v1/uploads/{id:D}/parts/1 HTTP/1.1\r\nHost: {setup.Node.Address.Authority}\r\nAuthorization: Bearer {setup.AliceToken}\r\n" +
            $"Content-Type: application/octet-stream\r\nContent-Digest: {Digest(file)}\r\nContent-Length: {file.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n";
        await wire.WriteAsync(Encoding.ASCII.GetBytes(head));
        await wire.WriteAsync(file.AsMemory(0, Size / 2));
        await setup.Store.FirstWrite.WaitAsync(TimeSpan.FromSeconds(30));

        // The client's resend on a new connection waits for the part's gate, which the silent request holds.
        Task<Answer> resend = PutPartAsync(setup.Alice, id, 1, file);
        await Task.Delay(500);
        if (resend.IsCompleted)
        {
            Answer early = await resend;
            Assert.Fail($"the resend was answered while the silent request held the gate: {early.Status} {early.Body}");
        }

        // The clock passes the limit (with its confirmation): the silent request is ended and answered nothing. Advanced
        // in steps, because the node may still be writing the first block when a step comes (that time does not count).
        silent.ReceiveTimeout = 2_000;
        bool ended = false;
        for (int step = 0; step < 10 && !ended; step++)
        {
            setup.Clock.Advance(FileContract.PartStallTimeout + PartBodyWatch.Confirmation);
            ended = await EndedWithoutAnswerAsync(wire);
        }

        Assert.True(ended, "the silent part request was not ended");
        Assert.True(stalls.Value >= 1);
        Core.Operations.MetricRow row = Assert.Single(minute.Rotate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "stall-node"));
        Assert.Equal("files.upload_stalled_parts", row.Name);
        Assert.True(row.Sum >= 1, $"files.upload_stalled_parts sum {row.Sum}");

        // The gate is free: the resend is stored and recorded once, and the file completes whole.
        Assert.Equal(204, (await resend.WaitAsync(TimeSpan.FromSeconds(60))).Status);
        Assert.Equal(new[] { 1 }, ReceivedParts(await GetAsync(setup.Alice, id)));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM upload_parts WHERE session_id = @id",
            CancellationToken.None,
            new SqlParameter("@id", System.Data.SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) }));
        Assert.Equal(200, (await CompleteAsync(setup.Alice, id)).Status);
        Assert.Equal(SHA256.HashData(file), SHA256.HashData(await File.ReadAllBytesAsync(PathOf(setup.Share, BlobKeys.Final(id)))));
    }

    [RequiresSqlServerFact]
    public async Task Over_http2_a_silent_part_resets_only_its_stream_and_the_connection_goes_on()
    {
        // docs/protocol.md "Durgun parça": on HTTP/2 the node ends a stalled part by resetting its stream only. Two part
        // requests on one HTTP/2 connection (TLS, as clients reach a node), one silent: the sibling is answered, the silent one is reset,
        // and the same connection carries the resend.
        using X509Certificate2 certificate = CreateTlsCertificate();
        await using var setup = await Setup.StartAsync(fixture, certificate);
        byte[] silentFile = Content(Size, seed: 43);
        byte[] siblingFile = Content(Size, seed: 44);
        Guid silentId = await OpenFileAsync(setup.Alice, setup.Conversation, silentFile.Length);
        Guid siblingId = await OpenFileAsync(setup.Alice, setup.Conversation, siblingFile.Length);
        using var stalls = new StallCount();

        int connections = 0;
        string thumbprint = certificate.Thumbprint;
        using var sockets = new SocketsHttpHandler
        {
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, presented, _, _) =>
                    presented is not null && string.Equals(presented.GetCertHashString(), thumbprint, StringComparison.OrdinalIgnoreCase),
            },
            ConnectCallback = async (context, cancellationToken) =>
            {
                Interlocked.Increment(ref connections);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        using var h2 = new HttpClient(new Http2Only(sockets))
        {
            BaseAddress = setup.TlsAddress,
            Timeout = TimeSpan.FromSeconds(120),
        };
        h2.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", setup.AliceToken);

        var sentHalf = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var silentRequest = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/uploads/{silentId:D}/parts/1", UriKind.Relative))
        {
            Content = new HalfThenSilentContent(silentFile, sentHalf),
        };
        silentRequest.Headers.TryAddWithoutValidation("Content-Digest", Digest(silentFile));
        Task<HttpResponseMessage> silent = h2.SendAsync(silentRequest, CancellationToken.None);
        await Task.WhenAny(sentHalf.Task, silent, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.True(sentHalf.Task.IsCompleted, $"half of the part was not sent: {(silent.IsFaulted ? silent.Exception!.GetBaseException().ToString() : silent.Status.ToString())}");
        await setup.Store.FirstWrite.WaitAsync(TimeSpan.FromSeconds(30));

        // The sibling, on the same connection, while the silent stream is open.
        Assert.Equal(204, (await PutPartAsync(h2, siblingId, 1, siblingFile)).Status);
        Assert.False(silent.IsCompleted);

        for (int step = 0; step < 10 && !silent.IsCompleted; step++)
        {
            setup.Clock.Advance(FileContract.PartStallTimeout + PartBodyWatch.Confirmation);
            await Task.WhenAny(silent, Task.Delay(TimeSpan.FromSeconds(2)));
        }

        Assert.True(silent.IsCompleted, $"the silent part's stream was not ended (stalls counted: {stalls.Value})");
        Exception reset = await Assert.ThrowsAnyAsync<Exception>(() => silent);
        Assert.True(
            reset is HttpRequestException { InnerException: HttpProtocolException } or HttpProtocolException or OperationCanceledException, // the RST_STREAM, seen while the body is still being sent or after
            $"the silent stream ended with {reset.GetType().Name} ({reset.InnerException?.GetType().Name}): {reset.Message}");
        Assert.True(stalls.Value >= 1);

        // The connection is still there: the resend of the silent part goes on it and is stored.
        Assert.Equal(204, (await PutPartAsync(h2, silentId, 1, silentFile)).Status);
        Assert.Equal(1, Volatile.Read(ref connections));
        Assert.Equal(new[] { 1 }, ReceivedParts(await GetAsync(setup.Alice, silentId)));
        Assert.Equal(new[] { 1 }, ReceivedParts(await GetAsync(setup.Alice, siblingId)));
    }

    [RequiresSqlServerFact]
    public async Task A_node_writing_to_a_slow_share_for_longer_than_the_limit_does_not_cut_its_client()
    {
        await using var setup = await Setup.StartAsync(fixture);
        byte[] file = Content(Size, seed: 42);
        Guid id = await OpenFileAsync(setup.Alice, setup.Conversation, file.Length);
        using var stalls = new StallCount();

        // The share takes four limits for the first block; the client has sent everything meanwhile.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setup.Store.Hold = hold.Task;
        Task<Answer> put = PutPartAsync(setup.Alice, id, 1, file);
        await setup.Store.FirstWrite.WaitAsync(TimeSpan.FromSeconds(30));
        for (int step = 0; step < 4; step++)
        {
            setup.Clock.Advance(FileContract.PartStallTimeout + PartBodyWatch.Confirmation);
            await Task.Delay(50);
        }

        setup.Store.Hold = null;
        hold.SetResult();
        Assert.Equal(204, (await put.WaitAsync(TimeSpan.FromSeconds(60))).Status);
        Assert.Equal(0, stalls.Value);
    }

    /// <summary>True when the server closed or reset the connection without writing a byte of an answer.</summary>
    private static async Task<bool> EndedWithoutAnswerAsync(NetworkStream wire)
    {
        byte[] buffer = new byte[256];
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            int read = await wire.ReadAsync(buffer, wait.Token);
            Assert.True(read == 0, "the silent request got an answer: " + Encoding.ASCII.GetString(buffer, 0, read));
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>A throw-away TLS certificate for 127.0.0.1; nothing is written to a certificate store.</summary>
    private static X509Certificate2 CreateTlsCertificate()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 ephemeral = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));

        // SChannel cannot use an ephemeral key for a server credential; a PKCS#12 round trip gives it one.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), password: null);
    }

    /// <summary>Sends every request as HTTP/2 and nothing else.</summary>
    private sealed class Http2Only(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Version = System.Net.HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Half of the bytes, then nothing until the request is ended (a client whose network went silent).</summary>
    private sealed class HalfThenSilentContent(byte[] bytes, TaskCompletionSource sentHalf) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length / 2), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            sentHalf.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    /// <summary>Counts <see cref="YankiInstruments.Files.StalledParts"/> from its creation.</summary>
    private sealed class StallCount : IDisposable
    {
        private readonly MeterListener _listener = new();
        private long _value;

        public StallCount()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == YankiInstruments.Meters.Files && instrument.Name == YankiInstruments.Files.StalledParts)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _value, value));
            _listener.Start();
        }

        public long Value => Interlocked.Read(ref _value);

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>
    /// The share as the node sees it: a local folder whose writes to an upload's temporary object say when the first one
    /// came, and wait while held (the share probe's writes pass untouched).
    /// </summary>
    private sealed class WatchedBlobStore(IBlobStore inner) : IBlobStore
    {
        private readonly TaskCompletionSource _firstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstWrite => _firstWrite.Task;

        public Task? Hold { get; set; }

        public bool IsConfigured => inner.IsConfigured;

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

        private sealed class Writer(WatchedBlobStore store, IBlobWriter inner) : IBlobWriter
        {
            public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            {
                store._firstWrite.TrySetResult();
                if (store.Hold is { } hold)
                {
                    await hold.WaitAsync(cancellationToken);
                }

                await inner.WriteAsync(offset, data, cancellationToken);
            }

            public ValueTask FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    /// <summary>A node whose upload path runs on <see cref="Clock"/> and writes through <see cref="Store"/>; two users and a group.</summary>
    private sealed class Setup : IAsyncDisposable
    {
        private UploadNode? _node;

        public string Share { get; } = Path.Combine(Path.GetTempPath(), "yanki-tests", "share-" + Guid.NewGuid().ToString("N"));

        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

        public WatchedBlobStore Store { get; private set; } = null!;

        public UploadNode Node => _node!;

        public HttpClient Alice { get; private set; } = null!;

        public string AliceToken { get; private set; } = string.Empty;

        public Guid Conversation { get; private set; }

        /// <summary>The node's HTTPS listener (HTTP/1.1 and HTTP/2, ALPN), when it was started with a certificate.</summary>
        public Uri? TlsAddress { get; private set; }

        public static async Task<Setup> StartAsync(YankiDatabaseFixture fixture, X509Certificate2? tls = null)
        {
            var setup = new Setup();
            Directory.CreateDirectory(setup.Share);
            try
            {
                setup._node = await UploadNode.StartAsync(
                    fixture.ConnectionString,
                    setup.Share,
                    "stall-" + Guid.NewGuid().ToString("N")[..8],
                    "api",
                    services =>
                    {
                        // The modules register both with TryAdd, so these are kept. Only the upload path gets the clock.
                        services.AddSingleton<IBlobStore>(sp =>
                            setup.Store = new WatchedBlobStore(ActivatorUtilities.CreateInstance<ShareBlobStore>(sp)));
                        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<UploadEndpointServices>(sp, (TimeProvider)setup.Clock));
                        if (tls is not null)
                        {
                            // HTTP/2 needs TLS (ALPN): on plain http the host's Http1AndHttp2 answers HTTP_1_1_REQUIRED.
                            // Both listeners in code (one bound in code replaces the urls), on loopback, with the
                            // host's protocols; the certificate is a throw-away one, in no store.
                            services.Configure<KestrelServerOptions>(kestrel =>
                            {
                                kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1AndHttp2);
                                kestrel.Listen(IPAddress.Loopback, 0, listen =>
                                {
                                    listen.Protocols = HttpProtocols.Http1AndHttp2;
                                    listen.UseHttps(tls);
                                });
                            });
                        }
                    });
                if (tls is not null)
                {
                    setup.TlsAddress = new Uri(setup._node.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                        .Single(static a => a.StartsWith("https://", StringComparison.Ordinal)));
                }

                _ = setup._node.App.Services.GetRequiredService<IBlobStore>();
                Guid[] ids = await fixture.CreateUsersAsync(2, "stall-" + Guid.NewGuid().ToString("N")[..6] + "-", CancellationToken.None);
                setup.AliceToken = await setup._node.IssueTokenAsync(ids[0]);
                setup.Alice = setup._node.Http(setup.AliceToken);
                setup.Conversation = await CreateGroupAsync(setup.Alice, ids[1]);
                return setup;
            }
            catch
            {
                await setup.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Alice?.Dispose();
            if (_node is not null)
            {
                await _node.DisposeAsync();
            }

            try
            {
                if (Directory.Exists(Share))
                {
                    Directory.Delete(Share, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort, under temp.
            }
        }
    }
}
