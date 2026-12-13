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

    /// <summary>
    /// The earliest a call may be answered for its limit. Not the limit itself: the runtime's timers count in the
    /// system's ticks and this test in the high-resolution clock, so a limit of 300 ms was once read as 298.99 ms on
    /// the CI runner. An answer that does not wait for the limit at all still fails.
    /// </summary>
    private static readonly TimeSpan NotBefore = Limit - TimeSpan.FromMilliseconds(50);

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
        Assert.InRange(clock.Elapsed, NotBefore, Limit + TimeSpan.FromSeconds(2));
        Assert.Equal(FileShareState.Unavailable, status.State);
        Assert.Equal(ShareProbeStep.Timeout, status.TakeCallOutage()?.FailedStep);

        // A write in flight on a handle opened before the silence fails within the limit too; after it the writer is
        // broken and does not touch the share again; the share is known down, so its close is not awaited.
        clock.Restart();
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(async () => await writer.WriteAsync(0, new byte[4096], ct));
        Assert.InRange(clock.Elapsed, NotBefore, Limit + TimeSpan.FromSeconds(2));
        int entered = silence.Entered;
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(async () => await writer.FlushAsync(ct));
        Assert.Equal(entered, silence.Entered);
        clock.Restart();
        await writer.DisposeAsync();
        Assert.True(clock.Elapsed < Limit, $"the close was awaited for {clock.Elapsed.TotalMilliseconds:0} ms");

        // The close is posted to a worker, which may already have met the silence with it (one call, never awaited here).
        Assert.InRange(silence.Entered, entered, entered + 1);

        // The server answers again: the open completes late on its worker, and the store closes the handle it got.
        silence.End(answer: true);
        await WaitAsync(() => store.OpenHandles == 0 && store.Workers.Busy == 0, ct);
        Assert.InRange(store.Workers.MaxThreads, 1, 4);
        Assert.Equal(0, silence.PoolThreadsBlocked);
    }

    [Fact]
    public async Task A_read_or_write_whose_issuing_call_blocks_holds_a_worker_within_the_limit_never_the_callers_thread()
    {
        // m4-share-writes: the door forced open. A write (and a read) whose issuing call itself blocks, as a write that
        // extends its file does when Windows completes it synchronously, blocks a worker: the caller is answered within the
        // limit and the share is marked; the worker is counted (busy, held) until the call returns; the handle is broken.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        FileShareStatus status = Available();
        using var silence = new SilentShare();
        var store = new ShareBlobStore(_root, status, workers: 2, Limit, TimeProvider.System, logger: null) { Hook = silence };
        string key = BlobKeys.Temporary(Guid.CreateVersion7());
        await store.CreateTemporaryAsync(key, ct);
        IBlobWriter writer = await store.OpenWriterAsync(key, ct);
        await writer.WriteAsync(0, new byte[8192], ct);
        Stream reader = await store.OpenReadAsync(key, ct);

        // Each call starts on a pool thread, as a request's does, and is given its limit plus 2 s: a store that issued on the
        // caller's thread would leave that thread blocked until the silence ends (the test fails, it does not hang).
        silence.Begin(blockIo: true);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => Task.Run(async () => await writer.WriteAsync(8192, new byte[4096], ct), ct)
            .WaitAsync(Limit + TimeSpan.FromSeconds(2), ct));
        Assert.InRange(clock.Elapsed, NotBefore, Limit + TimeSpan.FromSeconds(2));
        Assert.Equal(FileShareState.Unavailable, status.State);
        Assert.Equal(ShareProbeStep.Timeout, status.TakeCallOutage()?.FailedStep);

        clock.Restart();
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => Task.Run(async () => _ = await reader.ReadAsync(new byte[4096], ct), ct)
            .WaitAsync(Limit + TimeSpan.FromSeconds(2), ct));
        Assert.InRange(clock.Elapsed, NotBefore, Limit + TimeSpan.FromSeconds(2));

        // Both issuing calls really blocked, each on a worker of the I/O lane that stays counted until it returns; none on
        // the pool, none on the requests' workers.
        Assert.Equal((2, 0), (silence.IoBlocked, silence.PoolThreadsBlocked));
        Assert.Equal((2, 2), (store.IoLane.Busy, store.IoLane.Held));
        Assert.Equal(0, store.Workers.Busy);

        // Broken: the next write and read answer at once without touching the share.
        int entered = silence.Entered;
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(async () => await writer.WriteAsync(8192, new byte[4096], ct));
        await Assert.ThrowsAsync<BlobStoreUnavailableException>(async () => _ = await reader.ReadAsync(new byte[4096], ct));
        Assert.Equal(entered, silence.Entered);

        // The server answers again: the blocked calls return on their workers, which are free again; the handles close.
        silence.End(answer: true);
        await WaitAsync(() => store.IoLane is { Busy: 0, Held: 0 }, ct);
        await writer.DisposeAsync();
        await reader.DisposeAsync();
        await WaitAsync(() => store.OpenHandles == 0 && store.Workers.Busy == 0, ct);
        Assert.InRange(store.IoLane.MaxThreads, 1, 2);
        Assert.InRange(store.Workers.MaxThreads, 1, 2);
    }

    [Fact]
    public async Task A_read_or_write_on_an_open_handle_never_waits_behind_the_request_workers()
    {
        // m4-share-writes, the lead's D1: issuing a read or a write has a lane of its own. With every request worker held
        // (as by flushes on a busy share) and a request call queued behind them, a write and a read on open handles go
        // through at once; with the I/O lane held too, they find no free worker: unavailable, nothing marked, the handle
        // still usable.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        FileShareStatus status = Available();
        var limit = TimeSpan.FromSeconds(10);
        var store = new ShareBlobStore(_root, status, workers: 1, limit, TimeProvider.System, logger: null);
        string key = BlobKeys.Temporary(Guid.CreateVersion7());
        await store.CreateTemporaryAsync(key, ct);
        IBlobWriter writer = await store.OpenWriterAsync(key, ct);
        await writer.WriteAsync(0, new byte[4096], ct);
        Stream reader = await store.OpenReadAsync(key, ct);

        using var held = new ManualResetEventSlim(false);
        store.Workers.Post(() => held.Wait(ct));
        await WaitAsync(() => store.Workers.Busy == 1, ct);
        Task<BlobInfo?> queued = store.GetInfoAsync(key, ct);

        var clock = Stopwatch.StartNew();
        await writer.WriteAsync(4096, new byte[4096], ct);
        Assert.Equal(4096, await reader.ReadAsync(new byte[4096], ct));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"the write and the read took {clock.Elapsed.TotalMilliseconds:0} ms");
        Assert.False(queued.IsCompleted);

        // The I/O lane held too (a short limit, so the refusal comes soon): no free worker, nothing marked, not broken.
        var refusing = new ShareBlobStore(_root, status, workers: 1, Limit, TimeProvider.System, logger: null);
        IBlobWriter other = await refusing.OpenWriterAsync(key, ct);
        using var ioHeld = new ManualResetEventSlim(false);
        refusing.IoLane.Post(() => ioHeld.Wait(ct));
        await WaitAsync(() => refusing.IoLane.Busy == 1, ct);
        BlobStoreUnavailableException refused = await Assert.ThrowsAsync<BlobStoreUnavailableException>(async () => await other.WriteAsync(0, new byte[16], ct));
        Assert.False(Assert.IsType<ShareCallTimeoutException>(refused.InnerException).Ran);
        Assert.Equal(FileShareState.Available, status.State);
        ioHeld.Set();
        await other.WriteAsync(0, new byte[16], ct);
        await other.DisposeAsync();

        held.Set();
        Assert.NotNull(await queued);
        await writer.DisposeAsync();
        await reader.DisposeAsync();
        await WaitAsync(() => store.OpenHandles == 0 && refusing.OpenHandles == 0, ct);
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
        Assert.InRange(clock.Elapsed, NotBefore, Limit + TimeSpan.FromSeconds(2));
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

    [Fact]
    public async Task The_share_check_runs_on_its_own_lane_and_never_waits_behind_request_calls()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        FileShareStatus status = Available();
        var limit = TimeSpan.FromSeconds(10);
        var store = new ShareBlobStore(_root, status, workers: 2, limit, TimeProvider.System, logger: null);

        // Every request worker is held and a request call queues behind them (it may wait up to the limit); the share
        // itself answers.
        using var held = new ManualResetEventSlim(false);
        store.Workers.Post(() => held.Wait(ct));
        store.Workers.Post(() => held.Wait(ct));
        await WaitAsync(() => store.Workers.Busy == 2, ct);
        Task<BlobInfo?> queued = store.GetInfoAsync(BlobKeys.Temporary(Guid.CreateVersion7()), ct);

        FileShareProbeResult check = await FileShareProbe.RunAsync(store, ct);
        Assert.True(check.Available, check.Error);
        Assert.True(check.Elapsed < TimeSpan.FromSeconds(2), $"the check took {check.Elapsed.TotalMilliseconds:0} ms");
        Assert.Equal(1, store.CheckLane.MaxThreads);
        Assert.False(queued.IsCompleted);

        held.Set();
        Assert.Null(await queued);
    }

    [Fact]
    public async Task A_check_whose_worker_is_still_held_by_an_earlier_check_does_not_run_and_reports_so()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        FileShareStatus status = Available();
        using var silence = new SilentShare();
        var store = new ShareBlobStore(_root, status, workers: 2, Limit, TimeProvider.System, logger: null) { Hook = silence };

        // The share goes silent: the check's first call exceeds its limit and stays blocked on the lane's one worker.
        silence.Begin();
        FileShareProbeResult first = await FileShareProbe.RunAsync(store, ct);
        Assert.Equal((false, false, (ShareProbeStep?)ShareProbeStep.Timeout), (first.Available, first.NotRun, first.FailedStep));
        Assert.Equal(FileShareState.Unavailable, status.State);
        int entered = silence.Entered;

        // The next check finds its worker still held: it does not wait, does not touch the share and finds nothing.
        var clock = Stopwatch.StartNew();
        FileShareProbeResult second = await FileShareProbe.RunAsync(store, ct);
        Assert.True(clock.Elapsed < Limit, $"the check waited {clock.Elapsed.TotalMilliseconds:0} ms");
        Assert.Equal((false, true, (ShareProbeStep?)null), (second.Available, second.NotRun, second.FailedStep));
        Assert.Equal(entered, silence.Entered);

        // The blocked call returns: the lane is free and the next check passes.
        silence.End(answer: true);
        await WaitAsync(() => store.CheckLane.Held == 0 && store.CheckLane.Busy == 0, ct);
        FileShareProbeResult third = await FileShareProbe.RunAsync(store, ct);
        Assert.True(third.Available, third.Error);
        Assert.Equal(0, silence.PoolThreadsBlocked);
    }

    [Fact]
    public async Task A_check_whose_own_close_meets_the_silence_times_out_and_the_next_check_does_not_wait()
    {
        // The share is known down (a recovery) and goes silent at the check's close. The check's closes are awaited on its
        // lane, never posted there: the close is held past its limit and counted, the check reports its time-out, and the
        // next check does not wait in the lane's queue behind it. (A posted close kept the lane busy uncounted: every
        // check then waited a full limit and reported "no free worker" as its finding.)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = cts.Token;
        var status = new FileShareStatus();
        status.Record(new FileShareProbeResult(false, ShareProbeStep.Root, null, TimeSpan.Zero, "gone"), DateTimeOffset.UtcNow);
        using var silence = new SilentShare();
        var store = new ShareBlobStore(_root, status, workers: 2, Limit, TimeProvider.System, logger: null) { Hook = new SilentAtFirstClose(silence) };

        var clock = Stopwatch.StartNew();
        FileShareProbeResult first = await FileShareProbe.RunAsync(store, ct);
        Assert.Equal((false, false, (ShareProbeStep?)ShareProbeStep.Timeout), (first.Available, first.NotRun, first.FailedStep));
        Assert.InRange(clock.Elapsed, NotBefore, Limit + TimeSpan.FromSeconds(2));
        Assert.Equal((1, 0), (store.CheckLane.Held, store.CheckLane.Posted));

        clock.Restart();
        FileShareProbeResult second = await FileShareProbe.RunAsync(store, ct);
        Assert.True(clock.Elapsed < Limit, $"the check waited {clock.Elapsed.TotalMilliseconds:0} ms");
        Assert.True(second.NotRun);

        silence.End(answer: true);
        await WaitAsync(() => store.CheckLane is { Held: 0, Posted: 0, Busy: 0 } && store.OpenHandles == 0, ct);
        FileShareProbeResult third = await FileShareProbe.RunAsync(store, ct);
        Assert.True(third.Available, third.Error);
        Assert.Equal(0, silence.PoolThreadsBlocked);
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

    /// <summary>The share goes silent at the first close of a writer (once).</summary>
    private sealed class SilentAtFirstClose(SilentShare silence) : ShareCallHook
    {
        private int _armed = 1;

        public override void Enter(ShareOperation operation, string key)
        {
            if (operation == ShareOperation.CloseWriter && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                silence.Begin();
            }

            silence.Enter(operation, key);
        }

        public override ValueTask EnterIoAsync(ShareOperation operation, string key) => silence.EnterIoAsync(operation, key);
    }
}
