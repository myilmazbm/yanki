using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Configuration;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Realtime;

/// <summary>
/// What the realtime handshake hands to <see cref="ISessionAuthenticator"/> (decision K7,
/// docs/protocol.md "Uç nokta"): a non-empty <c>Hello.token</c> is a Bearer credential and the cookie
/// is ignored; an empty one falls back to the session cookie only when the upgrade's Origin is the
/// node's public origin. A refused cookie, like a Hello with nothing to authenticate, never reaches
/// the authenticator.
/// </summary>
public sealed class SessionCredentialTests
{
    private const string PublicOrigin = "https://yanki.test";

    [Fact]
    public async Task The_cookie_is_used_only_without_a_token_and_only_from_the_public_origin()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        var capture = new CapturingSessionAuthenticator();
        await using RealtimeTestHost host = await RealtimeTestHost.StartAsync(
            configureServices: services =>
            {
                services.AddSingleton<ISessionAuthenticator>(capture);
                services.Configure<ServerOptions>(o => o.PublicUrl = PublicOrigin);
            });

        // Each line: what the client presents, then what the authenticator must have seen (null = not called).
        await RejectedHelloAsync(host, token: "bearer-token", cookie: "cookie-token", origin: "https://evil.example", cts.Token);
        Assert.Equal(new SessionCredential("bearer-token", SessionCredentialKind.Bearer), capture.Next());

        await RejectedHelloAsync(host, token: string.Empty, cookie: "cookie-token", origin: PublicOrigin, cts.Token);
        Assert.Equal(new SessionCredential("cookie-token", SessionCredentialKind.Cookie), capture.Next());

        await RejectedHelloAsync(host, token: string.Empty, cookie: "cookie-token", origin: "https://evil.example", cts.Token);
        Assert.Null(capture.Next());

        await RejectedHelloAsync(host, token: string.Empty, cookie: "cookie-token", origin: "null", cts.Token);
        Assert.Null(capture.Next());

        // A non-browser client presenting the cookie without an Origin.
        await RejectedHelloAsync(host, token: string.Empty, cookie: "cookie-token", origin: null, cts.Token);
        Assert.Null(capture.Next());

        // No token and no cookie: refused the same way as a refused cookie, without the authenticator.
        await RejectedHelloAsync(host, token: string.Empty, cookie: null, origin: PublicOrigin, cts.Token);
        Assert.Null(capture.Next());

        // The record never prints the token, so a credential in a failing assertion leaks nothing.
        Assert.DoesNotContain("cookie-token", SessionCredential.Cookie("cookie-token").ToString(), StringComparison.Ordinal);
    }

    private static async Task RejectedHelloAsync(
        RealtimeTestHost host,
        string token,
        string? cookie,
        string? origin,
        CancellationToken cancellationToken)
    {
        var server = (TestServer)host.Services.GetRequiredService<IServer>();
        WebSocketClient client = server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            if (origin is not null)
            {
                request.Headers.Origin = origin;
            }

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

        /// <summary>The next credential seen since the last call, or null when the authenticator was not called.</summary>
        public SessionCredential? Next() => _seen.TryDequeue(out SessionCredential credential) ? credential : null;

        public ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken)
        {
            _seen.Enqueue(credential);
            return ValueTask.FromResult<SessionPrincipal?>(null);
        }
    }
}
