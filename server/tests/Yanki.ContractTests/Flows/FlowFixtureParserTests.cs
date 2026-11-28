using System.Text.Json;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The v2 parser reads every golden flow: the nine v1 files unchanged (normalised to one actor) and
/// the M2 flows of <c>api/fixtures/chat</c>. Executing the flows against a host is the runner's job;
/// here a fixture that a runner could only misread fails before any runner exists.
/// </summary>
public sealed class FlowFixtureParserTests
{
    private static readonly string FixturesRoot = Path.GetDirectoryName(Realtime.WsFixture.Directory)!;

    private static readonly string[] V1Names =
    [
        "already_authenticated", "bad_version", "bye", "handshake_ok", "hello_required",
        "ping_pong", "reconnect_on_drain", "session_revoked", "unauthenticated",
    ];

    [Fact]
    public void EveryFlowParses()
    {
        IReadOnlyList<FlowFixture> flows = FlowFixtureParser.LoadAll(FixturesRoot);

        Assert.Equal(V1Names, flows.Where(f => f.Format == 1).Select(f => f.Name));
        Assert.Contains(flows, f => f.Format == 2);
        Assert.All(flows, f => Assert.False(string.IsNullOrWhiteSpace(f.Description), f.Name));
    }

    [Fact]
    public void V1FixturesBecomeSingleActorFlows()
    {
        Dictionary<string, FlowFixture> flows = FlowFixtureParser.LoadAll(FixturesRoot)
            .Where(f => f.Format == 1)
            .ToDictionary(f => f.Name, StringComparer.Ordinal);

        FlowFixture drain = flows["reconnect_on_drain"];
        Assert.Equal([FlowFixture.V1Actor], drain.Actors.Keys);
        Assert.Contains(drain.Steps, s => s is { Dir: "server-action", Action: "drain", Actor: null });
        FlowStep last = drain.Steps[^1];
        Assert.Equal(("s2c", FlowFixture.V1Actor, 1001), (last.Dir, last.Actor, last.CloseCode));

        Assert.Contains(flows["session_revoked"].Steps, s => s is { Action: "revoke-session", Actor: FlowFixture.V1Actor });
        Assert.Null(flows["bad_version"].ClientActor);
        Assert.Equal(FlowFixture.V1Actor, flows["handshake_ok"].ClientActor);
    }

    [Fact]
    public void ChatFlowsNameOnlyDeclaredActorsAndSeededState()
    {
        foreach (FlowFixture flow in FlowFixtureParser.LoadAll(FixturesRoot).Where(f => f.Format == 2))
        {
            Assert.All(flow.Steps, s => Assert.True(s.Actor is null || flow.Actors.ContainsKey(s.Actor), $"{flow.Name}: {s.Actor}"));
            Assert.All(flow.Actors.Values, u => Assert.Contains(u!, flow.Seed.Users));
        }
    }

    public static TheoryData<string, string, string> BadFlows => new()
    {
        { "unknown actor", """{"steps":[{"actor":"zed","dir":"barrier"}]}""", "unknown actor" },
        { "unknown placeholder", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{nope:1}}"}}]}""", "unknown placeholder" },
        { "ref before bind", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{ref:m}}"}}]}""", "before its bind" },
        { "unseeded message", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{msg:c1:3}}"}}]}""", "not a seeded message" },
        { "matcher token sent", """{"steps":[{"actor":"alice","dir":"c2s","json":{"x":"{{absent}}"}}]}""", "only appear in an expectation" },
        { "unknown conversation key", """{"steps":[{"actor":"alice","dir":"c2s","json":{"since":{"{{conv:zz}}":"0"}}}]}""", "unknown conversation" },
        { "two s2c forms", """{"steps":[{"actor":"alice","dir":"s2c","json":{},"close":{"code":1000}}]}""", "exactly one" },
        { "unknown limit", """{"limits":{"nope":1},"steps":[{"actor":"alice","dir":"barrier"}]}""", "unknown limit" },
        { "actor action without actor", """{"steps":[{"dir":"server-action","action":"pause-replay"}]}""", "needs an \"actor\"" },
    };

    [Theory]
    [MemberData(nameof(BadFlows))]
    public void RejectsWhatARunnerCouldOnlyMisread(string label, string overlay, string error)
    {
        using JsonDocument document = JsonDocument.Parse(Compose(overlay));

        FormatException exception = Assert.Throws<FormatException>(() => FlowFixtureParser.ParseV2($"{label}.json", document.RootElement));

        Assert.Contains(error, exception.Message, StringComparison.Ordinal);
    }

    /// <summary>A valid base flow with the overlay's top-level members replacing its own.</summary>
    private static string Compose(string overlay)
    {
        var flow = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        using JsonDocument baseDocument = JsonDocument.Parse("""
            {"format":2,"description":"test",
             "seed":{"users":["alice","bob"],"conversations":[{"name":"c1","type":"group","owner":"alice","members":["alice","bob"],"messages":[{"sender":"alice","count":2}]}]},
             "steps":[{"actor":"alice","dir":"barrier"}]}
            """);
        using JsonDocument overlayDocument = JsonDocument.Parse(overlay);
        foreach (JsonProperty p in baseDocument.RootElement.EnumerateObject())
        {
            flow[p.Name] = p.Value.Clone();
        }

        foreach (JsonProperty p in overlayDocument.RootElement.EnumerateObject())
        {
            flow[p.Name] = p.Value.Clone();
        }

        return JsonSerializer.Serialize(flow);
    }
}
