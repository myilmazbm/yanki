using System.Text.Json;
using Yanki.ContractTests.Flows.Runner;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The server runner on the hosts this project can run by itself: every v1 flow on the realtime-only host,
/// the session flows on the SQL-backed composition root without a seed (the M2 flows run there in
/// <see cref="ContractFlowTests"/>), and the matcher rules a runner bug would otherwise hide.
/// </summary>
public sealed class FlowRunnerTests
{
    private static readonly string FixturesRoot = Path.GetDirectoryName(Realtime.WsFixture.Directory)!;

    public static TheoryData<string> V1Flows
    {
        get
        {
            TheoryData<string> data = [];
            foreach (FlowFixture flow in FlowFixtureParser.LoadEach(FixturesRoot).Select(l => l.Flow).OfType<FlowFixture>().Where(f => f.Format == 1))
            {
                data.Add(flow.Name);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(V1Flows))]
    public async Task V1FlowRunsOnTheRealtimeHost(string name)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await FlowRunner.RunAsync(Load(name), RealtimeFlowHost.StartAsync, cts.Token);
    }

    [Fact]
    public async Task TheSqlBackedHostRunsFlows()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("YANKI_SKIP_DB_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var database = await FlowTestDatabase.CreateAsync(cts.Token);
        var builder = new ServerFlowHostBuilder { ConnectionString = database.ConnectionString, Seeder = new NoSeed() };
        foreach (string name in new[] { "handshake_ok", "ping_pong", "session_revoked" })
        {
            await FlowRunner.RunAsync(Load(name), builder.StartAsync, cts.Token);
        }
    }

    [Fact]
    public void TheMatcherBindsRefersAndTellsAbsentFromPresent()
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonElement expected = Json("""{"id":"{{bind:m}}","seq":"7","rev":"{{absent}}","at":"…","list":["{{unordered}}",2,1]}""");

        Assert.True(FlowMatcher.TryMatch(expected, Json("""{"id":"a","seq":7,"at":"t","list":[1,2],"extra":true}"""), bindings, out _));
        Assert.Equal("a", bindings["m"]);
        Assert.False(FlowMatcher.TryMatch(Json("""{"id":"{{bind:m}}"}"""), Json("""{"id":"b"}"""), bindings, out _));
        Assert.False(FlowMatcher.TryMatch(Json("""{"rev":"{{absent}}"}"""), Json("""{"rev":"1"}"""), bindings, out _));
        Assert.False(FlowMatcher.TryMatch(Json("""{"at":"…"}"""), Json("""{}"""), bindings, out _));
        Assert.False(FlowMatcher.TryMatch(Json("""{"list":[1,2]}"""), Json("""{"list":[2,1]}"""), bindings, out _));
        Assert.True(FlowMatcher.TryMatch(Json("""{"id":"{{ref:m}}"}"""), Json("""{"id":"a"}"""), bindings, out _));

        // An unordered step binds across its frames only on the assignment that matches all of them.
        var unordered = new Dictionary<string, string>(StringComparer.Ordinal);
        Assert.True(FlowMatcher.TryMatchUnordered(
            [Json("""{"ack":{"id":"{{bind:x}}"}}"""), Json("""{"msg":{"id":"{{bind:x}}"}}""")],
            [Json("""{"msg":{"id":"q"}}"""), Json("""{"ack":{"id":"q"}}""")],
            unordered,
            out _));
        Assert.Equal("q", unordered["x"]);
    }

    [Fact]
    public void TheMatcherFillsProducersInKeys()
    {
        var world = new FlowWorld();
        Guid message = Guid.CreateVersion7();
        Guid team = Guid.CreateVersion7();
        world.Messages[("c1", 1)] = message;
        world.Teams["t1"] = team;
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);

        JsonElement expected = FlowMatcher.Resolve(Json("""{"myReactions":{"{{msg:c1:1}}":["👍"]},"teamId":"{{team:t1}}"}"""), world, bindings);

        Assert.True(FlowMatcher.TryMatch(expected, Json($$"""{"myReactions":{"{{message:D}}":["👍"]},"teamId":"{{team:D}}"}"""), bindings, out string failure), failure);
        Assert.False(FlowMatcher.TryMatch(expected, Json($$"""{"myReactions":{"{{Guid.CreateVersion7():D}}":["👍"]},"teamId":"{{team:D}}"}"""), bindings, out _));
    }

    [Fact]
    public void TheMatcherHonoursExact()
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);

        // {{exact}} alone: the empty object (a null-valued key counts as absent).
        Assert.True(FlowMatcher.TryMatch(Json("""{"m":{"{{exact}}":true}}"""), Json("""{"m":{}}"""), bindings, out _));
        Assert.True(FlowMatcher.TryMatch(Json("""{"m":{"{{exact}}":true}}"""), Json("""{"m":{"x":null}}"""), bindings, out _));
        Assert.False(FlowMatcher.TryMatch(Json("""{"m":{"{{exact}}":true}}"""), Json("""{"m":{"x":1}}"""), bindings, out string failure));
        Assert.Contains("unexpected key \"x\"", failure, StringComparison.Ordinal);

        // With keys: exactly those keys, each still matched by the usual rules; the marker itself is not compared.
        JsonElement expected = Json("""{"{{exact}}":true,"seq":"2","id":"…","rev":"{{absent}}"}""");
        Assert.True(FlowMatcher.TryMatch(expected, Json("""{"seq":2,"id":"a"}"""), bindings, out failure), failure);
        Assert.False(FlowMatcher.TryMatch(expected, Json("""{"seq":2,"id":"a","body":"b"}"""), bindings, out _));
        Assert.False(FlowMatcher.TryMatch(expected, Json("""{"seq":3,"id":"a"}"""), bindings, out _));

        // Only the object that carries the marker is exact; its parent and children stay subsets.
        Assert.True(FlowMatcher.TryMatch(
            Json("""{"t":{"{{exact}}":true,"a":{"b":1}}}"""),
            Json("""{"other":0,"t":{"a":{"b":1,"c":2}}}"""),
            bindings,
            out failure),
            failure);
    }

    private static FlowFixture Load(string name) => FlowFixtureParser.Load(FixturesRoot, name);

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private sealed class NoSeed : IFlowSeeder
    {
        public Task<FlowWorld> SeedAsync(FlowFixture fixture, IServiceProvider services, CancellationToken cancellationToken) =>
            fixture.Seed.Users.Count == 0
                ? Task.FromResult(new FlowWorld())
                : throw new NotSupportedException("This seeder seeds nothing.");
    }
}
