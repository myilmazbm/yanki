using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
/// Writes a flow's seed into the database a <see cref="ServerFlowHost"/> runs on (<see cref="SqlFlowSeeder"/>:
/// docs/protocol.md "Tohum" and "M3 ekleri").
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
/// (<see cref="ContractFlowTests"/>): <c>FlowRunner.RunAsync(flow, new ServerFlowHostBuilder { … }.StartAsync, ct)</c>.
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
        EnsureProcessEnvironment();

        // The search role only for a flow that waits for the index (P20 bn): no other flow builds one. Its index lives in
        // a directory of its own under temp, removed with the host.
        bool search = fixture.Steps.Any(s => s is { Dir: "server-action", Action: "index-sync" });
        string? indexDirectory = search ? Path.Combine(Path.GetTempPath(), "yanki-flow-tests", "search-" + Guid.NewGuid().ToString("N")) : null;

        // M4: an M4 flow gets a local folder as its file share, removed with the host (FlowFiles).
        string? shareDirectory = FlowFiles.CreateShare(fixture);

        var pauses = new FlowReplayPauses();
        var faults = new FlowFaults();
        var factory = new FlowApplicationFactory(this, fixture, pauses, faults, indexDirectory, shareDirectory);
        await BuildGate.WaitAsync();
        try
        {
            // Roles are fixed while the host builds (HostingPlan reads them before the container): the environment
            // variable is set for this build only, under the gate every host of this process builds behind.
            Environment.SetEnvironmentVariable("YANKI_Node__Roles", search ? SearchRoles : DefaultRoles);

            // Builds and starts the host; the migration runs here.
            _ = factory.Server;
        }
        catch
        {
            await factory.DisposeAsync();
            DeleteIndex(indexDirectory);
            DeleteIndex(shareDirectory);
            throw;
        }
        finally
        {
            Environment.SetEnvironmentVariable("YANKI_Node__Roles", DefaultRoles);
            BuildGate.Release();
        }

        return new ServerFlowHost(factory, Seeder, pauses, faults, indexDirectory, shareDirectory);
    }

    /// <summary>The roles of every flow host but a searching one: the default role is all, and its index would go under %ProgramData%.</summary>
    private const string DefaultRoles = "api,worker,push-relay";

    private const string SearchRoles = "api,worker,push-relay,search";

    private static readonly SemaphoreSlim BuildGate = new(1, 1);

    internal static void DeleteIndex(string? directory)
    {
        if (directory is null)
        {
            return;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // A file still held open by the closing index; the folder is under temp.
        }
        catch (UnauthorizedAccessException)
        {
            // As above.
        }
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
            Environment.SetEnvironmentVariable("YANKI_Node__Roles", DefaultRoles);

            // Never %ProgramData%: a host that takes the search role is given its own directory (PostConfigure).
            Environment.SetEnvironmentVariable("YANKI_Search__IndexDirectory", Path.Combine(Path.GetTempPath(), "yanki-flow-tests", "search-unused"));
            _environmentSet = true;
        }
    }

    private sealed class FlowApplicationFactory(
        ServerFlowHostBuilder owner, FlowFixture fixture, FlowReplayPauses pauses, FlowFaults faults, string? indexDirectory, string? shareDirectory)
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
                services.PostConfigure<RealtimeOptions>(o =>
                {
                    FlowLimits.Apply(fixture.Limits, o);

                    // docs/protocol.md "Koşucuların M3 sorumlulukları": every TeamUpdated goes at once (P20 ar).
                    o.TeamUpdatedWindowMs = 0;
                });
                services.PostConfigure<ChatOptions>(o => FlowLimits.Apply(fixture.Limits, o));
                services.PostConfigure<TeamsOptions>(o => FlowLimits.Apply(fixture.Limits, o));
                if (indexDirectory is not null)
                {
                    services.PostConfigure<SearchOptions>(o =>
                    {
                        o.IndexDirectory = indexDirectory;

                        // A message is settled a moment after its commit instead of ten seconds (index-sync waits for it).
                        o.FeedMarginMs = 100;
                    });
                }

                // M4: the share of a level-4 flow; no check job worker (verdicts come from scan-settle only); for a flow
                // that sets the file policy, a Welcome that reads the policy without the announcement's snapshot.
                FlowFiles.Configure(services, shareDirectory);

                // M5 ("M5 ekleri"): the fake media node, the ring clock's hook and the push knobs of a level-5 flow (FlowCalls).
                FlowCalls.Configure(services, fixture);
                if (fixture.Steps.Any(s => s is { Dir: "server-action", Action: "file-policy" }))
                {
                    FlowFiles.ConfigurePolicyWithoutSnapshot(services);
                }

                services.AddSingleton<IReplayPausePoints>(pauses);

                // T14: the node announces the flow's own level, so a frozen flow keeps its bytes when the default moves. A flow
                // of the build's own level (M4 since m4-level4; M2 and v1 flows, which name none) runs on the product's
                // registration, without this seam.
                int announced = FlowServerSupport.AnnouncedLevel(fixture);
                if (announced != NodeFeatureLevel.Current)
                {
                    services.RemoveAll<NodeFeatureLevel>();
                    services.AddSingleton(new NodeFeatureLevel(announced));
                }

                // The fault decorators only for a flow that arms one: every other flow runs on the product's services alone.
                if (fixture.Steps.Any(s => s is { Dir: "server-action", Action: "unavailable-next" or "lose-next-live" }))
                {
                    faults.Install(services);
                }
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

    private readonly string? _indexDirectory;
    private readonly string? _shareDirectory;
    private bool _policyWritten;

    internal ServerFlowHost(WebApplicationFactory<Program> factory, IFlowSeeder seeder, FlowReplayPauses pauses, FlowFaults faults, string? indexDirectory, string? shareDirectory = null)
    {
        _shareDirectory = shareDirectory;
        _factory = factory;
        _seeder = seeder;
        _indexDirectory = indexDirectory;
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

    public Task<RealtimeTestClient> ConnectAsync(CancellationToken cancellationToken) => ConnectFromAsync(null, cancellationToken);

    /// <summary>Opens a WebSocket whose transport reports <paramref name="remoteAddress"/> as the client's address.</summary>
    public async Task<RealtimeTestClient> ConnectFromAsync(System.Net.IPAddress? remoteAddress, CancellationToken cancellationToken)
    {
        WebSocketClient client = _factory.Server.CreateWebSocketClient();
        if (remoteAddress is not null)
        {
            client.ConfigureRequest = request => request.HttpContext.Connection.RemoteIpAddress = remoteAddress;
        }

        System.Net.WebSockets.WebSocket socket = await client.ConnectAsync(new Uri("ws://localhost/ws"), cancellationToken);
        return new RealtimeTestClient(socket);
    }

    public HttpClient CreateHttpClient() => _factory.CreateClient();

    public Task DrainAsync(CancellationToken cancellationToken) =>
        _factory.Services.GetRequiredService<IDrainCoordinator>().BeginDrainAsync(TimeSpan.FromSeconds(10), cancellationToken);

    public Task RevokeSessionAsync(Guid connectionId, CancellationToken cancellationToken) =>
        FlowHostActions.RevokeAsync(_factory.Services, connectionId);

    public Task IndexSyncAsync(CancellationToken cancellationToken) =>
        _indexDirectory is null
            ? throw new InvalidOperationException("This host has no search role (the flow has no index-sync step).")
            : FlowIndexSync.WaitAsync(_factory.Services, _indexDirectory, cancellationToken);

    // M4 (docs/protocol.md "M4 ekleri"): the verdicts through the product's verdict seam (FlowFiles).
    public Task ScanSettleAsync(string verdict, CancellationToken cancellationToken) =>
        FlowFiles.SettleAsync(_factory.Services, verdict, cancellationToken);

    // M4 (docs/protocol.md "M4 ekleri"): the policy row written, the reader's cache dropped (FlowFiles).
    public async Task SetUnscannedDownloadAllowedAsync(bool allowed, CancellationToken cancellationToken)
    {
        _policyWritten = true;
        await FlowFiles.SetUnscannedDownloadAllowedAsync(_factory.Services, allowed, cancellationToken);
    }

    // M5 (docs/protocol.md "M5 ekleri"): the ring's deadline and the media node's events through FlowCalls' hooks.
    public Task RingExpireAsync(Guid? callId, CancellationToken cancellationToken) =>
        FlowCalls.RingExpireAsync(_factory.Services, callId, cancellationToken);

    public Task MediaEventAsync(string mediaEvent, Guid callId, Guid? userId, CancellationToken cancellationToken) =>
        FlowCalls.MediaEventAsync(_factory.Services, mediaEvent, callId, userId, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        // The class's flows share one database: a flow that wrote the policy row leaves the default policy behind.
        if (_policyWritten)
        {
            await FlowFiles.RemovePolicyAsync(_factory.Services, CancellationToken.None);
        }

        await _factory.DisposeAsync();
        ServerFlowHostBuilder.DeleteIndex(_indexDirectory);
        ServerFlowHostBuilder.DeleteIndex(_shareDirectory);
    }
}
