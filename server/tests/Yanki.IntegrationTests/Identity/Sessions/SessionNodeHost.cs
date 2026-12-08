using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Host;
using Yanki.Server;
using Yanki.Server.Hosting;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Identity.Sessions;

/// <summary>
/// One Yanki node in memory: the real composition (<c>YankiHostFactory</c> + <c>Modules</c>, the
/// sequence of <c>serve</c>) on a test server, as a production node without development tokens, on a
/// database the caller already migrated. Two of these on one database are two nodes of a cluster.
/// </summary>
internal sealed class SessionNodeHost : IAsyncDisposable
{
    /// <summary>The public url every test node is configured with; its origin is the cookie allow-list.</summary>
    public const string PublicUrl = "https://yanki.test";

    /// <summary>How long a node may take to become ready: its first end poll, then its first request.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    private readonly WebApplication _app;
    private readonly string _dataDirectory;

    static SessionNodeHost() => YankiTestEnvironment.Ensure();

    private SessionNodeHost(WebApplication app, string dataDirectory)
    {
        _app = app;
        _dataDirectory = dataDirectory;
    }

    public IServiceProvider Services => _app.Services;

    public TestServer Server => _app.GetTestServer();

    public T Resolve<T>()
        where T : notnull => _app.Services.GetRequiredService<T>();

    public static async Task<SessionNodeHost> StartAsync(
        string connectionString,
        IEnumerable<string>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        Action<WebApplication>? configureApp = null)
    {
        string dataDirectory = Path.Combine(Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dataDirectory);

        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: null,
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                $"Yanki:Database:ConnectionString={connectionString}",
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Realtime:AllowDevTokens=false",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Server:Certificate:Source=DevCert",
                $"Yanki:Server:PublicUrl={PublicUrl}",
                .. settings ?? [],
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = dataDirectory,
        };

        WebApplicationBuilder builder = YankiHostFactory.CreateBuilder(arguments);
        builder.WebHost.UseTestServer();
        Modules.AddModules(builder);
        configureServices?.Invoke(builder.Services);

        WebApplication app = builder.Build();
        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);
        configureApp?.Invoke(app);
        await app.StartAsync();

        // A node accepts no session from SQL before its first end poll; wait for it like a load
        // balancer waits for a new node, so the tests do not race it.
        var cache = app.Services.GetRequiredService<Yanki.Identity.Sessions.SessionCache>();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!cache.PollSucceededOnce)
        {
            if (waited.Elapsed > StartLimit)
            {
                throw new TimeoutException("The node's first session end poll did not succeed within 30 s.");
            }

            await Task.Delay(10);
        }

        // A node's first request builds its routing (every endpoint's request delegate): hundreds of
        // milliseconds of the node's start, not of the request a test is about, and many times that on a
        // busy CI runner. A load balancer's first probe pays it in production; this one pays it here, so a
        // test's time limit covers only its own requests.
        using (var probeLimit = new CancellationTokenSource(StartLimit))
        using (HttpClient probe = app.GetTestServer().CreateClient())
        using (HttpResponseMessage live = await probe.GetAsync(new Uri(Yanki.Server.Endpoints.YankiEndpoints.LivenessPath, UriKind.Relative), probeLimit.Token))
        {
            live.EnsureSuccessStatusCode();
        }

        return new SessionNodeHost(app, dataDirectory);
    }

    /// <summary>Opens a WebSocket to <c>/ws</c>, optionally with a session cookie and an Origin.</summary>
    public async Task<RealtimeTestClient> ConnectAsync(CancellationToken cancellationToken, string? cookie = null, string? origin = null)
    {
        WebSocketClient client = Server.CreateWebSocketClient();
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

        return new RealtimeTestClient(await client.ConnectAsync(new Uri("ws://localhost/ws"), cancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        try
        {
            System.IO.Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory is harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }
}
