using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Files;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Sweeping;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Files.Uploads;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// m4-share-outage-polish, the lead's decision 3: a cancel while the share cannot be reached answers <c>204</c> and marks
/// the session cancelled, and its temporary object stays on the share (laboratory record docs/m4-measurements.md §15.7, 5).
/// The sweeper now removes it at its first run with the share reachable (docs/operations.md 13.6, "iptal bitiremediyse bir
/// sonraki turda"), not at the session's expiry. Through a real node (the cancel), real SQL and a local folder as the share
/// (the outage: its root is moved away).
/// </summary>
public sealed class CancelledUploadSweepTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly string _share = Path.Combine(Path.GetTempPath(), "yanki-tests", "cancel-sweep-" + Guid.NewGuid().ToString("N"));

    private string Away => _share + "-away";

    public void Dispose()
    {
        foreach (string folder in new[] { _share, Away })
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort, under temp.
            }
        }
    }

    [RequiresSqlServerFact]
    public async Task A_cancel_during_an_outage_leaves_its_object_to_the_first_sweep_with_the_share_and_an_open_upload_is_untouched()
    {
        Directory.CreateDirectory(_share);
        await using UploadNode node = await UploadNode.StartAsync(fixture.ConnectionString, _share, "cancel-" + Guid.NewGuid().ToString("N")[..8]);
        Guid[] users = await fixture.CreateUsersAsync(2, "cs-" + Guid.NewGuid().ToString("N")[..6] + "-", CancellationToken.None);
        using HttpClient alice = node.Http(await node.IssueTokenAsync(users[0]));
        Guid conversation = await CreateGroupAsync(alice, users[1]);

        // Two uploads with a recorded part each: one is cancelled during the outage, the other stays open.
        byte[] bytes = Content(1000, seed: 3);
        Guid cancelled = await OpenFileAsync(alice, conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, cancelled, 1, bytes)).Status);
        Guid open = await OpenFileAsync(alice, conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, open, 1, bytes)).Status);

        // The outage: the share's root goes away and the node knows it.
        await MoveAsync(_share, Away);
        IFileShareStatus nodeStatus = node.App.Services.GetRequiredService<IFileShareStatus>();
        nodeStatus.ReportUnavailable();

        // The cancel answers 204 and the upload is gone for the client; the session is marked, its object stays.
        Assert.Equal(204, (await CancelAsync(alice, cancelled)).Status);
        Assert.Equal(404, (await GetAsync(alice, cancelled)).Status);
        Assert.Equal(2, await StateAsync(cancelled));
        Assert.True(File.Exists(PathOf(Away, BlobKeys.Temporary(cancelled))));

        // A sweep while the share is still away, by a worker that has not learnt of the outage yet (its status still says
        // available): its delete finds the share gone, the pass stops, nothing is lost from SQL.
        var outage = new CountingStore(new ShareBlobStore(_share, new FileShareStatus()));
        FileSweepPassReport stopped = await Sweeper(outage, new FileShareStatus()).RunPassAsync(FileSweepPass.Sessions, CancellationToken.None);
        Assert.Equal(FileSweepOutcome.ShareUnavailable, stopped.Outcome);
        Assert.Equal([BlobKeys.Temporary(cancelled)], outage.Deletes);
        Assert.Equal(2, await StateAsync(cancelled));
        Assert.Equal(1, await PartsAsync(cancelled));

        // The share is back: the next sweep removes the object, then the session and its part, once; the open upload is
        // not touched (its expiry is a day away).
        await MoveAsync(Away, _share);
        var back = new CountingStore(new ShareBlobStore(_share, new FileShareStatus()));
        FileSweeper sweeper = Sweeper(back, new FileShareStatus());
        FileSweepPassReport swept = await sweeper.RunPassAsync(FileSweepPass.Sessions, CancellationToken.None);
        Assert.Equal(FileSweepOutcome.Complete, swept.Outcome);
        Assert.Equal(1, swept.Count(FileSweepResult.Removed));
        Assert.False(File.Exists(PathOf(_share, BlobKeys.Temporary(cancelled))));
        Assert.Equal(-1, await StateAsync(cancelled));
        Assert.Equal(0, await PartsAsync(cancelled));
        Assert.Equal([BlobKeys.Temporary(cancelled), BlobKeys.Final(cancelled)], back.Deletes);

        Assert.Equal(0, await StateAsync(open));
        Assert.Equal(1, await PartsAsync(open));
        Assert.True(File.Exists(PathOf(_share, BlobKeys.Temporary(open))));

        // Nothing left to do: the next run deletes nothing.
        FileSweepPassReport again = await sweeper.RunPassAsync(FileSweepPass.Sessions, CancellationToken.None);
        Assert.Equal(0, again.Count(FileSweepResult.Removed));
        Assert.Equal(2, back.Deletes.Length);
    }

    private FileSweeper Sweeper(IBlobStore store, FileShareStatus status) => new(
        store,
        status,
        new FileSweepStore(fixture.Resolve<SqlConnectionSource>()),
        Options.Create(new FilesOptions { ShareUnc = _share }),
        TimeProvider.System,
        NullLogger<FileSweeper>.Instance);

    /// <summary>The session's state, or -1 when it has no row.</summary>
    private async Task<int> StateAsync(Guid session) =>
        await fixture.ScalarAsync<int>(
            "SELECT ISNULL((SELECT CONVERT(int, state) FROM upload_sessions WHERE id = @id), -1)", CancellationToken.None, IdOf(session));

    private async Task<int> PartsAsync(Guid session) =>
        await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM upload_parts WHERE session_id = @id", CancellationToken.None, IdOf(session));

    private static SqlParameter IdOf(Guid id) => new("@id", System.Data.SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) };

    private static async Task MoveAsync(string from, string to)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                // The node's probe object may be open for a moment.
                await Task.Delay(100);
            }
        }
    }

    /// <summary>A store that keeps the keys of the deletes it was asked for, in order (whatever they answered).</summary>
    private sealed class CountingStore(IBlobStore inner) : IBlobStore
    {
        private readonly ConcurrentQueue<string> _deletes = new();

        public string[] Deletes => [.. _deletes];

        public bool IsConfigured => inner.IsConfigured;

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
        {
            _deletes.Enqueue(key);
            return inner.DeleteAsync(key, cancellationToken);
        }

        public Task CreateTemporaryAsync(string key, CancellationToken cancellationToken) => inner.CreateTemporaryAsync(key, cancellationToken);

        public Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken) => inner.OpenWriterAsync(key, cancellationToken);

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);

        public Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken) => inner.GetInfoAsync(key, cancellationToken);

        public Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken) =>
            inner.MoveAsync(sourceKey, destinationKey, cancellationToken);

        public async IAsyncEnumerable<BlobInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (BlobInfo blob in inner.ListAsync(prefix, cancellationToken))
            {
                yield return blob;
            }
        }
    }
}
