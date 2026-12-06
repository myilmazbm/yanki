using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Uploads;
using Yanki.IntegrationTests.Data;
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

        public static async Task<Setup> StartAsync(YankiDatabaseFixture fixture)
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
                    });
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
