using System.Text.Json;

namespace Yanki.ContractTests.Realtime;

/// <summary>
/// Guards the v1 golden flows of <c>api/fixtures/ws</c> against deletion or rename. Running them against
/// the server is the flow runner's (<c>Flows/FlowRunnerTests</c>); the same files drive the TypeScript
/// client tests from the other side, so the two implementations cannot drift.
/// </summary>
public sealed class WsFixtureContractTests
{
    /// <summary>The flows M0 and M1 must cover. Guards against a fixture being deleted or renamed.</summary>
    public static TheoryData<string> RequiredFixtures =>
    [
        "already_authenticated.json",
        "bad_version.json",
        "bye.json",
        "handshake_ok.json",
        "hello_required.json",
        "ping_pong.json",
        "reconnect_on_drain.json",
        "session_revoked.json",
        "unauthenticated.json",
    ];

    [Theory]
    [MemberData(nameof(RequiredFixtures))]
    public void EveryRequiredFixtureExistsAndIsWellFormed(string name)
    {
        var fixture = WsFixture.Load(name);

        Assert.False(string.IsNullOrWhiteSpace(fixture.Description));
        Assert.NotEmpty(fixture.Frames.EnumerateArray());
        foreach (JsonElement entry in fixture.Frames.EnumerateArray())
        {
            string dir = entry.GetProperty("dir").GetString() ?? string.Empty;
            Assert.Contains(dir, new[] { "c2s", "s2c", "server-action" });
        }
    }
}
