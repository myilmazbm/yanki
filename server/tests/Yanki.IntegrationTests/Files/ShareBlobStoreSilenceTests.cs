using System.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Files;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// m4-share-silence at the store itself (a local folder made silent by <see cref="SilentShare"/>, no SQL): a call over its
/// limit answers at once and marks the share, a write in flight too; what the share returns late is cleaned up (no
/// handle stays open) and does not mark a share a check has found available since.
/// </summary>
public sealed class ShareBlobStoreSilenceTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(300);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "silence-store-" + Guid.NewGuid().ToString("N"));

    public ShareBlobStoreSilenceTests() => Directory.CreateDirectory(_root);

    public void Dispose() => RoleHost.DeleteDataDirectory(_root);

    [Fact]
    public async Task A_call_over_its_limit_answers_at_once_marks_the_share_and_what_opens_late_is_closed()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        FileShareStatus status = Available();
        using var silence = new SilentShare();
        var store = new ShareBlobStore(_root, status, workers: 4, Limit, TimeProvider.System, logger: null) { Hook = silence };
        string key = BlobKeys.Temporary(Guid.CreateVersion7());
        await store.CreateTemporaryAsync(key, ct);
        IBlobWriter writer = await store.OpenWriterAsync(key, ct);

        silence.Begin();
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.OpenReadAsync(key, ct));
        Assert.InRange(clock.Elapsed, Limit, Limit + TimeSpan.FromSeconds(2));
        Assert.Equal(FileShareState.Unavailable, status.State);
        Assert.Equal(ShareProbeStep.Timeout, status.TakeCallOutage()?.FailedStep);

        // A write in flight on a handle opened before the silence fails within the limit too; after it the writer is
        // broken and does not touch the share again; the share is known down, so its close is not awaited.
        clock.Restart();
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(async () => await writer.WriteAsync(0, new byte[4096], ct));
        Assert.InRange(clock.Elapsed, Limit, Limit + TimeSpan.FromSeconds(2));
        int entered = silence.Entered;
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(async () => await writer.FlushAsync(ct));
        clock.Restart();
        await writer.DisposeAsync();
        Assert.True(clock.Elapsed < Limit, $"the close was awaited for {clock.Elapsed.TotalMilliseconds:0} ms");
        Assert.Equal(entered, silence.Entered);

        // The server answers again: the open completes late on its worker, and the store closes the handle it got.
        silence.End(answer: true);
        await WaitAsync(() => store.OpenHandles == 0 && store.Workers.Busy == 0, ct);
        Assert.InRange(store.Workers.MaxThreads, 1, 4);
        Assert.Equal(0, silence.PoolThreadsBlocked);
    }

    [Fact]
    public async Task A_failure_that_arrives_after_its_caller_left_does_not_mark_a_share_found_available_since()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        FileShareStatus status = Available();
        using var silence = new SilentShare();
        var store = new ShareBlobStore(_root, status, workers: 2, Limit, TimeProvider.System, logger: null) { Hook = silence };
        string key = BlobKeys.Temporary(Guid.CreateVersion7());
        await store.CreateTemporaryAsync(key, ct);

        silence.Begin();
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.GetInfoAsync(key, ct));
        Assert.Equal(FileShareState.Unavailable, status.State);

        // A check passes; then the blocked call fails late with a network error, which would mark the share if it counted.
        status.Record(new FileShareProbeResult(true, null, null, TimeSpan.FromMilliseconds(5), null), DateTimeOffset.UtcNow);
        silence.End(answer: false);
        await WaitAsync(() => store.Workers.Busy == 0, ct);
        Assert.Equal(FileShareState.Available, status.State);
        Assert.NotNull(await store.GetInfoAsync(key, ct));
    }

    [Fact]
    public async Task A_call_that_finds_no_free_worker_answers_unavailable_without_marking_the_share_or_touching_it()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        FileShareStatus status = Available();
        using var silence = new SilentShare();
        var store = new ShareBlobStore(_root, status, workers: 1, Limit, TimeProvider.System, logger: null) { Hook = silence };
        string key = BlobKeys.Temporary(Guid.CreateVersion7());
        await store.CreateTemporaryAsync(key, ct);

        // The one worker is held by work that nobody waits for (it has no limit of its own); the share is silent.
        using var held = new ManualResetEventSlim(false);
        store.Workers.Post(() => held.Wait(ct));
        await WaitAsync(() => store.Workers.Busy == 1, ct);
        silence.Begin();

        var clock = Stopwatch.StartNew();
        BlobStoreUnavailableException refused = await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.GetInfoAsync(key, ct));
        Assert.InRange(clock.Elapsed, Limit, Limit + TimeSpan.FromSeconds(2));
        Assert.False(Assert.IsType<ShareCallTimeoutException>(refused.InnerException).Ran);
        Assert.Equal(FileShareState.Available, status.State);
        Assert.Null(status.TakeCallOutage());

        // The worker is free again while the share is still silent: the refused call, still in the queue, never reaches it.
        held.Set();
        await WaitAsync(() => store.Workers.Busy == 0, ct);
        await Task.Delay(200, ct);
        Assert.Equal(0, silence.Entered);
        silence.End(answer: true);
        Assert.NotNull(await store.GetInfoAsync(key, ct));
    }

    private static FileShareStatus Available()
    {
        var status = new FileShareStatus();
        status.Record(new FileShareProbeResult(true, null, null, TimeSpan.FromMilliseconds(5), null), DateTimeOffset.UtcNow);
        return status;
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(20, deadline.Token);
        }
    }
}
