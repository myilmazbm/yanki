using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The generator's answer to a recovery read's 429 (the node's catch-up admission): it waits the answer's retryAfterMs
/// and retries while the retry still starts inside the reconcile window, and gives up (a failure, as before) once it
/// would not. The window is fixed when the reconcile starts, so the retries of one reconcile end.
/// </summary>
public sealed class CatchUpRetryTests
{
    private const long Frequency = 1_000; // one tick per millisecond keeps the cases readable

    [Theory]
    [InlineData(1_000, 0, 15_000, 1_000)] // retryAfterMs, then retry
    [InlineData(0, 0, 15_000, 1_000)] // no hint: 1 s
    [InlineData(1_000, 14_000, 15_000, 1_000)] // the retry starts exactly at the end of the window
    [InlineData(1_000, 14_001, 15_000, -1)] // it would start after it: give up
    [InlineData(20_000, 0, 15_000, -1)] // a hint beyond the window: give up at once, without waiting
    public void A_429_is_retried_after_its_hint_only_inside_the_window(int retryAfterMs, long now, long deadline, int expected) =>
        Assert.Equal(expected, VirtualClient.CatchUpRetryDelayMs(retryAfterMs, now, deadline, Frequency));
}
