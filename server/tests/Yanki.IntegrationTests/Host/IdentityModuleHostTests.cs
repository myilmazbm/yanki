using System.Net;
using Microsoft.AspNetCore.TestHost;
using Yanki.Core.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Server;
using Yanki.Server.Hosting;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The identity module is wired in, but none of its areas registers anything yet: a production node
/// must behave exactly as in M0. It starts, serves the host endpoints through the new pipeline slots,
/// and refuses every <c>Hello</c> (docs/protocol.md, handshake step 3), whether the credential comes
/// from <c>Hello.token</c> or from the session cookie.
/// </summary>
public sealed class IdentityModuleHostTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N"));

    static IdentityModuleHostTests() => YankiTestEnvironment.Ensure();

    public IdentityModuleHostTests() => Directory.CreateDirectory(_dataDirectory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover empty temp directory is harmless.
        }
    }

    [Fact]
    public async Task Production_node_with_the_empty_identity_module_still_refuses_every_hello()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: null,
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                "Yanki:Realtime:AllowDevTokens=false",
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Server:Certificate:Source=DevCert",
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = _dataDirectory,
        };

        // ServeCommand's sequence on the in-memory test server, without the drain (it only slows
        // the stop down here).
        var builder = YankiHostFactory.CreateBuilder(arguments);
        builder.WebHost.UseTestServer();
        Modules.AddModules(builder);

        await using var app = builder.Build();
        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);
        await app.StartAsync(cts.Token);

        try
        {
            TestServer server = app.GetTestServer();

            using (HttpClient http = server.CreateClient())
            using (HttpResponseMessage ping = await http.GetAsync(new Uri("/api/v1/ping", UriKind.Relative), cts.Token))
            {
                Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
            }

            await AssertHelloRefusedAsync(server, token: "dev:u1", cookie: null, cts.Token);
            await AssertHelloRefusedAsync(server, token: string.Empty, cookie: "dev:u1", cts.Token);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    private static async Task AssertHelloRefusedAsync(TestServer server, string token, string? cookie, CancellationToken cancellationToken)
    {
        WebSocketClient client = server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Origin = "https://yanki.test";
            if (cookie is not null)
            {
                request.Headers.Cookie = $"{SessionCookie.Name}={cookie}";
            }
        };

        await using var test = new RealtimeTestClient(
            await client.ConnectAsync(new Uri("ws://localhost/ws"), cancellationToken));
        await test.SendAsync(RealtimeTestClient.HelloFrame(token, rid: Guid.CreateVersion7().ToString("D")), cancellationToken);

        ServerFrame frame = await test.ExpectFrameAsync(cancellationToken);
        Assert.Equal(ErrorCode.Unauthenticated, frame.Error.Code);
        ServerMessage close = await test.ExpectCloseAsync(cancellationToken);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, close.CloseStatus);
    }
}
