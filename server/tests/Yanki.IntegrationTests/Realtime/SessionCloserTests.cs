using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Protocol;
using Yanki.Realtime.Sessions;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Realtime;

/// <summary>
/// What <see cref="ISessionConnectionCloser"/> promises (docs/protocol.md "Oturumun sona ermesi"):
/// only the ended session's connections close, with an Error that carries no rid, and a session that
/// ends while a handshake is authenticating it never gets a live connection.
/// </summary>
public sealed class SessionCloserTests
{
    [Fact]
    public async Task Closing_a_session_closes_only_its_connections_with_an_error_without_rid()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using RealtimeTestHost host = await RealtimeTestHost.StartAsync(
            configureServices: static services => services.AddYankiRealtimeSessionCloser());

        // The dev authenticator gives every Hello its own session; same user on purpose.
        await using RealtimeTestClient ended = await host.ConnectAsync(cts.Token);
        await ended.HandshakeAsync("dev:u1", cts.Token);
        await using RealtimeTestClient survivor = await host.ConnectAsync(cts.Token);
        await survivor.HandshakeAsync("dev:u1", cts.Token);

        IReadOnlyList<ClientConnection> connections = host.Registry.Snapshot();
        Assert.Equal(2, connections.Count);
        Guid endedSession = connections.OrderBy(c => c.ConnectedAt).First().Principal!.SessionId;

        int closed = host.Services.GetRequiredService<ISessionConnectionCloser>()
            .CloseSessions(new HashSet<Guid> { endedSession }, SessionEndReason.Revoked);
        Assert.Equal(1, closed);

        ServerFrame error = await ended.ExpectFrameAsync(cts.Token);
        Assert.Equal(ErrorCode.Unauthenticated, error.Error.Code);
        Assert.Equal(string.Empty, error.Error.Rid);
        ServerMessage close = await ended.ExpectCloseAsync(cts.Token);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, close.CloseStatus);

        await survivor.SendAsync(new ClientFrame { Ping = new Ping { Ts = 42 } }, cts.Token);
        ServerFrame pong = await survivor.ExpectFrameAsync(cts.Token);
        Assert.Equal(ServerFrame.BodyOneofCase.Pong, pong.BodyCase);
    }

    [Fact]
    public async Task A_session_that_ends_while_its_handshake_authenticates_gets_no_live_connection()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        var authenticator = new GatedSessionAuthenticator();
        await using RealtimeTestHost host = await RealtimeTestHost.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton<ISessionAuthenticator>(authenticator);
                services.AddYankiRealtimeSessionCloser();
            });

        await using RealtimeTestClient client = await host.ConnectAsync(cts.Token);
        await client.SendAsync(RealtimeTestClient.HelloFrame("any", rid: Guid.CreateVersion7().ToString("D")), cts.Token);

        // The authenticator has looked the session up and is about to return it; the revocation
        // poll runs now. The connection has no principal yet, so the scan cannot close it.
        await authenticator.Entered.WaitAsync(cts.Token);
        int closed = host.Services.GetRequiredService<ISessionConnectionCloser>()
            .CloseSessions(new HashSet<Guid> { GatedSessionAuthenticator.SessionId }, SessionEndReason.Revoked);
        Assert.Equal(0, closed);

        authenticator.Release();

        ServerFrame frame = await client.ExpectFrameAsync(cts.Token);
        Assert.Equal(ServerFrame.BodyOneofCase.Error, frame.BodyCase);
        Assert.Equal(ErrorCode.Unauthenticated, frame.Error.Code);
        ServerMessage close = await client.ExpectCloseAsync(cts.Token);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, close.CloseStatus);
        await host.WaitForRegistryAsync(0, cts.Token);
    }

    /// <summary>Accepts every token as one fixed session, but only once the test releases it.</summary>
    private sealed class GatedSessionAuthenticator : ISessionAuthenticator
    {
        public static readonly Guid SessionId = Guid.CreateVersion7();

        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public async ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new SessionPrincipal(SessionId, Guid.CreateVersion7(), "yanki.test", null, "gated", IsOrgAdmin: false);
        }
    }
}
