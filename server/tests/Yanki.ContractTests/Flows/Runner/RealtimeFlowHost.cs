using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Configuration;
using Yanki.Core.Sessions;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Realtime.Sessions;
using Yanki.Testing.Realtime;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// The realtime module alone (<see cref="RealtimeTestHost"/>) with development tokens: enough for the v1
/// session flows and anything else that needs no SQL. A seed with conversations cannot be applied here.
/// </summary>
internal sealed class RealtimeFlowHost : IFlowHost
{
    private readonly RealtimeTestHost _host;

    private RealtimeFlowHost(RealtimeTestHost host, FlowReplayPauses pauses)
    {
        _host = host;
        Pauses = pauses;
    }

    public FlowReplayPauses Pauses { get; }

    /// <summary>Not installed: this host has no data layer to fail and no fault hooks.</summary>
    public FlowFaults Faults { get; } = new();

    public static async Task<IFlowHost> StartAsync(FlowFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        var pauses = new FlowReplayPauses();
        RealtimeTestHost host = await RealtimeTestHost.StartAsync(
            configureOptions: o => FlowLimits.Apply(fixture.Limits, o),
            configureServices: services =>
            {
                services.AddYankiRealtimeSessionCloser();
                services.AddSingleton<IReplayPausePoints>(pauses);
                services.PostConfigure<ChatOptions>(o => FlowLimits.Apply(fixture.Limits, o));
            });
        return new RealtimeFlowHost(host, pauses);
    }

    public Task<FlowWorld> PrepareAsync(FlowFixture fixture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        if (fixture.Seed.Conversations.Count > 0)
        {
            throw new NotSupportedException($"{fixture.Name}: the realtime-only host cannot seed conversations; run it on a SQL-backed host.");
        }

        var world = new FlowWorld();
        foreach (string user in fixture.Seed.Users)
        {
            world.Users[user] = DevTokenSessionAuthenticator.DeriveUserId(user);
        }

        foreach ((string actor, string? user) in fixture.Actors)
        {
            world.Tokens[actor] = DevTokenSessionAuthenticator.TokenPrefix + (user ?? actor);
        }

        return Task.FromResult(world);
    }

    public Task<RealtimeTestClient> ConnectAsync(CancellationToken cancellationToken) => _host.ConnectAsync(cancellationToken);

    public HttpClient CreateHttpClient() => _host.CreateHttpClient();

    public Task DrainAsync(CancellationToken cancellationToken) => _host.Drain.BeginDrainAsync(TimeSpan.FromSeconds(10), cancellationToken);

    public Task RevokeSessionAsync(Guid connectionId, CancellationToken cancellationToken) =>
        FlowHostActions.RevokeAsync(_host.Services, connectionId);

    public Task IndexSyncAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException("The realtime-only host has no search index; index-sync runs on the SQL-backed host.");

    public Task ScanSettleAsync(string verdict, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The realtime-only host has no uploads; scan-settle runs on the SQL-backed host.");

    public Task SetUnscannedDownloadAllowedAsync(bool allowed, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The realtime-only host has no file policy; file-policy runs on the SQL-backed host.");

    public Task RingExpireAsync(Guid? callId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The realtime-only host has no calls; ring-expire runs on the SQL-backed host.");

    public Task MediaEventAsync(string mediaEvent, Guid callId, Guid? userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The realtime-only host has no calls; media-event runs on the SQL-backed host.");

    public ValueTask DisposeAsync() => _host.DisposeAsync();
}

/// <summary>Shared helper of the hosts: ends a connection's session the way the revocation poll does.</summary>
internal static class FlowHostActions
{
    public static Task RevokeAsync(IServiceProvider services, Guid connectionId)
    {
        var registry = services.GetRequiredService<IConnectionRegistry>();
        if (!registry.TryGet(connectionId, out ClientConnection? connection) || connection.Principal is not { } principal)
        {
            throw new InvalidOperationException("No authenticated connection with that id.");
        }

        int closed = services.GetRequiredService<ISessionConnectionCloser>()
            .CloseSessions(new HashSet<Guid> { principal.SessionId }, SessionEndReason.Revoked);
        Assert.True(closed >= 1);
        return Task.CompletedTask;
    }
}
