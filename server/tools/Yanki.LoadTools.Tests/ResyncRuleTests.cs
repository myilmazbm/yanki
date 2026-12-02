using Yanki.Cluster;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// P14 (c) (decision 3 of the fifth block of 2026-11-30): in a recorded chaos run a <c>ResyncRequired</c> outside the
/// kill and rehome intervals fails the run. A kill interval excuses every client by time, a rehome interval only the
/// clients it moved. A regression here would only show in a recorded set.
/// </summary>
public sealed class ResyncRuleTests
{
    public static TheoryData<string, long, long, string?> Cases => new()
    {
        // name, client ordinal, arrival tick, the window it belongs to (null: outside, fails the run)
        { "inside a kill, a client of the killed node", 1, 1_500, "kill 1" },
        { "inside a kill, any other client (time scope)", 7, 1_200, "kill 1" },
        { "between the intervals", 1, 3_000, null },
        { "inside a rehome, a moved client", 2, 5_500, "rehome 1" },
        { "inside a rehome, a client it did not move", 3, 5_600, null },
        { "after every interval", 2, 9_000, null },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_resync_is_excused_only_inside_a_kill_or_for_the_moved_clients_of_a_rehome(string name, long ordinal, long at, string? expected)
    {
        ResyncWindow[] windows =
        [
            new("kill 1", Kill: true, From: 1_000, To: 2_000, Affected: new HashSet<(string, long)> { ("generator", 1) }),
            new("rehome 1", Kill: false, From: 5_000, To: 6_000, Affected: new HashSet<(string, long)> { ("generator", 2) }),
        ];

        Assert.True(expected == ResyncRule.Of(windows, "generator", ordinal, at)?.Name, name);
    }
}
