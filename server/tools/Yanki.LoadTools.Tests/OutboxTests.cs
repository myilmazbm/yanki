using System.Collections.Concurrent;
using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The generator's outbox (m3-wave3): a scheduled send on an idle connection is written by its caller before
/// <see cref="Outbox.Post"/> returns (it does not wait for a thread-pool continuation, which is what made the sends of the
/// reconnect wave leave late), and a send that finds the connection busy keeps its place behind what is queued or being
/// written. Neither shows in a short run: only the wave's lag would grow back, or frames would leave out of order.
/// </summary>
public sealed class OutboxTests
{
    [Fact]
    public async Task An_idle_connection_is_written_by_the_caller_and_a_busy_one_keeps_the_order()
    {
        var written = new ConcurrentQueue<(byte Frame, int Thread)>();
        var taken = new ConcurrentQueue<byte>();
        TaskCompletionSource? hold = null;
        using var stop = new CancellationTokenSource();
        var outbox = new Outbox(
            (frame, _) =>
            {
                written.Enqueue((frame.Span[0], Environment.CurrentManagedThreadId));
                return hold is { } pending ? new ValueTask(pending.Task) : ValueTask.CompletedTask;
            },
            item => taken.Enqueue(item.Payload[0]),
            stop.Token);
        Task loop = outbox.RunAsync();
        int caller = Environment.CurrentManagedThreadId;

        // Idle: taken and written on the calling thread before Post returns.
        Assert.True(outbox.Post(new Outgoing([1], 1, StreamKind.Fanout)));
        Assert.Equal((1, caller), Assert.Single(written));
        Assert.Equal(1, outbox.InlineWrites);

        // A write that does not complete at once holds the connection: later sends and frames queue behind it.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hold = held;
        Assert.True(outbox.Post(new Outgoing([2], 2, StreamKind.Chat)));
        hold = null;
        Assert.True(outbox.Post(new Outgoing([3], 3, StreamKind.Fanout)));
        Assert.True(outbox.Enqueue(new Outgoing([4], 0, null)));
        Assert.True(outbox.Post(new Outgoing([5], 5, StreamKind.Fanout)));
        await Task.Delay(50);
        Assert.Equal([1, 2], written.Select(w => w.Frame));
        Assert.Equal(2, outbox.InlineWrites);

        // The held write completes: the queue drains in its order, nothing twice, nothing out of turn.
        held.SetResult();
        await WaitUntilAsync(() => written.Count == 5);
        Assert.Equal([1, 2, 3, 4, 5], written.Select(w => w.Frame));
        Assert.Equal([1, 2, 3, 4, 5], taken.ToArray());

        // Idle again: the next send is the caller's own write once more.
        await WaitUntilAsync(() => outbox.Idle);
        caller = Environment.CurrentManagedThreadId;
        Assert.True(outbox.Post(new Outgoing([6], 6, StreamKind.Fanout)));
        Assert.Equal((6, caller), written.Last());
        Assert.Equal(3, outbox.InlineWrites);

        outbox.Complete();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void An_unexpected_fault_of_an_inline_write_stays_with_its_connection()
    {
        // The inline write runs on the pacer thread: a fault that escaped Post would end that thread and the whole run.
        int calls = 0;
        using var stop = new CancellationTokenSource();
        var outbox = new Outbox(
            (_, _) => ++calls == 1 ? throw new NotSupportedException("test") : ValueTask.CompletedTask,
            _ => { },
            stop.Token);

        Assert.True(outbox.Post(new Outgoing([1], 1, StreamKind.Fanout)));
        Assert.True(outbox.Idle);
        Assert.True(outbox.Post(new Outgoing([2], 2, StreamKind.Fanout)));
        Assert.Equal(2, calls);
        Assert.Equal(2, outbox.InlineWrites);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }
    }
}
