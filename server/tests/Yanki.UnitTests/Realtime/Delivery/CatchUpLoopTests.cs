using Yanki.Realtime.Contracts;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>The catch-up loop ends only with the node's stop (the same rule as <c>LoopSurvivalTests</c>).</summary>
[Collection(DeliveryInstruments.Collection)]
public sealed class CatchUpLoopTests
{
    [Fact]
    public async Task A_run_that_fails_unexpectedly_does_not_end_the_loop_and_the_stop_does()
    {
        await using var kit = new DeliveryTestKit();
        kit.Reader.RecentFailures.Enqueue(new OperationCanceledException()); // not the stop
        kit.Reader.RecentFailures.Enqueue(new InvalidOperationException("odd"));
        using var stop = new CancellationTokenSource();
        Task loop = kit.CatchUp.RunAsync(stop.Token);

        for (int run = 1; run <= 3; run++)
        {
            kit.CatchUp.Request(new ClusterLinkEvent("node-b", "i1", ClusterLinkEventKind.Restored, new CatchUpWindow(DateTime.UtcNow)));
            await DeliveryTestKit.WaitUntilAsync(() => kit.Reader.RecentReads == run, $"run {run}");
        }

        Assert.False(loop.IsCompleted);
        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
