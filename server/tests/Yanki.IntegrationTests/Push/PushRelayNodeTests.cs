using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Push;
using Yanki.IntegrationTests.Host;
using Yanki.Push;
using Yanki.Push.Keys;
using Yanki.Push.Relay;
using Yanki.Push.Sender;
using Yanki.Realtime.Cluster;
using Yanki.Server.Diagnostics;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// The push relay as a node (T15 c) on real Kestrel endpoints on loopback: a relay-only process starts without SQL, its
/// port serves the relay's call only and only to an allowed inner node, the inner node's client maps what comes back,
/// and on a combined node the mesh port and the relay port keep their services apart. The push service is the loopback
/// stand-in; nothing reaches beyond 127.0.0.1.
/// </summary>
public sealed class PushRelayNodeTests : IAsyncLifetime
{
    private const string RelayPath = "/yanki.cluster.v1.PushRelayService/Send";
    private const string MeshPath = "/yanki.cluster.v1.MeshService/Stream";
    private const string SearchPath = "/yanki.cluster.v1.SearchService/Search";
    private const string PushHost = "db5p.notify.windows.com";

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "relay-" + Guid.NewGuid().ToString("N"));

    private readonly string _passwordVariable = "YANKI_TEST_RELAY_PFX_" + Guid.NewGuid().ToString("N");
    private readonly X509Certificate2 _relay = RoleHost.CreateNodeCertificate("CN=relay.corp.example");
    private readonly X509Certificate2 _inner = RoleHost.CreateNodeCertificate("CN=api-01.corp.example");
    private readonly X509Certificate2 _stranger = RoleHost.CreateNodeCertificate("CN=stranger.corp.example");

    private FakePushEndpoint _service = null!;
    private StandInEgress _egress = null!;
    private string _relayPfx = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dataDirectory);
        string password = Guid.NewGuid().ToString("N");
        _relayPfx = Path.Combine(_dataDirectory, "relay.pfx");
        await File.WriteAllBytesAsync(_relayPfx, _relay.Export(X509ContentType.Pfx, password));
        Environment.SetEnvironmentVariable(_passwordVariable, password);

        _service = await FakePushEndpoint.StartAsync();
        _egress = new StandInEgress(_service, new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            [PushHost] = [IPAddress.Loopback],
            ["notify.windows.com"] = [IPAddress.Loopback],
            [PushRelayDoctorCheck.DocumentedHosts["notify.windows.com"]] = [IPAddress.Loopback],
        });
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        _relay.Dispose();
        _inner.Dispose();
        _stranger.Dispose();
        Environment.SetEnvironmentVariable(_passwordVariable, null);
        RoleHost.DeleteDataDirectory(_dataDirectory);
    }

    [Fact]
    public async Task A_relay_only_node_starts_without_a_connection_string_and_opens_no_SQL_connection()
    {
        int port = RoleHost.FreePort();

        // No connection string at all: the node starts, says what it is, and /readyz looks at the drain only.
        await using (WebApplication app = BuildRelay(port, "Yanki:Database:ConnectionString="))
        {
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = RoleHost.ClientAddress(app) };
            using JsonDocument ready = JsonDocument.Parse(await Readiness.WaitAsync(http));
            Assert.Equal(
                [DrainingHealthCheck.Name],
                ready.RootElement.GetProperty("checks").EnumerateArray().Select(static c => c.GetProperty("name").GetString()));
            Assert.Null(app.Services.GetService<Yanki.Data.SqlConnectionSource>());
            Assert.Null(app.Services.GetService<Yanki.Core.Data.IClusterNodeRegistry>());
            Assert.DoesNotContain(
                app.Services.GetServices<IHostedService>(),
                static s => s.GetType().Assembly == typeof(Yanki.Data.SqlConnectionSource).Assembly || s is NodeRecordService);

            // Line 10 a: the relay holds no key. It resolves no Web Push key store and no key administration, and nothing
            // that protects secrets, so it needs no key ring in its configuration (none is given here).
            Assert.Null(app.Services.GetService<IWebPushKeyStore>());
            Assert.Null(app.Services.GetService<WebPushKeyAdministration>());
            Assert.Null(app.Services.GetService<Yanki.Core.Identity.ISecretProtector>());
            await app.StopAsync();
        }

        // A connection string that points at a trap: nothing the relay does (start, readiness, a relayed push, every
        // doctor row) opens a connection to it.
        using var trap = new TcpListener(IPAddress.Loopback, 0);
        trap.Start();
        int trapPort = ((IPEndPoint)trap.LocalEndpoint).Port;
        int accepted = 0;
        Task acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await trap.AcceptTcpClientAsync();
                    Interlocked.Increment(ref accepted);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // The trap closed.
            }
        });

        await using (WebApplication app = BuildRelay(
            port,
            $"Yanki:Database:ConnectionString=Server=tcp:127.0.0.1,{trapPort.ToString(CultureInfo.InvariantCulture)};Database=yanki;Integrated Security=true;Connect Timeout=2;Encrypt=false"))
        {
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = RoleHost.ClientAddress(app) };
            _ = await Readiness.WaitAsync(http);

            using PushRelayClient client = Client(port);
            Assert.Equal(PushDelivery.Answered(201), await client.SendAsync(Request($"https://{PushHost}/w/"), CancellationToken.None));

            IReadOnlyList<DoctorCheckOutcome> rows = await DoctorRunner.RunAsync(
                app.Services.GetServices<IDoctorCheck>(), TimeProvider.System, CancellationToken.None);
            Assert.DoesNotContain(rows, static r => r.Name is "sql" or "clock" or "keyring");
            DoctorCheckOutcome relayRow = Assert.Single(rows, static r => r.Name == "push-relay");
            Assert.NotEqual(DoctorSeverity.Error, relayRow.Result.Severity);

            // The row says that it reaches the internet, probes the documented push host under the default suffix (judged
            // as a push is, name included) and finds the relay port answering.
            IReadOnlyDictionary<string, string> details = relayRow.Result.Details!;
            Assert.Equal(PushRelayDoctorCheck.EgressNotice, details["egressProbe"]);
            Assert.StartsWith("probed at cloud.notify.windows.com: resolved and TLS handshake", details["egress notify.windows.com"], StringComparison.Ordinal);
            Assert.StartsWith("answers on 127.0.0.1:", details["listener"], StringComparison.Ordinal);
            await app.StopAsync();
        }

        trap.Stop();
        await acceptLoop;
        Assert.Equal(0, Volatile.Read(ref accepted));
    }

    [Fact]
    public async Task The_relay_port_serves_the_relay_call_only_to_an_allowed_inner_node_and_the_client_maps_every_outcome()
    {
        int port = RoleHost.FreePort();
        await using WebApplication app = BuildRelay(port);
        await app.StartAsync();
        var relay = new Uri($"https://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}");

        // The relay port with the inner node's certificate: no other cluster service, nothing of the host's.
        using (HttpClient inner = TlsClient(_inner, _relay.Thumbprint))
        {
            foreach (string path in new[] { MeshPath, SearchPath })
            {
                await AssertNotServedAsync(inner, new Uri(relay, path));
            }

            using HttpResponseMessage health = await inner.GetAsync(new Uri(relay, "/healthz"));
            Assert.Equal(HttpStatusCode.NotFound, health.StatusCode);
        }

        // The relay's call is not on the client port.
        using (var plain = new HttpClient { BaseAddress = RoleHost.ClientAddress(app) })
        {
            using HttpResponseMessage onClientPort = await plain.SendAsync(GrpcRequest(new Uri(RoleHost.ClientAddress(app), RelayPath)));
            Assert.Equal(HttpStatusCode.NotFound, onClientPort.StatusCode);
        }

        // A certificate that is not an allowed inner node, and none at all, get no answer.
        using (HttpClient stranger = TlsClient(_stranger, _relay.Thumbprint))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => stranger.SendAsync(GrpcRequest(new Uri(relay, RelayPath))));
        }

        using (HttpClient anonymous = TlsClient(certificate: null, _relay.Thumbprint))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => anonymous.SendAsync(GrpcRequest(new Uri(relay, RelayPath))));
        }

        // The inner node's client: the answer, the relay's own refusals, and its own failures.
        using (PushRelayClient client = Client(port, innerAllowedHosts: ["windows.com"]))
        {
            Assert.True((await client.ProbeAsync(CancellationToken.None)).Reached);

            _service.Answer = static context =>
            {
                context.Response.StatusCode = StatusCodes.Status410Gone;
                return Task.CompletedTask;
            };
            Assert.Equal(PushDelivery.Answered(410), await client.SendAsync(Request($"https://{PushHost}/w/"), CancellationToken.None));

            _service.Answer = static context =>
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.RetryAfter = "30";
                return Task.CompletedTask;
            };
            Assert.Equal(
                PushDelivery.Answered(503, TimeSpan.FromSeconds(30)),
                await client.SendAsync(Request($"https://{PushHost}/w/"), CancellationToken.None));

            _service.Answer = static context =>
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = "https://intranet.corp.example/";
                return Task.CompletedTask;
            };
            Assert.Equal(PushDelivery.Refused(PushRefusal.Redirect), await client.SendAsync(Request($"https://{PushHost}/w/"), CancellationToken.None));

            // Allowed by the inner node's list, not by the relay's: the relay decides.
            int seen = _service.Requests.Count;
            Assert.Equal(
                PushDelivery.Refused(PushRefusal.NotAllowed),
                await client.SendAsync(Request("https://client.wns.windows.com/w/"), CancellationToken.None));
            Assert.Equal(seen, _service.Requests.Count);

            // A deadline already past is not sent.
            Assert.Equal(
                PushDelivery.Refused(PushRefusal.Deadline),
                await client.SendAsync(Request($"https://{PushHost}/w/", DateTimeOffset.UtcNow.AddSeconds(-1)), CancellationToken.None));
        }

        // Not on the inner node's own list: refused before anything leaves the node.
        using (PushRelayClient client = Client(port))
        {
            Assert.Equal(
                PushDelivery.Refused(PushRefusal.NotAllowed),
                await client.SendAsync(Request("https://evilnotify.windows.com/w/"), CancellationToken.None));
        }

        // A relay whose certificate is not the pinned one, a relay that refuses this node, a relay that is not there.
        using (PushRelayClient unpinned = Client(port, relayThumbprint: _stranger.Thumbprint))
        {
            Assert.Equal(PushDelivery.Refused(PushRefusal.RelayUnreachable), await unpinned.SendAsync(Request($"https://{PushHost}/w/"), CancellationToken.None));
        }

        using (PushRelayClient refusedNode = Client(port, identity: _stranger))
        {
            Assert.Equal(PushDelivery.Refused(PushRefusal.RelayUnreachable), await refusedNode.SendAsync(Request($"https://{PushHost}/w/"), CancellationToken.None));
        }

        using (PushRelayClient absent = Client(RoleHost.FreePort()))
        {
            Assert.Equal(PushDelivery.Refused(PushRefusal.RelayUnreachable), await absent.SendAsync(Request($"https://{PushHost}/w/"), CancellationToken.None));
        }

        await app.StopAsync();
    }

    [Fact]
    public async Task On_a_combined_node_the_mesh_port_and_the_relay_port_keep_their_services_apart()
    {
        using X509Certificate2 peer = RoleHost.CreateNodeCertificate("CN=api-02.corp.example");
        string password = Guid.NewGuid().ToString("N");
        string meshPfx = Path.Combine(_dataDirectory, "mesh.pfx");
        await File.WriteAllBytesAsync(meshPfx, _inner.Export(X509ContentType.Pfx, password));
        string meshVariable = _passwordVariable + "_MESH";
        Environment.SetEnvironmentVariable(meshVariable, password);
        try
        {
            int relayPort = RoleHost.FreePort();
            int meshPort = RoleHost.FreePort();
            await using WebApplication app = RoleHost.Build(
                "api,push-relay",
                _dataDirectory,
                services => services.AddSingleton<PushRelayEgress>(_egress),
                [
                    .. RelaySettings(relayPort),
                    "Yanki:Cluster:Enabled=true",
                    $"Yanki:Cluster:MeshPort={meshPort.ToString(CultureInfo.InvariantCulture)}",
                    "Yanki:Cluster:Certificate:Source=Pfx",
                    $"Yanki:Cluster:Certificate:PfxPath={meshPfx}",
                    $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={meshVariable}",
                    $"Yanki:Cluster:AllowedPeerThumbprints:0={peer.Thumbprint}",

                    // This node would send through a relay with this identity: the mesh never accepts it.
                    $"Yanki:Push:Relay:AllowedThumbprints:0={_relay.Thumbprint}",
                ]);
            await app.StartAsync();
            var relay = new Uri($"https://127.0.0.1:{relayPort.ToString(CultureInfo.InvariantCulture)}");
            var mesh = new Uri($"https://127.0.0.1:{meshPort.ToString(CultureInfo.InvariantCulture)}");

            using (HttpClient inner = TlsClient(_inner, _relay.Thumbprint))
            {
                using HttpResponseMessage served = await inner.SendAsync(GrpcRequest(new Uri(relay, RelayPath)), HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.OK, served.StatusCode);
                foreach (string path in new[] { MeshPath, SearchPath })
                {
                    await AssertNotServedAsync(inner, new Uri(relay, path));
                }
            }

            using (HttpClient meshPeer = TlsClient(peer, _inner.Thumbprint))
            {
                await AssertNotServedAsync(meshPeer, new Uri(mesh, RelayPath));
            }

            // The relay's certificate is on no mesh list here (start-up refuses that on this node), so this refusal is the
            // allow-list's; the RelayIdentity verdict over a matching list is pinned by PushRelayRulesTests.
            using (HttpClient asRelay = TlsClient(_relay, _inner.Thumbprint))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => asRelay.SendAsync(GrpcRequest(new Uri(mesh, SearchPath))));
            }

            await app.StopAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(meshVariable, null);
        }
    }

    [Fact]
    public async Task An_api_node_sends_through_the_relay_unless_DirectSend_is_on()
    {
        // K4 and T15 c: with DirectSend off an inner node never sends to the internet itself. The relay client and the
        // direct sender are registered by two modules; this pins which one a real api node resolves.
        string password = Guid.NewGuid().ToString("N");
        string innerPfx = Path.Combine(_dataDirectory, "inner.pfx");
        await File.WriteAllBytesAsync(innerPfx, _inner.Export(X509ContentType.Pfx, password));
        string innerVariable = _passwordVariable + "_INNER";
        Environment.SetEnvironmentVariable(innerVariable, password);
        try
        {
            foreach (bool directSend in new[] { false, true })
            {
                await using WebApplication app = RoleHost.Build(
                    "api",
                    _dataDirectory,
                    "Yanki:Push:Enabled=true",
                    $"Yanki:Push:DirectSend={(directSend ? "true" : "false")}",
                    "Yanki:Push:AllowedHosts:0=notify.windows.com",
                    "Yanki:Push:Relay:Url=https://relay.corp.example:9445",
                    $"Yanki:Push:Relay:AllowedThumbprints:0={_relay.Thumbprint}",
                    "Yanki:Cluster:Certificate:Source=Pfx",
                    $"Yanki:Cluster:Certificate:PfxPath={innerPfx}",
                    $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={innerVariable}");

                // What the sender really sends with is the resolver's choice.
                PushTransportResolver resolver = app.Services.GetRequiredService<PushTransportResolver>();
                IPushTransport? transport = app.Services.GetService<IPushTransport>();
                if (directSend)
                {
                    Assert.Null(transport);
                    Assert.Equal(PushRoute.Direct, resolver.Route);
                    Assert.IsType<DirectPushTransport>(resolver.Resolve());
                }
                else
                {
                    Assert.IsType<PushRelayClient>(transport);
                    Assert.Single(app.Services.GetServices<IPushTransport>());
                    Assert.Equal(PushRoute.Relay, resolver.Route);
                    Assert.Same(transport, resolver.Resolve());
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(innerVariable, null);
        }
    }

    [Fact]
    public void The_start_asks_for_this_nodes_certificate_only_when_its_push_transport_is_the_relays_client()
    {
        // Push on, DirectSend off and no Yanki:Cluster:Certificate. A host that put a transport of its own in place of the
        // relay's client (the push tests, the flows' host) dials no relay and starts; the product's composition dials the
        // relay with that certificate and refuses to start without it, saying why.
        string[] settings =
        [
            "Yanki:Push:Enabled=true",
            "Yanki:Push:AllowedHosts:0=notify.windows.com",
            "Yanki:Push:Subject=mailto:push-admin@corp.example",
            "Yanki:Push:Relay:Url=https://relay.corp.example:9445",
            $"Yanki:Push:Relay:AllowedThumbprints:0={_relay.Thumbprint}",
        ];

        var own = new Yanki.Push.Sender.FakePushService();
        using (WebApplication app = RoleHost.Build(
            "api",
            _dataDirectory,
            services: null,
            servicesAfterModules: services => services.AddSingleton<IPushTransport>(own),
            settings))
        {
            Assert.Same(own, app.Services.GetService<IPushTransport>());
            Assert.False(PushRelayHosting.SendsThroughRelay(
                app.Services, app.Services.GetRequiredService<HostingPlan>(), app.Services.GetRequiredService<IOptions<PushOptions>>().Value));
        }

        YankiStartupException refused = Assert.Throws<YankiStartupException>(() => RoleHost.Build("api", _dataDirectory, settings));
        Assert.Contains("Yanki:Push:Enabled sends through the push relay, which knows this node by Yanki:Cluster:Certificate", refused.Message, StringComparison.Ordinal);

        // A transport built around the relay's client (a decorator) still dials the relay: the same refusal.
        YankiStartupException decorated = Assert.Throws<YankiStartupException>(() => RoleHost.Build(
            "api",
            _dataDirectory,
            services: null,
            servicesAfterModules: services => services.AddSingleton<IPushTransport>(
                static sp => new Decorator(sp.GetRequiredService<PushRelayClient>())),
            settings));
        Assert.Contains("Yanki:Push:Enabled sends through the push relay, which knows this node by Yanki:Cluster:Certificate", decorated.Message, StringComparison.Ordinal);
    }

    private WebApplication BuildRelay(int port, params string[] extra) =>
        RoleHost.Build(
            "push-relay",
            _dataDirectory,
            services => services.AddSingleton<PushRelayEgress>(_egress),
            [.. RelaySettings(port), .. extra]);

    private string[] RelaySettings(int port) =>
    [
        "Yanki:Push:AllowedHosts:0=notify.windows.com",
        $"Yanki:Push:Relay:Port={port.ToString(CultureInfo.InvariantCulture)}",
        "Yanki:Push:Relay:ListenAddress=127.0.0.1",
        "Yanki:Push:Relay:Certificate:Source=Pfx",
        $"Yanki:Push:Relay:Certificate:PfxPath={_relayPfx}",
        $"Yanki:Push:Relay:Certificate:PfxPasswordEnvVar={_passwordVariable}",
        $"Yanki:Push:Relay:AllowedClientThumbprints:0={_inner.Thumbprint}",
    ];

    private PushRelayClient Client(int port, string[]? innerAllowedHosts = null, string? relayThumbprint = null, X509Certificate2? identity = null)
    {
        var options = Options.Create(new PushOptions
        {
            Enabled = true,
            AllowedHosts = innerAllowedHosts ?? ["notify.windows.com"],
            Relay = new PushRelayOptions
            {
                Url = $"https://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}",
                AllowedThumbprints = [relayThumbprint ?? _relay.Thumbprint],
            },
        });
        return new PushRelayClient(
            options,
            new FixedCertificate(identity ?? _inner),
            new PushRelayPeerPolicies(options, TimeProvider.System),
            TimeProvider.System,
            NullLogger<PushRelayClient>.Instance);
    }

    private static PushRequest Request(string target, DateTimeOffset? deadline = null) =>
        new(
            new Uri(target),
            [new PushHeaderValue(PushHeader.Ttl, "60"), new PushHeaderValue(PushHeader.ContentEncoding, "aes128gcm")],
            new byte[] { 9, 8, 7 },
            deadline ?? DateTimeOffset.UtcNow.AddSeconds(10));

    /// <summary>
    /// The path is not served on that port: the port gate's 404, or, for a gRPC service the node does not map at all, the
    /// gRPC library's own "unimplemented" answer (grpc-status 12); never the service itself.
    /// </summary>
    private static async Task AssertNotServedAsync(HttpClient client, Uri uri)
    {
        using HttpResponseMessage response = await client.SendAsync(GrpcRequest(uri), HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        _ = await response.Content.ReadAsByteArrayAsync();
        string? status = response.Headers.TryGetValues("grpc-status", out IEnumerable<string>? values) ||
            response.TrailingHeaders.TryGetValues("grpc-status", out values)
            ? values.Single()
            : null;
        Assert.True(status == "12", $"{uri.AbsolutePath} was answered {(int)response.StatusCode} with grpc-status {status ?? "-"}.");
    }

    private static HttpRequestMessage GrpcRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new ByteArrayContent([]),
            Version = uri.Scheme == Uri.UriSchemeHttps ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.TryAddWithoutValidation("TE", "trailers");
        return request;
    }

    private static HttpClient TlsClient(X509Certificate2? certificate, string serverThumbprint)
    {
        var handler = new SocketsHttpHandler();
        if (certificate is not null)
        {
            handler.SslOptions.ClientCertificates = [certificate];
        }

        handler.SslOptions.RemoteCertificateValidationCallback = (_, presented, _, _) =>
            presented is not null && string.Equals(presented.GetCertHashString(), serverThumbprint, StringComparison.OrdinalIgnoreCase);
        return new HttpClient(handler, disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    private sealed class FixedCertificate(X509Certificate2 certificate) : IMeshCertificateProvider
    {
        public X509Certificate2 GetCertificate() => certificate;
    }

    /// <summary>A transport around the relay's client, as a later metrics or retry layer would be.</summary>
    private sealed class Decorator(IPushTransport inner) : IPushTransport
    {
        public Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken) =>
            inner.SendAsync(request, cancellationToken);
    }
}
