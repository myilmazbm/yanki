using Yanki.Core.Ids;

namespace Yanki.UnitTests.Ids;

/// <summary>
/// Pins the rule the catch-up bounds rest on (docs/protocol.md "Mesh (M2)"): ids from the process's source never
/// go back in time and are strictly ordered, also under concurrency and when the wall clock steps back.
/// </summary>
public sealed class UuidV7Tests
{
    [Fact]
    public async Task Ids_are_strictly_increasing_under_concurrency_while_the_clock_steps_back()
    {
        const int Threads = 8;
        const int PerThread = 20_000;
        var clock = new SteppingClock();
        var source = new UuidV7(clock);
        var perThread = new Guid[Threads][];
        using var start = new Barrier(Threads);

        Task[] workers = Enumerable.Range(0, Threads).Select(t => Task.Run(() =>
        {
            var ids = new Guid[PerThread];
            start.SignalAndWait();
            for (int i = 0; i < PerThread; i++)
            {
                ids[i] = source.Next();
            }

            perThread[t] = ids;
        })).ToArray();
        await Task.WhenAll(workers);

        // Within a thread every call happens after the previous one, so each id is greater and its time not earlier.
        foreach (Guid[] ids in perThread)
        {
            for (int i = 1; i < ids.Length; i++)
            {
                Assert.True(ids[i].CompareTo(ids[i - 1]) > 0, $"id {i} is not greater than id {i - 1}");
                Assert.True(string.CompareOrdinal(ids[i].ToString("D"), ids[i - 1].ToString("D")) > 0);
                Assert.True(UuidV7.TimeOf(ids[i]) >= UuidV7.TimeOf(ids[i - 1]));
                Assert.Equal(7, ids[i].Version);
            }
        }

        // Across threads the source is one total order: no two ids are equal.
        Assert.Equal(Threads * PerThread, perThread.SelectMany(ids => ids).Distinct().Count());

        // The clock did step back during the run, and no id time is earlier than the latest clock reading before it.
        Assert.True(clock.BackwardSteps > 0);
        Assert.True(UuidV7.TimeOf(perThread.SelectMany(ids => ids).Max()) >= clock.Highest);
    }

    /// <summary>
    /// A clock that advances 1 ms every 3000 readings (more ids per millisecond than the counter's headroom, so the
    /// overflow path runs) and reads 5 ms behind during the second half of every 20 000 readings.
    /// </summary>
    private sealed class SteppingClock : TimeProvider
    {
        private static readonly DateTimeOffset Origin = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        private long _readings;
        private long _backwardSteps;
        private long _highestTicks;

        public long BackwardSteps => Interlocked.Read(ref _backwardSteps);

        public DateTimeOffset Highest => new(Interlocked.Read(ref _highestTicks), TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            long n = Interlocked.Increment(ref _readings);
            long ms = n / 3_000;
            if (n % 20_000 >= 10_000)
            {
                ms -= 5;
                if (n % 20_000 == 10_000)
                {
                    Interlocked.Increment(ref _backwardSteps);
                }
            }

            DateTimeOffset now = Origin.AddMilliseconds(ms);
            long ticks = now.UtcTicks;
            long seen = Interlocked.Read(ref _highestTicks);
            while (ticks > seen && Interlocked.CompareExchange(ref _highestTicks, ticks, seen) != seen)
            {
                seen = Interlocked.Read(ref _highestTicks);
            }

            return now;
        }
    }
}
