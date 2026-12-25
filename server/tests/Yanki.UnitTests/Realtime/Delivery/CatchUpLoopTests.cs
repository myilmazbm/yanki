using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Data;
using Yanki.Realtime.Contracts;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>The delivery's loops end only with the node's stop (the same rule as <c>LoopSurvivalTests</c>).</summary>
[Collection(DeliveryInstruments.Collection)]
public sealed class CatchUpLoopTests
{
    [Fact]
    public async Task A_read_that_ends_in_a_cancellation_that_is_not_the_stop_is_retried_with_the_back_off()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var kit = new DeliveryTestKit(timeProvider: time);
        kit.Reader.RecentFailures.Enqueue(new OperationCanceledException());
        using var stop = new CancellationTokenSource();
        Task loop = kit.CatchUp.RunAsync(stop.Token);

        kit.CatchUp.Request(Window());
        await DeliveryTestKit.WaitUntilAsync(() => kit.Reader.RecentReads == 1, "the first read");
        await Task.Delay(100);
        Assert.Equal(1, kit.Reader.RecentReads); // it waits

        await AdvanceUntilAsync(time, () => kit.Reader.RecentReads == 2, "the same window read again");
        Assert.False(loop.IsCompleted);
        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_run_that_fails_outside_its_reads_does_not_end_the_loop_and_the_stop_does()
    {
        await using var kit = new DeliveryTestKit();
        kit.Reader.QueueRecent(new RecentPage(null!, null)); // the run fails on the page, after the read
        using var stop = new CancellationTokenSource();
        Task loop = kit.CatchUp.RunAsync(stop.Token);

        for (int run = 1; run <= 2; run++)
        {
            kit.CatchUp.Request(Window());
            await DeliveryTestKit.WaitUntilAsync(() => kit.Reader.RecentReads == run, $"run {run}");
        }

        Assert.False(loop.IsCompleted);
        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_focus_check_goes_on_to_the_next_connection_after_a_cancellation_that_is_not_the_stop()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var kit = new DeliveryTestKit(timeProvider: time);
        for (int i = 0; i < 2; i++)
        {
            kit.Delivery.SetFocus(kit.ConnectLive(Guid.NewGuid()), [Guid.NewGuid()]);
        }

        time.Advance(TimeSpan.FromMilliseconds(kit.Options.FocusRevalidateIntervalMs + 1));
        kit.Conversations.LoadGate = new TaskCompletionSource();
        kit.Conversations.LoadGate.SetCanceled(); // every member read ends in a cancellation nobody asked for
        int before = kit.Conversations.Loads;

        await kit.Delivery.RevalidateFocusAsync(CancellationToken.None);

        Assert.Equal(before + 2, kit.Conversations.Loads);
    }

    private static ClusterLinkEvent Window() =>
        new("node-b", "i1", ClusterLinkEventKind.Restored, new CatchUpWindow(DateTime.UtcNow));

    private static Task AdvanceUntilAsync(FakeTimeProvider time, Func<bool> condition, string what) =>
        DeliveryTestKit.WaitUntilAsync(
            () =>
            {
                time.Advance(TimeSpan.FromMilliseconds(100));
                return condition();
            },
            what);
}
