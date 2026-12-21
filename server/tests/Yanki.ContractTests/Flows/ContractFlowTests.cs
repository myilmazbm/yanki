using Yanki.ContractTests.Flows.Runner;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The contract half of the exit criteria (docs/m2-plan.md §1.3 item 1, docs/m3-plan.md §1.3 item 1, docs/m5-plan.md
/// line 1): every flow of <c>api/fixtures/chat</c> a server can replay, of every feature level up to the one
/// the node announces (<c>NodeFeatureLevel.Current</c>: the M2 to M5 flows, calls, meetings and push included), unchanged,
/// on the real composition root of <c>yanki.exe</c>
/// over real SQL (<see cref="ServerFlowHostBuilder"/>, seeded by <see cref="SqlFlowSeeder"/>; the search role only for
/// a flow with <c>index-sync</c>). One database for the class; each flow seeds fresh users. Client-only flows are
/// reported as skipped rows with the reason (<see cref="FlowServerSupport"/>): the client core's harness runs them.
/// </summary>
public sealed class ContractFlowTests(ContractFlowTests.Database database) : IClassFixture<ContractFlowTests.Database>
{
    private static readonly string FixturesRoot = Path.GetDirectoryName(Realtime.WsFixture.Directory)!;

    /// <summary>Format-2 flows the server runner runs.</summary>
    public static TheoryData<string> ServerFlows => Flows(reason => reason is null);

    /// <summary><c>serverReplay: false</c> flows.</summary>
    public static TheoryData<string> ClientOnlyFlows => Flows(reason => reason == FlowServerSupport.ClientOnlyReason);

    [Theory]
    [MemberData(nameof(ServerFlows))]
    [MemberData(nameof(ClientOnlyFlows), Skip = FlowServerSupport.ClientOnlyReason)]
    public async Task FlowRunsOnTheSqlBackedHost(string name)
    {
        if (Database.Skipped)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        FlowFixture flow = FlowFixtureParser.Load(FixturesRoot, name);
        var builder = new ServerFlowHostBuilder { ConnectionString = database.ConnectionString, Seeder = new SqlFlowSeeder() };
        await FlowRunner.RunAsync(flow, builder.StartAsync, cts.Token);
    }

    [Fact]
    public void EveryServerReplayableFlowRuns()
    {
        // A flow above the level the node announces would be skipped silently by the theory's data: there is none.
        Assert.DoesNotContain(
            FlowFixtureParser.LoadEach(FixturesRoot).Select(l => l.Flow).OfType<FlowFixture>(),
            f => FlowServerSupport.WhyNotRun(f) is { } reason && reason != FlowServerSupport.ClientOnlyReason);
    }

    private static TheoryData<string> Flows(Func<string?, bool> select)
    {
        TheoryData<string> data = [];

        // A fixture that does not parse is FlowFixtureParserTests.EveryFlowParses's failure, not every flow's.
        foreach (FlowFixture flow in FlowFixtureParser.LoadEach(FixturesRoot)
            .Select(l => l.Flow)
            .OfType<FlowFixture>()
            .Where(f => f.Format == 2 && select(FlowServerSupport.WhyNotRun(f))))
        {
            data.Add(flow.Name);
        }

        return data;
    }

    /// <summary>The class's throw-away database (created and migrated by the first host, dropped at the end).</summary>
    public sealed class Database : IAsyncLifetime
    {
        private FlowTestDatabase? _database;

        public static bool Skipped =>
            string.Equals(Environment.GetEnvironmentVariable("YANKI_SKIP_DB_TESTS"), "1", StringComparison.Ordinal);

        public string ConnectionString => _database?.ConnectionString ?? throw new InvalidOperationException("No database.");

        public async Task InitializeAsync()
        {
            if (!Skipped)
            {
                _database = await FlowTestDatabase.CreateAsync(CancellationToken.None);
            }
        }

        public async Task DisposeAsync()
        {
            if (_database is not null)
            {
                await _database.DisposeAsync();
            }
        }
    }
}
