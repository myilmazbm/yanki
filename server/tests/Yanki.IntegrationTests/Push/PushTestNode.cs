using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Push;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.Protocol.V1;
using Yanki.Push.Sender;
using Yanki.Server;
using Yanki.Server.Hosting;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// A node composed as <c>yanki serve</c> composes it (every module, real SQL, real WebSockets on loopback), with push on or
/// off, the test's push transport in place of the relay's client, and a key pair made for the test.
/// </summary>
internal sealed class PushTestNode : IAsyncDisposable
{
    /// <summary>The allow-list of every test node.</summary>
    public const string AllowedHost = "push.example.net";

    private readonly string _directory;

    private PushTestNode(WebApplication app, string directory)
    {
        App = app;
        _directory = directory;
    }

    public WebApplication App { get; }

    public static async Task<PushTestNode> StartAsync(YankiDatabaseFixture fixture, string roles, bool pushOn, IPushTransport transport, IWebPushKeyStore keys)
    {
        string directory = Path.Combine(Path.GetTempPath(), "yanki-tests", "push-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: roles,
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                $"Yanki:Database:ConnectionString={fixture.ConnectionString}",
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Database:CommandTimeoutSeconds=30",
                $"Yanki:Node:Id=push-{Guid.NewGuid().ToString("N")[..8]}",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Server:Certificate:Source=DevCert",
                "Yanki:Server:DrainSeconds=0",
                "Yanki:Realtime:AllowDevTokens=false",
                "Yanki:Logging:Console=false",
                "Yanki:Logging:EventLog=false",
                "Yanki:Logging:MinimumLevel=Warning",
                $"Yanki:Logging:Directory={Path.Combine(directory, "logs")}",
                $"Yanki:Search:IndexDirectory={Path.Combine(directory, "search")}",
                $"Yanki:Push:Enabled={(pushOn ? "true" : "false")}",
                $"Yanki:Push:AllowedHosts:0={AllowedHost}",
                "Yanki:Push:Subject=mailto:push-admin@corp.example",
                "Yanki:Push:Relay:Url=https://relay.corp.example:9445",
                $"Yanki:Push:Relay:AllowedThumbprints:0={new string('A', 40)}",
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = directory,
        };

        WebApplicationBuilder builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        builder.Services.RemoveAll<IWebPushKeyStore>();
        builder.Services.AddSingleton(keys);
        builder.Services.AddSingleton(transport);
        builder.Services.AddHostedService<DrainHostedService>();

        WebApplication app = builder.Build();
        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);
        await app.StartAsync();
        return new PushTestNode(app, directory);
    }

    public async Task<IssuedSession> IssueAsync(Guid userId, CancellationToken ct) =>
        await App.Services.GetRequiredService<ISessionIssuer>().IssueAsync(
            new SessionIssueRequest(userId, Yanki.Core.Domain.SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null), ct);

    public async Task<RealtimeTestClient> ConnectAsync(string token, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new UriBuilder(RoleHost.ClientAddress(App)) { Scheme = "ws", Path = "/ws" }.Uri, ct);
        var client = new RealtimeTestClient(socket);
        await client.HandshakeAsync(token, ct);
        return client;
    }

    public HttpClient Http(string token)
    {
        var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(App) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(CancellationToken.None);
        await App.DisposeAsync();
        RoleHost.DeleteDataDirectory(_directory);
    }

    /// <summary>Sends a text message and returns its id once acknowledged.</summary>
    public static async Task<Guid> SendAsync(RealtimeTestClient client, Guid conversation, CancellationToken ct, Mentions? mentions = null, string body = "push test")
    {
        string rid = Guid.NewGuid().ToString("D");
        var send = new SendMessage { ConversationId = conversation.ToString("D"), ClientMsgId = Guid.NewGuid().ToString("D"), Body = body };
        if (mentions is not null)
        {
            send.Mentions = mentions;
        }

        await client.SendAsync(new ClientFrame { Rid = rid, SendMessage = send }, ct);
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            if (frame.BodyCase == ServerFrame.BodyOneofCase.Error && frame.Error.Rid == rid)
            {
                throw new InvalidOperationException($"The send was refused: {frame.Error}");
            }

            if (frame.BodyCase == ServerFrame.BodyOneofCase.Ack && frame.Ack.Rid == rid)
            {
                return Guid.Parse(frame.Ack.Id);
            }
        }
    }

    public static async Task ExecuteAsync(YankiDatabaseFixture fixture, string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>A browser's push subscription: its keys (so a test can open what it was sent) and its address.</summary>
internal sealed class TestBrowser : IDisposable
{
    private static readonly string Run = Guid.NewGuid().ToString("N")[..12];

    public TestBrowser(string name)
    {
        Endpoint = $"https://fcm.{PushTestNode.AllowedHost}/s/{Run}-{name}";
        ECParameters q = Key.ExportParameters(false);
        P256dh = [4, .. q.Q.X!, .. q.Q.Y!];
    }

    public ECDiffieHellman Key { get; } = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public byte[] Auth { get; } = RandomNumberGenerator.GetBytes(16);

    public byte[] P256dh { get; }

    public string Endpoint { get; }

    /// <summary>The body of <c>PUT /api/v1/push/web</c>.</summary>
    public object Body => new
    {
        endpoint = Endpoint,
        p256dh = System.Buffers.Text.Base64Url.EncodeToString(P256dh),
        auth = System.Buffers.Text.Base64Url.EncodeToString(Auth),
    };

    /// <summary>The payloads the fake received for this browser, opened with its key.</summary>
    public List<(JsonElement Payload, DateTimeOffset At)> Received(FakePushService service)
    {
        var list = new List<(JsonElement, DateTimeOffset)>();
        foreach (FakePushRecord record in service.Records.Where(r => r.Target.AbsoluteUri == Endpoint))
        {
            byte[] opened = WebPushEncryption.Decrypt(record.Body, Key, Auth) ?? throw new InvalidOperationException("A push did not open.");
            list.Add((JsonDocument.Parse(opened).RootElement.Clone(), record.ReceivedAt));
        }

        return list;
    }

    public bool Got(FakePushService service, string kind, string idName, Guid id) =>
        Received(service).Any(r => r.Payload.GetProperty("kind").GetString() == kind
            && r.Payload.TryGetProperty(idName, out JsonElement value) && value.GetString() == id.ToString("D"));

    public void Dispose() => Key.Dispose();
}
