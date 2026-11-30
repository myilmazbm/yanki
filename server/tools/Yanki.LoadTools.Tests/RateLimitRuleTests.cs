using Yanki.Cluster;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The chaos verdict's RATE_LIMITED rule (lead decision 4 of the fourth block of 2026-11-30): outside every kill and
/// rehome interval, an HTTP 429, or an answer the tool cannot place in time fails the run; inside the intervals it is
/// counted, not judged. The rule never makes a run invalid. A regression here would only show in a recorded set.
/// </summary>
public sealed class RateLimitRuleTests
{
    public static TheoryData<string, long, long, long, long, long, int> Cases => new()
    {
        // name, placed outside, generator WS RATE_LIMITED, of them placed (inside or outside), generator HTTP 429,
        // passengers' RATE_LIMITED, failure lines
        { "none", 0, 0, 0, 0, 0, 0 },
        { "all inside the intervals", 0, 40, 40, 0, 0, 0 },
        { "one outside", 1, 41, 41, 0, 0, 1 },
        { "one the events file does not place", 0, 3, 2, 0, 0, 1 },
        { "an HTTP 429", 0, 0, 0, 1, 0, 1 },
        { "a passenger's", 0, 0, 0, 0, 2, 1 },
        { "all kinds", 5, 9, 8, 2, 1, 4 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Outside_unplaced_and_http_fail_inside_is_counted_only(
        string name, long outside, long ws, long placed, long http, long passengers, int failures)
    {
        IReadOnlyList<string> lines = RateLimitRule.Judge(outside, [new RateLimitProcess("generator", ws, placed, http), new RateLimitProcess("canaries", 0, 0, 0)], passengers);

        Assert.True(failures == lines.Count, $"{name}: {string.Join(" | ", lines)}");
    }
}
