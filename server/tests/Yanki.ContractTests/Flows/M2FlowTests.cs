using Yanki.ContractTests.Flows.Runner;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The M2 exit criterion's contract half (docs/m2-plan.md §1.3 item 1): every flow of <c>api/fixtures/chat</c>,
/// unchanged, on the real composition root of <c>yanki.exe</c> over real SQL (<see cref="ServerFlowHostBuilder"/>,
/// seeded by <see cref="SqlFlowSeeder"/>). One database for the class; each flow seeds fresh users.
/// The flows the server runner does not run today are reported as skipped rows with the reason
/// (<see cref="FlowServerSupport"/>): client-only flows always, <c>featureLevel</c> 3 flows until m3-integration.
/// </summary>
public sealed class M2FlowTests(M2FlowTests.Database database) : IClassFixture<M2FlowTests.Database>
{
    private static readonly string FixturesRoot = Path.GetDirectoryName(Realtime.WsFixture.Directory)!;

    /// <summary>Format-2 flows the server runner runs.</summary>
    public static TheoryData<string> M2Flows => Flows(reason => reason is null);

    /// <summary><c>featureLevel</c> 3 flows a server can replay; they wait for m3-integration.</summary>
    public static TheoryData<string> M3Flows => Flows(reason => reason == FlowServerSupport.WaitsForM3IntegrationReason);

    /// <summary><c>serverReplay: false</c> flows.</summary>
    public static TheoryData<string> ClientOnlyFlows => Flows(reason => reason == FlowServerSupport.ClientOnlyReason);

    [Theory]
    [MemberData(nameof(M2Flows))]
    [MemberData(nameof(M3Flows), Skip = FlowServerSupport.WaitsForM3IntegrationReason)]
    [MemberData(nameof(ClientOnlyFlows), Skip = FlowServerSupport.ClientOnlyReason)]
    public async Task M2FlowRunsOnTheSqlBackedHost(string name)
    {
        if (Database.Skipped)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        FlowFixture flow = FlowFixtureParser.Load(FixturesRoot, name);
        var builder = new ServerFlowHostBuilder { ConnectionString = database.ConnectionString, Seeder = new SqlFlowSeeder() };
        await FlowRunner.RunAsync(flow, builder.StartAsync, cts.Token);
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
