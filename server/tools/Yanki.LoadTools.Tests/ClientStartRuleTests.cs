using Yanki.Cluster;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The chaos verdict's rule for clients that did not start (lead decision 2 of the third block of 2026-11-30): what the
/// server answered with an error, or left unanswered, fails the run; a cause on the client's side makes it invalid; the
/// loss and 10 s lines need an audit over every client. A regression here would only show in a recorded set.
/// </summary>
public sealed class ClientStartRuleTests
{
    public static TheoryData<string, long, string?, string, string, int, int, long> Cases => new()
    {
        // name, everWelcomed of 100, neverWelcomedBy ("cause=n;..." or null), initialSync errors, hello errors,
        // failures, invalid lines, clients left out of the audit
        { "all started", 100, "", "", "", 0, 0, 0 },
        { "first /sync answered 503", 100, "", "503=97", "", 1, 0, 97 },
        { "first /sync timed out", 100, "", "timeout=3", "", 1, 0, 3 },
        { "first /sync transport", 100, "", "0=13", "", 0, 1, 13 },
        { "answered and transport", 100, "", "500=1;0=2", "", 1, 1, 3 },
        { "Hello refused, never welcomed", 98, "helloRefused=2", "", "ERROR_CODE_UNAVAILABLE=5", 2, 0, 2 },
        { "Hello unanswered", 99, "helloUnanswered=1", "", "", 1, 0, 1 },
        { "connect failure", 99, "connect=1", "", "", 0, 1, 1 },
        { "socket closed before an answer", 99, "helloClosed=1", "", "", 0, 1, 1 },
        { "server and client causes", 97, "helloRefused=1;connect=2", "", "ERROR_CODE_UNAVAILABLE=1", 2, 1, 3 },
        { "old report, cause not recorded", 99, null, "", "", 0, 1, 1 },
        { "refused once, welcomed later", 100, "", "", "ERROR_CODE_UNAVAILABLE=4", 1, 0, 0 },
        { "unauthenticated is not a refusal line", 99, "auth=1", "", "ERROR_CODE_UNAUTHENTICATED=1", 0, 1, 1 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Each_cause_goes_to_the_side_it_belongs_to(
        string name, long everWelcomed, string? neverWelcomedBy, string initialSync, string hello, int failures, int invalid, long leftOut)
    {
        var counts = new ClientStartCounts(100, everWelcomed, neverWelcomedBy is null ? null : Parse(neverWelcomedBy), Parse(initialSync), Parse(hello));

        ClientStartJudgement judgement = ClientStartRule.Judge("generator", counts);

        Assert.True(failures == judgement.Failures.Count, $"{name}: failures {string.Join(" | ", judgement.Failures)}");
        Assert.True(invalid == judgement.Invalid.Count, $"{name}: invalid {string.Join(" | ", judgement.Invalid)}");
        Assert.Equal(leftOut, judgement.LeftOutOfAudit);
    }

    [Theory]
    [InlineData(true, 15_030, 15_030, 0, true, false)] // full coverage
    [InlineData(true, 14_933, 15_030, 97, false, false)] // the 97 of chaos-3, explained by the client reports
    [InlineData(true, 14_933, 15_030, 0, false, true)] // left out and not explained
    [InlineData(true, 14_933, 15_030, 120, false, false)] // the reports explain more (canaries and generator overlap)
    [InlineData(false, 0, 0, 0, false, false)] // no audit: its own invalidity, not this one
    public void Coverage_is_complete_only_over_every_client_and_unexplained_gaps_are_invalid(
        bool hasAudit, long covered, long ledgerClients, long explained, bool complete, bool invalid)
    {
        (bool isComplete, string? reason) = ClientStartRule.Coverage(hasAudit, covered, ledgerClients, explained);

        Assert.Equal(complete, isComplete);
        Assert.Equal(invalid, reason is not null);
    }

    [Fact]
    public void The_loss_and_deadline_lines_need_full_coverage()
    {
        Assert.Equal((true, true), ClientStartRule.Lines(true, 0, 0, 0, 0));
        Assert.Equal((false, false), ClientStartRule.Lines(false, 0, 0, 0, 0));
        Assert.Equal((false, true), ClientStartRule.Lines(true, 1, 0, 0, 0));
        Assert.Equal((true, false), ClientStartRule.Lines(true, 0, 0, 0, 2));
    }

    private static Dictionary<string, long> Parse(string pairs) =>
        pairs.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(static p => p.Split('='))
            .ToDictionary(static p => p[0], static p => long.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture));
}
