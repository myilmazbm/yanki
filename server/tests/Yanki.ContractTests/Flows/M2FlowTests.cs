using Yanki.ContractTests.Flows.Runner;

namespace Yanki.ContractTests.Flows;

/// <summary>
/// The M2 exit criterion's contract half (docs/m2-plan.md §1.3 item 1): every flow of <c>api/fixtures/chat</c>,
/// unchanged, on the real composition root of <c>yanki.exe</c> over real SQL (<see cref="ServerFlowHostBuilder"/>,
/// seeded by <see cref="SqlFlowSeeder"/>). One database for the class; each flow seeds fresh users.
/// </summary>
public sealed class M2FlowTests(M2FlowTests.Database database) : IClassFixture<M2FlowTests.Database>
{
    private static readonly string FixturesRoot = Path.GetDirectoryName(Realtime.WsFixture.Directory)!;

    public static TheoryData<string> M2Flows
    {
        get
        {
            TheoryData<string> data = [];
            foreach (FlowFixture flow in FlowFixtureParser.LoadAll(FixturesRoot).Where(f => f.Format == 2))
            {
                data.Add(flow.Name);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(M2Flows))]
    public async Task M2FlowRunsOnTheSqlBackedHost(string name)
    {
        if (Database.Skipped)
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        FlowFixture flow = FlowFixtureParser.LoadAll(FixturesRoot).Single(f => f.Name == name);
        var builder = new ServerFlowHostBuilder { ConnectionString = database.ConnectionString, Seeder = new SqlFlowSeeder() };
        await FlowRunner.RunAsync(flow, builder.StartAsync, cts.Token);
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
