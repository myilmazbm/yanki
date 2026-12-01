using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;
using Yanki.Data;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Server;
using Yanki.Testing.Realtime;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// Writes a flow's seed into the database a <see cref="ServerFlowHost"/> runs on (<see cref="SqlFlowSeeder"/>
/// against the M2 schema: users, conversations with their type, owner, members, roles and
/// <c>visibleFromSeq</c>, messages with body <c>"seed &lt;seq&gt;"</c> advancing the sender's read cursor,
/// deletions in order, <c>lastRead</c>; <c>membersRev = 1</c> afterwards; docs/protocol.md "Tohum").
/// </summary>
internal interface IFlowSeeder
{
    /// <summary>
    /// Seeds <paramref name="fixture"/> and returns the ids it chose. Users must be active rows of
    /// <c>users</c>: the host issues one real session per actor for them (<see cref="ISessionIssuer"/>)
    /// unless the returned world already carries that actor's token.
    /// </summary>
    Task<FlowWorld> SeedAsync(FlowFixture fixture, IServiceProvider services, CancellationToken cancellationToken);
}

/// <summary>
/// Builds the real composition root of <c>yanki.exe</c> (<c>Yanki.Server.Program</c>, every module, real
/// SQL) for one flow: the flow's limits on the options, the replay pause points and the fault hooks (<see cref="FlowFaults"/>) registered, the database
/// given by <see cref="ConnectionString"/> migrated on startup. This is the host the M2 flows run on
/// (<see cref="M2FlowTests"/>): <c>FlowRunner.RunAsync(flow, new ServerFlowHostBuilder { … }.StartAsync, ct)</c>.
/// </summary>
/// <remarks>
/// The host reads its configuration stack itself, so the process-wide parts are environment variables set
/// once per test process (Development, development tokens for the v1 flows, logging off the machine
/// directories); everything per flow goes through options post-configuration. One database per process
/// run is the expected use: the seeder is responsible for a clean state between flows.
/// </remarks>
internal sealed class ServerFlowHostBuilder
{
    private static readonly Lock EnvironmentGate = new();
    private static bool _environmentSet;

    /// <summary>Connection string of a database this test run created (migrated on startup).</summary>
    public required string ConnectionString { get; init; }

    /// <summary>The seed writer.</summary>
    public required IFlowSeeder Seeder { get; init; }

    /// <summary>Extra test services, applied after the flow's own registrations.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    public async Task<IFlowHost> StartAsync(FlowFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        if (FlowLimits.Unsupported(fixture.Limits) is { } reason)
        {
            throw new NotSupportedException($"{fixture.Name}: {reason}");
        }

        EnsureProcessEnvironment();
        var pauses = new FlowReplayPauses();
        var faults = new FlowFaults();
        var factory = new FlowApplicationFactory(this, fixture, pauses, faults);
        try
        {
            // Builds and starts the host; the migration runs here.
            _ = factory.Server;
        }
        catch
        {
            await factory.DisposeAsync();
            throw;
        }

        return new ServerFlowHost(factory, Seeder, pauses, faults);
    }

    private static void EnsureProcessEnvironment()
    {
        lock (EnvironmentGate)
        {
            if (_environmentSet)
            {
                return;
            }

            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            Environment.SetEnvironmentVariable("YANKI_Realtime__AllowDevTokens", "true");
            Environment.SetEnvironmentVariable("YANKI_Logging__Directory", Path.Combine(Path.GetTempPath(), "yanki-flow-tests"));
            Environment.SetEnvironmentVariable("YANKI_Logging__Console", "false");
            Environment.SetEnvironmentVariable("YANKI_Logging__EventLog", "false");
            Environment.SetEnvironmentVariable("YANKI_Logging__MinimumLevel", "Warning");

            // No search role until a flow needs the index (search_wire's index-sync, m3-integration): the default role
            // is all, and the index would go under %ProgramData%. Should the role be taken, the index stays in temp.
            Environment.SetEnvironmentVariable("YANKI_Node__Roles", "api,worker,push-relay");
            Environment.SetEnvironmentVariable("YANKI_Search__IndexDirectory", Path.Combine(Path.GetTempPath(), "yanki-flow-tests", "search-" + Guid.NewGuid().ToString("N")));
            _environmentSet = true;
        }
    }

    private sealed class FlowApplicationFactory(ServerFlowHostBuilder owner, FlowFixture fixture, FlowReplayPauses pauses, FlowFaults faults)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<DatabaseOptions>(o =>
                {
                    o.ConnectionString = owner.ConnectionString;
                    o.MigrateOnStartup = true;
                    o.CommandTimeoutSeconds = Math.Max(o.CommandTimeoutSeconds, 30);
                });
                services.PostConfigure<RealtimeOptions>(o => FlowLimits.Apply(fixture.Limits, o));
                services.PostConfigure<ChatOptions>(o => FlowLimits.Apply(fixture.Limits, o));
                services.AddSingleton<IReplayPausePoints>(pauses);
                faults.Install(services);
                owner.ConfigureServices?.Invoke(services);
            });
        }
    }
}

/// <summary>A running <see cref="ServerFlowHostBuilder"/> host.</summary>
internal sealed class ServerFlowHost : IFlowHost
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly IFlowSeeder _seeder;

    internal ServerFlowHost(WebApplicationFactory<Program> factory, IFlowSeeder seeder, FlowReplayPauses pauses, FlowFaults faults)
    {
        _factory = factory;
        _seeder = seeder;
        Pauses = pauses;
        Faults = faults;
    }

    public FlowReplayPauses Pauses { get; }

    public FlowFaults Faults { get; }

    public IServiceProvider Services => _factory.Services;

    public async Task<FlowWorld> PrepareAsync(FlowFixture fixture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        FlowWorld world = await _seeder.SeedAsync(fixture, _factory.Services, cancellationToken);
        var issuer = _factory.Services.GetRequiredService<ISessionIssuer>();
        foreach ((string actor, string? user) in fixture.Actors)
        {
            if (user is null || world.Tokens.ContainsKey(actor))
            {
                continue;
            }

            IssuedSession session = await issuer.IssueAsync(
                new SessionIssueRequest(world.Users[user], SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null),
                cancellationToken);
            world.Tokens[actor] = session.Token;
        }

        return world;
    }

    public async Task<RealtimeTestClient> ConnectAsync(CancellationToken cancellationToken)
    {
        WebSocketClient client = _factory.Server.CreateWebSocketClient();
        System.Net.WebSockets.WebSocket socket = await client.ConnectAsync(new Uri("ws://localhost/ws"), cancellationToken);
        return new RealtimeTestClient(socket);
    }

    public HttpClient CreateHttpClient() => _factory.CreateClient();

    public Task DrainAsync(CancellationToken cancellationToken) =>
        _factory.Services.GetRequiredService<IDrainCoordinator>().BeginDrainAsync(TimeSpan.FromSeconds(10), cancellationToken);

    public Task RevokeSessionAsync(Guid connectionId, CancellationToken cancellationToken) =>
        FlowHostActions.RevokeAsync(_factory.Services, connectionId);

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
