using Microsoft.Extensions.Caching.Memory;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// What a rate-limit refusal writes into its audit row: how many refusals its partition has had in
/// the current window, and (on the first one of a window) how many the previous window had.
/// </summary>
/// <param name="Refusals">Refusals of the partition in the current window, this one included.</param>
/// <param name="PreviousWindowRefusals">Refusals of the partition's previous window, on the first row of a new window.</param>
internal readonly record struct SignInRefusalCount(int Refusals, int? PreviousWindowRefusals);

/// <summary>
/// Decides which rate-limit refusals get an audit row, without losing the size of a flood. Every refusal
/// is counted per partition and window; the 1st, 10th, 100th, ... of a window are written with the
/// count so far, and the first row of the next window carries the exact count of the one before. A
/// flood therefore costs a handful of rows per window (not one per request, which would turn every
/// refused request into a SQL write), and the audit trail still shows how large it was and how long
/// it lasted.
/// </summary>
internal sealed class SignInRefusalAuditGate(TimeProvider timeProvider) : IDisposable
{
    /// <summary>Distinct partitions whose refusals are counted.</summary>
    private const int Capacity = 10_000;

    private readonly MemoryCache _windows = new(new MemoryCacheOptions { SizeLimit = Capacity });

    /// <summary>
    /// Counts one refusal of <paramref name="partition"/>; returns the count to write when this refusal
    /// gets an audit row, or null when it is only counted.
    /// </summary>
    public SignInRefusalCount? Next(string partition, TimeSpan window)
    {
        ArgumentException.ThrowIfNullOrEmpty(partition);
        DateTimeOffset now = timeProvider.GetUtcNow();
        Window state = _windows.GetOrCreate(partition, entry =>
        {
            // Kept while refusals keep coming, so the next window can report the previous one.
            entry.SlidingExpiration = window + window;
            entry.Size = 1;
            return new Window();
        })!;

        lock (state.Gate)
        {
            int? previous = null;
            if (state.Count == 0 || now >= state.Start + window)
            {
                previous = state.Count == 0 ? null : state.Count;
                state.Start = now;
                state.Count = 0;
            }

            state.Count++;
            return IsPowerOfTen(state.Count) ? new SignInRefusalCount(state.Count, previous) : null;
        }
    }

    public void Dispose() => _windows.Dispose();

    private static bool IsPowerOfTen(int value)
    {
        while (value >= 10 && value % 10 == 0)
        {
            value /= 10;
        }

        return value == 1;
    }

    private sealed class Window
    {
        public Lock Gate { get; } = new();

        public DateTimeOffset Start { get; set; }

        public int Count { get; set; }
    }
}
