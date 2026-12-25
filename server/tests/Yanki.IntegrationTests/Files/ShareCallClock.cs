using Microsoft.Extensions.Time.Testing;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// The clock of a store's call limits, moved by the test only: a call that is meant to pass can take any time on a slow
/// machine and never meets its limit, and a call that is meant to exceed it does so when the test says
/// (<see cref="ExceedLimitAsync(SilentShare, TimeSpan, Func{Task})"/>).
/// </summary>
internal sealed class ShareCallClock() : FakeTimeProvider(DateTimeOffset.UtcNow)
{
    /// <summary>
    /// How long a test waits for something that must happen, in real time. No call is measured with it: it only ends a test
    /// that would otherwise hang.
    /// </summary>
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan JustBefore = TimeSpan.FromMilliseconds(1);

    private int _armed;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ITimer timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _armed);
        return timer;
    }

    /// <summary>
    /// Makes a call that meets <paramref name="silence"/>, and moves this clock over <paramref name="limit"/> once it is in
    /// it. The call must not be answered before its limit and must be at it; its result or failure is the caller's.
    /// </summary>
    public async Task ExceedLimitAsync(SilentShare silence, TimeSpan limit, Func<Task> call)
    {
        int entered = silence.Entered;
        Task running = call();
        await UntilAsync(() => silence.Entered > entered || running.IsCompleted, "The call never met the silence.");
        await EndsAtLimitAsync(limit, running);
    }

    /// <inheritdoc cref="ExceedLimitAsync(SilentShare, TimeSpan, Func{Task})"/>
    public async Task<T> ExceedLimitAsync<T>(SilentShare silence, TimeSpan limit, Func<Task<T>> call)
    {
        Task<T>? running = null;
        Func<Task> start = () => running = call();
        await ExceedLimitAsync(silence, limit, start);
        return await running!;
    }

    /// <summary>A call already waiting (for the share, or for a worker) is not answered before its limit, and is at it.</summary>
    public async Task EndsAtLimitAsync(TimeSpan limit, Task running)
    {
        int armed = Volatile.Read(ref _armed);
        Advance(limit - JustBefore);
        await Task.WhenAny(running, Task.Delay(50));
        Assert.False(running.IsCompleted, "The call was answered before its limit.");
        Advance(JustBefore);

        // The store reads this clock and then arms its timer. If the clock moved between the two, that timer still has up to
        // a whole limit to go: it is seen here (armed since) and the clock moves once more. Without a new timer the call has
        // to end by itself now. A call waits at most three times: for a worker, for the issuing call, for the I/O.
        for (int wait = 0; wait < 3 && !running.IsCompleted; wait++)
        {
            await UntilAsync(() => running.IsCompleted || Volatile.Read(ref _armed) != armed, "The call was not answered at its limit.");
            if (!running.IsCompleted)
            {
                armed = Volatile.Read(ref _armed);
                Advance(limit);
            }
        }

        await running.WaitAsync(Guard);
    }

    private static async Task UntilAsync(Func<bool> condition, string otherwise)
    {
        DateTime giveUp = DateTime.UtcNow + Guard;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < giveUp, otherwise);
            await Task.Delay(5);
        }
    }
}
