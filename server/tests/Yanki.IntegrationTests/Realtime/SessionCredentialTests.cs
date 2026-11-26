using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Realtime;

/// <summary>
/// What the realtime handshake hands to <see cref="ISessionAuthenticator"/> (decision K7,
/// docs/protocol.md "Uç nokta"): a non-empty <c>Hello.token</c> is a Bearer credential, an empty one
/// falls back to the session cookie, and the upgrade's <c>Origin</c> travels with both.
/// </summary>
public sealed class SessionCredentialTests
{
    private const string Origin = "https://yanki.test";

    [Fact]
    public async Task Hello_token_is_a_bearer_credential_and_an_empty_token_falls_back_to_the_session_cookie()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        var capture = new CapturingSessionAuthenticator();
        await using RealtimeTestHost host = await RealtimeTestHost.StartAsync(
            configureServices: services => services.AddSingleton<ISessionAuthenticator>(capture));

        await RejectedHelloAsync(host, token: "bearer-token", cookie: "cookie-token", cts.Token);
        await RejectedHelloAsync(host, token: string.Empty, cookie: "cookie-token", cts.Token);
        await RejectedHelloAsync(host, token: string.Empty, cookie: null, cts.Token);

        Assert.Equal(
            [
                new SessionCredential("bearer-token", SessionCredentialKind.Bearer, Origin),
                new SessionCredential("cookie-token", SessionCredentialKind.Cookie, Origin),
                new SessionCredential(string.Empty, SessionCredentialKind.Bearer, Origin),
            ],
            capture.Seen);

        // The record never prints the token, so a credential in a failing assertion leaks nothing.
        Assert.DoesNotContain("cookie-token", capture.Seen.ElementAt(1).ToString(), StringComparison.Ordinal);
    }

    private static async Task RejectedHelloAsync(RealtimeTestHost host, string token, string? cookie, CancellationToken cancellationToken)
    {
        var server = (TestServer)host.Services.GetRequiredService<IServer>();
        WebSocketClient client = server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Origin = Origin;
            if (cookie is not null)
            {
                request.Headers.Cookie = $"{SessionCookie.Name}={cookie}";
            }
        };

        await using var test = new RealtimeTestClient(
            await client.ConnectAsync(new Uri($"http://localhost{host.Path}"), cancellationToken));
        await test.SendAsync(RealtimeTestClient.HelloFrame(token, rid: Guid.CreateVersion7().ToString("D")), cancellationToken);

        ServerFrame frame = await test.ExpectFrameAsync(cancellationToken);
        Assert.Equal(ErrorCode.Unauthenticated, frame.Error.Code);
        ServerMessage close = await test.ExpectCloseAsync(cancellationToken);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, close.CloseStatus);
    }

    /// <summary>Records every credential and rejects it.</summary>
    private sealed class CapturingSessionAuthenticator : ISessionAuthenticator
    {
        private readonly ConcurrentQueue<SessionCredential> _seen = new();

        public IReadOnlyCollection<SessionCredential> Seen => _seen;

        public ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken)
        {
            _seen.Enqueue(credential);
            return ValueTask.FromResult<SessionPrincipal?>(null);
        }
    }
}
