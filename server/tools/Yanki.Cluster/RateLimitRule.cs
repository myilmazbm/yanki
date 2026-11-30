using System.Globalization;

namespace Yanki.Cluster;

/// <summary>What one client process's report and events file say about <c>RATE_LIMITED</c> answers.</summary>
/// <param name="Role">The client process (<c>generator</c>, <c>canaries</c>).</param>
/// <param name="WsRateLimited">WebSocket sends answered <c>RATE_LIMITED</c>, from the process's report.</param>
/// <param name="WsPlaced">Of those, the ones the events file matched to a send and so placed in time (inside or outside).</param>
/// <param name="HttpRateLimited">HTTP requests answered 429 (the events file carries no time for them).</param>
internal sealed record RateLimitProcess(string Role, long WsRateLimited, long WsPlaced, long HttpRateLimited);

/// <summary>
/// Lead decision 4 of the fourth block of 2026-11-30 (docs/m2-plan.md §4): <c>RATE_LIMITED</c> is a condition of the
/// product. A WebSocket <c>RATE_LIMITED</c> outside every kill and rehome interval, and an HTTP 429, fail a valid chaos
/// run; inside the intervals they are counted per interval and not judged (decision 3 of the second block, which
/// <c>IntervalChecks</c> places). An answer the tool cannot place in time (a WebSocket answer the events file did
/// not match to a send, an HTTP 429, a passenger's) cannot be shown to be inside an interval and fails the run like one
/// outside. docs/load-tools.md, "Aralık içindeki <c>RATE_LIMITED</c>".
/// </summary>
internal static class RateLimitRule
{
    /// <summary>The failure lines; the rule never makes a run invalid.</summary>
    /// <param name="outside">WebSocket sends answered <c>RATE_LIMITED</c> that the events files place outside every interval.</param>
    /// <param name="processes">The client processes' counts.</param>
    /// <param name="passengers">The passengers' <c>RATE_LIMITED</c> answers (their report carries no time).</param>
    public static IReadOnlyList<string> Judge(long outside, IReadOnlyList<RateLimitProcess> processes, long passengers)
    {
        ArgumentNullException.ThrowIfNull(processes);
        var failures = new List<string>();
        if (outside > 0)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"outside the kill intervals and the moved clients of the rehome intervals: {outside} sends answered RATE_LIMITED (must be 0)"));
        }

        foreach (RateLimitProcess p in processes)
        {
            long unplaced = p.WsRateLimited - p.WsPlaced;
            if (unplaced > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{p.Role}: {unplaced} WebSocket RATE_LIMITED answers the events file does not place in time (not shown to be inside an interval)"));
            }

            if (p.HttpRateLimited > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{p.Role}: {p.HttpRateLimited} HTTP 429 answers (not placed in time: not shown to be inside an interval)"));
            }
        }

        if (passengers > 0)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"passengers: {passengers} RATE_LIMITED answers (not placed in time: not shown to be inside an interval)"));
        }

        return failures;
    }
}
