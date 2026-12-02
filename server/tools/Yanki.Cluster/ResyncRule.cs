namespace Yanki.Cluster;

/// <summary>A kill or rehome interval as the <c>ResyncRequired</c> rule sees it.</summary>
/// <param name="Name">The interval's name in the report (<c>kill 1</c>, <c>rehome 2</c>).</param>
/// <param name="Kill">A kill interval excuses every client by time; a rehome interval only the clients it moved.</param>
/// <param name="From">Start, Stopwatch ticks.</param>
/// <param name="To">End (inclusive), Stopwatch ticks.</param>
/// <param name="Affected">The clients (role, ordinal) of the interval: a rehome's moved clients.</param>
internal sealed record ResyncWindow(string Name, bool Kill, long From, long To, IReadOnlySet<(string Role, long Ordinal)> Affected);

/// <summary>
/// P14 (c) (decision 3 of the fifth block of 2026-11-30, docs/m2-plan.md §4): in a recorded chaos run a
/// <c>ResyncRequired</c> outside the kill and rehome intervals fails a valid run. Placed like a recovery <c>/sync</c>:
/// a kill interval excuses every client whose resync arrived inside it, a rehome interval only the clients it moved.
/// A resync the events file does not hold (a file written before P14 (b)) cannot be shown to be inside: the verdict
/// compares the report's count with the placed ones.
/// </summary>
internal static class ResyncRule
{
    /// <summary>The window a resync of client (<paramref name="role"/>, <paramref name="ordinal"/>) at <paramref name="at"/> belongs to, or null (outside).</summary>
    public static ResyncWindow? Of(IReadOnlyList<ResyncWindow> windows, string role, long ordinal, long at) =>
        windows.FirstOrDefault(w => at >= w.From && at <= w.To && (w.Kill || w.Affected.Contains((role, ordinal))));
}
