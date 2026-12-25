using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Calls;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Host;
using Yanki.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;

namespace Yanki.IntegrationTests.Media;

/// <summary>
/// The second witness beside the fake (m5-livekit): the real LiveKit 1.14.0 Windows binary, started as a plain child
/// process bound to loopback only (docs/spike-media.md §1: ICE/TCP off, TURN off), with a key made for the run, against a
/// composed api node. It runs only where <c>YANKI_LIVEKIT_SERVER</c> names a <c>livekit-server.exe</c> whose SHA-256 the
/// runner checked against the vendor's published checksum; elsewhere it is skipped. No WebRTC: the joins are signalling
/// joins (enough for the token, the webhook, the duplicate identity and the revocation).
/// </summary>
public sealed class LiveKitRealServerTests : IAsyncLifetime
{
    private const string Variable = "YANKI_LIVEKIT_SERVER";
    private const string NodeName = "media-real";
    private readonly string _work = Path.Combine(Path.GetTempPath(), "yanki-tests", "livekit-real-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly MediaNodeKey _key = new("APIreal" + Guid.NewGuid().ToString("N")[..8], Convert.ToHexString(Guid.NewGuid().ToByteArray()) + Convert.ToHexString(Guid.NewGuid().ToByteArray()));
    private readonly RecordingMediaEvents _events = new();
    private readonly InMemoryKeys _keys = new();
    private Process? _livekit;
    private WebApplication? _app;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_livekit is { HasExited: false })
        {
            _livekit.Kill(entireProcessTree: true);
            await _livekit.WaitForExitAsync();
        }

        _livekit?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        RoleHost.DeleteDataDirectory(_work);
    }

    [RealLiveKitFact]
    public async Task The_real_server_takes_our_tokens_and_listings_sends_webhooks_we_verify_and_refuses_a_removed_persons_tokens()
    {
        int port = RoleHost.FreePort();
        int udp = RoleHost.FreePort();
        _keys.Set(NodeName, _key);
        _app = RoleHost.Build(
            "api",
            _work,
            services =>
            {
                services.AddSingleton<IMediaNodeKeyStore>(_keys);
                services.AddSingleton<ICallStore>(new CallStoreStub());
                services.AddSingleton<IMediaEvents>(_events);
                services.AddYankiMedia();
            },
            [
                $"Yanki:Media:Nodes:0:Name={NodeName}",
                $"Yanki:Media:Nodes:0:Url=http://127.0.0.1:{port}",
                "Yanki:Server:PublicUrl=https://yanki.corp.example",
                "Yanki:Logging:MinimumLevel=Verbose",
            ]);
        await _app.StartAsync();
        Uri node = RoleHost.ClientAddress(_app);
        StartLiveKit(port, udp, new Uri(node, "/internal/livekit/webhook/" + NodeName));

        // Healthy by its probe once it answers with our key; every socket of it on loopback.
        MediaNodeProber prober = _app.Services.GetRequiredService<MediaNodeProber>();
        MediaNodeRegistry registry = _app.Services.GetRequiredService<MediaNodeRegistry>();
        for (int i = 0; i < 100 && !registry.IsHealthy(NodeName); i++)
        {
            await Task.Delay(100);
            await prober.ProbeAllAsync(CancellationToken.None);
        }

        Assert.True(registry.IsHealthy(NodeName));
        AssertLoopbackOnly(port, udp);

        // doctor: the key accepted, the version, the webhook's round trip through this node.
        IDoctorCheck doctor = _app.Services.GetServices<IDoctorCheck>().Single(c => c.Name == "media-nodes");
        DoctorResult result = await doctor.RunAsync(CancellationToken.None);
        Assert.True(result.Severity == DoctorSeverity.Ok, result.Message);
        Assert.Equal(LiveKitVersionProbe.PinnedVersion, result.Details![NodeName + ".version"]);
        Assert.Equal("received", result.Details[NodeName + ".webhook"]);

        // A seat's token joins (a signalling join: LiveKit sends participant_joined only once a client's media is active,
        // so no join event is expected here; the order of a duplicate identity's events is the laboratory's, §1.9). The
        // listing shows the connection with its session; a second connection of the same identity replaces it.
        IMediaRooms rooms = _app.Services.GetRequiredService<IMediaRooms>();
        var call = Guid.NewGuid();
        var person = Guid.NewGuid();
        MediaRoomRef room = (await rooms.CreateRoomAsync(call, null, CancellationToken.None))!;
        MediaSeat first = await rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), CancellationToken.None);
        MediaSeat viewer = await rooms.IssueSeatAsync(room, Guid.NewGuid(), MediaGrants.For(CallParticipantRole.Viewer), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, await ValidateAsync(port, viewer.Token));
        using ClientWebSocket one = await JoinAsync(port, first.Token);
        MediaParticipantListing listed = await ListedAsync(rooms, call, person, previous: null);
        MediaSeat second = await rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), CancellationToken.None);
        using ClientWebSocket two = await JoinAsync(port, second.Token);
        MediaParticipantListing relisted = await ListedAsync(rooms, call, person, previous: listed.MediaSessionId);
        Assert.NotEqual(listed.MediaSessionId, relisted.MediaSessionId);

        // Removed: both tokens the person holds are refused from now on.
        await rooms.RemoveParticipantAsync(room, person, CancellationToken.None);
        Assert.Equal(HttpStatusCode.Unauthorized, await ValidateAsync(port, first.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, await ValidateAsync(port, second.Token));

        // The room's end reaches the call code with the room's own id.
        await rooms.DeleteRoomAsync(room, CancellationToken.None);
        await _events.WaitAsync(e => e.Kind == "finished" && e.Source.RoomId == room.RoomId);

        // No line of the node's log carries a token, the key or its secret.
        await _app.StopAsync();
        string log = string.Join('\n', Directory.GetFiles(Path.Combine(_work, "logs")).Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));
        foreach (string secret in (string[])[first.Token, second.Token, viewer.Token, _key.ApiKey, _key.ApiSecret])
        {
            Assert.DoesNotContain(secret, log, StringComparison.Ordinal);
        }
    }

    private void StartLiveKit(int port, int udp, Uri webhook)
    {
        Directory.CreateDirectory(_work);
        string config = Path.Combine(_work, "livekit.yaml");
        File.WriteAllText(config, string.Create(CultureInfo.InvariantCulture, $"""
            port: {port}
            bind_addresses:
              - 127.0.0.1
            rtc:
              udp_port: {udp}
              tcp_port: 0
              node_ip: 127.0.0.1
              use_external_ip: false
              enable_loopback_candidate: true
              stun_servers:
                - 127.0.0.2:{udp}
              ips:
                includes:
                  - 127.0.0.1/32
            turn:
              enabled: false
            webhook:
              api_key: {_key.ApiKey}
              urls:
                - {webhook}
            token_revocation:
              enabled: true
            room:
              auto_create: false
              empty_timeout: 60
              departure_timeout: 15
            logging:
              level: info
            """));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable(Variable)!, ["--config", config])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.Environment["LIVEKIT_KEYS"] = _key.ApiKey + ": " + _key.ApiSecret;
        _livekit = Process.Start(start)!;
        _livekit.ErrorDataReceived += (_, _) => { };
        _livekit.OutputDataReceived += (_, _) => { };
        _livekit.BeginErrorReadLine();
        _livekit.BeginOutputReadLine();
    }

    private static void AssertLoopbackOnly(int port, int udp)
    {
        IPGlobalProperties properties = IPGlobalProperties.GetIPGlobalProperties();
        IPEndPoint[] tcp = [.. properties.GetActiveTcpListeners().Where(e => e.Port == port)];
        IPEndPoint[] udpEndpoints = [.. properties.GetActiveUdpListeners().Where(e => e.Port == udp)];
        Assert.NotEmpty(tcp);
        Assert.All(tcp, e => Assert.True(IPAddress.IsLoopback(e.Address), e.ToString()));
        Assert.All(udpEndpoints, e => Assert.True(IPAddress.IsLoopback(e.Address), e.ToString()));
    }

    private static async Task<MediaParticipantListing> ListedAsync(IMediaRooms rooms, Guid call, Guid person, string? previous)
    {
        for (int i = 0; i < 50; i++)
        {
            IReadOnlyList<MediaRoomListing> listing = await rooms.ListRoomsAsync(NodeName, CancellationToken.None);
            MediaParticipantListing? found = listing.Single(r => r.RoomName == MediaNames.RoomName(call)).Participants
                .SingleOrDefault(p => p.Identity == person.ToString("D") && p.MediaSessionId != previous);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("The participant was not listed.");
    }

    private static async Task<HttpStatusCode> ValidateAsync(int port, string token)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using HttpResponseMessage response = await client.GetAsync(
            new Uri($"http://127.0.0.1:{port}/rtc/validate?access_token={Uri.EscapeDataString(token)}"));
        return response.StatusCode;
    }

    private static async Task<ClientWebSocket> JoinAsync(int port, string token)
    {
        var socket = new ClientWebSocket();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/rtc?access_token={Uri.EscapeDataString(token)}&auto_subscribe=0&protocol=16"), limit.Token);
        byte[] buffer = new byte[64 * 1024];
        ValueWebSocketReceiveResult first = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
        Assert.NotEqual(WebSocketMessageType.Close, first.MessageType);
        return socket;
    }

    /// <summary>Runs only where <c>YANKI_LIVEKIT_SERVER</c> names the binary.</summary>
    private sealed class RealLiveKitFactAttribute : FactAttribute
    {
        public RealLiveKitFactAttribute()
        {
            string? path = Environment.GetEnvironmentVariable(Variable);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                Skip = $"{Variable} does not name a checked livekit-server.exe (the real LiveKit runs only where it may, K3).";
            }
        }
    }
}
