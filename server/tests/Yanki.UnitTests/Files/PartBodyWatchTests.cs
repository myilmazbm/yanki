using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Files;
using Yanki.Files.Uploads;

namespace Yanki.UnitTests.Files;

/// <summary>
/// The stall rule of a part's body (docs/protocol.md "Durgun parça"): the clock runs only while a read waits for the
/// client, each byte starts it again, and the cut needs the same read still waiting a moment after the limit. The real
/// connection, the gate and the record are shown by the upload's integration tests (UploadStallTests).
/// </summary>
public sealed class PartBodyWatchTests
{
    private static readonly TimeSpan Limit = FileContract.PartStallTimeout;

    [Fact]
    public async Task A_line_that_trickles_for_much_longer_than_the_limit_is_not_cut()
    {
        var time = new FakeTimeProvider();
        var body = new HandFedStream();
        using var watch = new PartBodyWatch(time, Limit, CancellationToken.None);
        byte[] buffer = new byte[16];

        // Twenty reads, each waiting two thirds of the limit for its few bytes: over thirteen limits in all.
        for (int i = 0; i < 20; i++)
        {
            ValueTask<int> read = watch.ReadAsync(body, buffer);
            time.Advance(Limit * 2 / 3);
            body.Feed(3);
            Assert.Equal(3, await read);
        }

        Assert.False(watch.Stalled);
    }

    [Fact]
    public async Task Time_between_reads_does_not_count_so_a_node_busy_writing_never_cuts_its_client()
    {
        var time = new FakeTimeProvider();
        var body = new HandFedStream();
        using var watch = new PartBodyWatch(time, Limit, CancellationToken.None);
        byte[] buffer = new byte[16];

        body.Feed(5);
        Assert.Equal(5, await watch.ReadAsync(body, buffer));

        // The node writes to a slow share (or hashes) for four limits: no read is pending.
        time.Advance(Limit * 4);
        time.Advance(PartBodyWatch.Confirmation);
        Assert.False(watch.Stalled);

        // The next read waits a little less than the limit: still alive.
        ValueTask<int> next = watch.ReadAsync(body, buffer);
        time.Advance(Limit - TimeSpan.FromSeconds(1));
        body.Feed(5);
        Assert.Equal(5, await next);
        Assert.False(watch.Stalled);
    }

    [Fact]
    public async Task A_silent_read_is_cut_after_the_limit_and_its_confirmation_and_not_before()
    {
        var time = new FakeTimeProvider();
        var body = new HandFedStream();
        using var watch = new PartBodyWatch(time, Limit, CancellationToken.None);
        byte[] buffer = new byte[16];

        // Bytes that arrive while the limit is being confirmed (a process paused past the limit) keep the read alive.
        ValueTask<int> paused = watch.ReadAsync(body, buffer);
        time.Advance(Limit);
        Assert.False(watch.Stalled);
        body.Feed(1);
        Assert.Equal(1, await paused);
        time.Advance(PartBodyWatch.Confirmation);
        Assert.False(watch.Stalled);

        // A read that stays silent: alive just before the limit and at it, cut once the confirmation passed.
        ValueTask<int> silent = watch.ReadAsync(body, buffer);
        time.Advance(Limit - TimeSpan.FromSeconds(1));
        Assert.False(watch.Stalled);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(watch.Stalled);
        time.Advance(PartBodyWatch.Confirmation);
        Assert.True(watch.Stalled);
        await Assert.ThrowsAsync<UploadPartStalledException>(async () => await silent);
        await Assert.ThrowsAsync<UploadPartStalledException>(async () => await watch.ReadAsync(body, buffer));
    }

    [Fact]
    public async Task The_requests_own_abort_stays_a_cancellation()
    {
        var time = new FakeTimeProvider();
        var body = new HandFedStream();
        using var aborted = new CancellationTokenSource();
        using var watch = new PartBodyWatch(time, Limit, aborted.Token);

        ValueTask<int> read = watch.ReadAsync(body, new byte[16]);
        await aborted.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);
        Assert.False(watch.Stalled);
    }

    /// <summary>A body whose reads wait until the test feeds bytes; a read honours its token.</summary>
    private sealed class HandFedStream : Stream
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource<int>? _pending;
        private int _fed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        /// <summary>Makes <paramref name="count"/> bytes available (completing a pending read).</summary>
        public void Feed(int count)
        {
            TaskCompletionSource<int>? pending;
            lock (_lock)
            {
                pending = _pending;
                _pending = null;
                if (pending is null)
                {
                    _fed += count;
                    return;
                }
            }

            pending.TrySetResult(count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<int> pending;
            lock (_lock)
            {
                if (_fed > 0)
                {
                    int ready = Math.Min(_fed, buffer.Length);
                    _fed -= ready;
                    return ready;
                }

                pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending = pending;
            }

            using (cancellationToken.Register(static state => ((TaskCompletionSource<int>)state!).TrySetCanceled(), pending))
            {
                return await pending.Task.ConfigureAwait(false);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
