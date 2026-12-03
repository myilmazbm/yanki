using Yanki.WsLoad;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The rev verdict's RATE_LIMITED rule (docs/m3-plan.md P20 (hi) decision 1): with a burst configured, WS refusals
/// whose request was intended in the burst phase are counted, not judged; one outside it, and every HTTP 429, still
/// fails the run. Without a burst the old check stands. A regression would only show in a recorded run.
/// </summary>
public sealed class BurstRateLimitRuleTests
{
    public static TheoryData<string, long, long[]?, long, string, bool> Cases => new()
    {
        // name, WS RATE_LIMITED in all, of them in the burst phase by kind (null: no burst configured), HTTP 429,
        // check name, passed
        { "no burst, none", 0, null, 0, "rateLimited", true },
        { "no burst, one", 1, null, 0, "rateLimited", false },
        { "burst, all inside", 502, [220, 0, 260, 22], 0, "rateLimited.outsideBurst", true },
        { "burst, one outside", 503, [220, 0, 260, 22], 0, "rateLimited.outsideBurst", false },
        { "burst, an HTTP 429", 502, [220, 0, 260, 22], 1, "rateLimited.outsideBurst", false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Refusals_in_the_burst_phase_are_counted_the_rest_fail(string name, long ws, long[]? inBurst, long http, string check, bool passed)
    {
        LoadOptions options = LoadOptions.Parse(["--endpoints", "ws://127.0.0.1:1/ws", "--min-steady", "1s"], TextWriter.Null)!;
        var summary = new RunSummary
        {
            Users = 1,
            Synced = 1,
            ConnectionsMinSteady = 1,
            SteadySeconds = 60,
            WsRateLimited = ws,
            WsRateLimitedInBurst = inBurst,
            HttpRateLimited = http,
        };

        Verdict verdict = LoadReport.Evaluate(summary, options);

        Check c = Assert.Single(verdict.Checks, c => c.Name.StartsWith("rateLimited", StringComparison.Ordinal));
        Assert.Equal(check, c.Name);
        Assert.True(passed == c.Passed, $"{name}: value {c.Value}");
        Assert.Equal(passed, verdict.Passed);
    }
}
