using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Hosting;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Host;
using Yanki.Media.Proxy;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Media;

/// <summary>
/// m5-media-proxy (T7, P9): the signalling proxy against a fake media node on loopback, in a node composed as
/// <c>yanki serve</c> composes it (the registration and the mapping added the way the lead's two lines will add them).
/// What a regression here would hide: an open proxy (a host, path or method that reaches the media node), a request
/// without a valid token that opens a connection upstream, a header that crosses, a token in a log line, a stop held by
/// a proxied socket, a dead media node that leaves the client hanging.
/// </summary>
public sealed class MediaProxyTests : IAsyncLifetime, IDisposable
{
    private const string Node = "n1";
    private const string DeadNode = "n2";
    private const string ApiKey = "APIproxytests";
    private const string JoinRequest = "Q2pvaW5yZXF1ZXN0c2VjcmV0c2RwMTIzNDU2Nzg5MA";

    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), "yanki-tests", "media-proxy-" + Guid.NewGuid().ToString("N"));
    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private FakeMediaNode _media = null!;
    private Socket _deadPortHolder = null!;
    private int _deadPort;

    public async Task InitializeAsync()
    {
        _media = await FakeMediaNode.StartAsync();

        // The dead node's port stays bound, exclusively and without a listener, for the whole test: a connection to it is
        // refused, and no listener of a test running beside this one can be given it (a port that was merely free a
        // moment ago can be).
        _deadPortHolder = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        _deadPortHolder.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _deadPort = ((IPEndPoint)_deadPortHolder.LocalEndPoint!).Port;
        string webRoot = Path.Combine(_dataDirectory, "web");
        Directory.CreateDirectory(webRoot);
        await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<!doctype html><title>app</title>");
    }

    public async Task DisposeAsync()
    {
        await _media.DisposeAsync();
        RoleHost.DeleteDataDirectory(_dataDirectory);
    }

    public void Dispose() => _deadPortHolder?.Dispose();

    [Fact]
    public async Task A_websocket_crosses_the_proxy_both_ways_and_only_the_allowed_headers_cross_in_either_direction()
    {
        await using WebApplication app = await StartNodeAsync();
        Uri node = RoleHost.ClientAddress(app);
        string token = Token(DateTimeOffset.UtcNow.AddMinutes(2));

        using (var socket = new ClientWebSocket())
        {
            socket.Options.SetRequestHeader("Cookie", "yanki_session=session-secret");
            socket.Options.SetRequestHeader("Authorization", "Bearer something-else");
            socket.Options.SetRequestHeader("X-Forwarded-For", "203.0.113.7");
            socket.Options.SetRequestHeader("X-Forwarded-Host", "attacker.corp.example");
            socket.Options.SetRequestHeader("Forwarded", "for=203.0.113.7");
            socket.Options.SetRequestHeader("X-Real-IP", "203.0.113.7");
            socket.Options.SetRequestHeader("CF-Connecting-IP", "203.0.113.7");
            socket.Options.SetRequestHeader("Origin", "http://chat.corp.example");
            await socket.ConnectAsync(SocketAddress(node, Node, "rtc/v1", token), CancellationToken.None);

            Assert.Equal(FakeMediaNode.Greeting, await ReceiveTextAsync(socket));
            await socket.SendAsync(Encoding.UTF8.GetBytes("ping"), WebSocketMessageType.Text, true, CancellationToken.None);
            Assert.Equal("ping", await ReceiveTextAsync(socket));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }

        FakeMediaNode.SeenRequest seen = Assert.Single(_media.Requests);
        Assert.Equal("/rtc/v1", seen.Path);
        Assert.Equal($"?access_token={token}&join_request={JoinRequest}", seen.Query);
        Assert.Equal("127.0.0.1", seen.Headers["X-Forwarded-For"]);
        Assert.Equal(_media.Address.Authority, seen.Headers["Host"]);
        foreach (string dropped in new[] { "Cookie", "Authorization", "X-Forwarded-Host", "Forwarded", "X-Real-IP", "CF-Connecting-IP", "Origin" })
        {
            Assert.False(seen.Headers.ContainsKey(dropped), dropped);
        }

        // A validation request with a Host of someone else's, in absolute form, still goes to the configured node only;
        // what the node answers loses every header but the body's type.
        string raw = await RawRequestAsync(
            node,
            $"GET http://attacker.corp.example/media/{Node}/rtc/v1/validate?access_token={token}&join_request={JoinRequest} HTTP/1.1\r\n" +
            "Host: attacker.corp.example\r\nCookie: yanki_session=session-secret\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", raw, StringComparison.Ordinal);
        Assert.EndsWith("validated", raw, StringComparison.Ordinal);
        string headers = raw[..raw.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
        foreach (string dropped in new[] { "Set-Cookie", "Access-Control-Allow-Origin", "Location", "Strict-Transport-Security", "Refresh", "Permissions-Policy" })
        {
            Assert.DoesNotContain(dropped + ":", headers, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("Content-Security-Policy: " + SecurityHeaders.NonDocumentPolicy, headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("X-Frame-Options: DENY", headers, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Content-Type: text/plain", headers, StringComparison.OrdinalIgnoreCase);

        FakeMediaNode.SeenRequest validation = _media.Requests.Last();
        Assert.Equal("/rtc/v1/validate", validation.Path);
        Assert.Equal(_media.Address.Authority, validation.Headers["Host"]);
        Assert.False(validation.Headers.ContainsKey("Cookie"));

        // The library's reachability check is answered by the proxy itself.
        using var client = new HttpClient { BaseAddress = node };
        using HttpResponseMessage head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/media/{Node}"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(2, _media.Requests.Count);
    }

    [Fact]
    public async Task What_is_not_a_configured_node_a_listed_route_the_librarys_method_and_a_valid_token_never_reaches_the_media_node()
    {
        // The web application is served and PublicUrl names another origin: a /media address that fell through would
        // answer index.html or a redirect carrying the token in its Location.
        await using WebApplication app = await StartNodeAsync(
            $"{WebAppHosting.RootPathKey}={Path.Combine(_dataDirectory, "web")}",
            "Yanki:Server:PublicUrl=https://chat.corp.example");
        Uri node = RoleHost.ClientAddress(app);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string token = Token(now.AddMinutes(2));
        string query = $"?access_token={token}&join_request={JoinRequest}";

        (string Method, string Target, string Why)[] cases =
        [
            ("GET", $"/media/n9/rtc/v1/validate{query}", "unknown node"),
            ("GET", $"/media/n1.corp.example/rtc/v1/validate{query}", "node name with a dot"),
            ("GET", $"/media/N1/rtc/v1/validate{query}", "node name in another case"),
            ("GET", $"/media/n%2F..%2Fapi/rtc/v1/validate{query}", "encoded slashes in the node"),
            ("GET", $"/media/{Node}%2Frtc%2Fv1%2Fvalidate{query}", "encoded slashes in the route"),
            ("GET", $"/media/{Node}/twirp/livekit.RoomService/ListRooms{query}", "the node's API"),
            ("POST", $"/media/{Node}/twirp/livekit.RoomService/ListRooms{query}", "the node's API, its method"),
            ("GET", $"/media/{Node}/metrics{query}", "metrics"),
            ("GET", $"/media/{Node}/rtc/x/../../twirp/livekit.RoomService/ListRooms{query}", "dot segments"),
            ("GET", $"/media/{Node}/rtc/v1/validate/{query}", "a trailing slash"),
            ("GET", $"/media/{Node}/RTC/V1/VALIDATE{query}", "another case"),
            ("GET", $"/media{query}", "the prefix alone"),
            ("GET", $"/media/{query}", "the prefix with a slash"),
            ("GET", $"http://127.0.0.1:{_media.Address.Port}/media/n9/rtc/v1/validate{query}", "absolute target, unknown node"),
            ("GET", $"/media/{Node}{query}", "GET on the prefix"),
            ("POST", $"/media/{Node}/rtc/v1/validate{query}", "POST on validation"),
            ("OPTIONS", $"/media/{Node}/rtc/v1/validate{query}", "OPTIONS"),
            ("GET", $"/media/{Node}/rtc/v1{query}", "a connection route without the WebSocket handshake"),
            ("GET", $"/media/{Node}/rtc/v1/validate?join_request={JoinRequest}", "no token"),
            ("GET", $"/media/{Node}/rtc/v1/validate?access_token=&join_request={JoinRequest}", "an empty token"),
            ("GET", $"/media/{Node}/rtc/v1/validate{query}&access_token={token}", "two tokens"),
            ("GET", $"/media/{Node}/rtc/v1/validate?access_token={Token(now.AddMinutes(2), secret: "not-the-secret")}", "another secret"),
            ("GET", $"/media/{Node}/rtc/v1/validate?access_token={Token(now.AddMinutes(2), issuer: "APIother")}", "another issuer"),
            ("GET", $"/media/{Node}/rtc/v1/validate?access_token={Unsigned(now.AddMinutes(2))}", "alg none"),
            ("GET", $"/media/{Node}/rtc/v1/validate?access_token={Token(now.AddMinutes(-2))}", "expired beyond the leeway"),
            ("GET", $"/media/{Node}/rtc/v1/validate?access_token=garbage", "not a token"),
        ];

        foreach ((string method, string target, string why) in cases)
        {
            string raw = await RawRequestAsync(node, $"{method} {target} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            int status = int.Parse(raw.AsSpan(9, 3), provider: null);
            Assert.True(status is 400 or 401 or 404 or 405, $"{why}: answered {status}");
            Assert.DoesNotContain("<!doctype html>", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Location:", raw, StringComparison.OrdinalIgnoreCase);
        }

        // A request with a body, and a WebSocket handshake without a token or with a forged one.
        string withBody = await RawRequestAsync(
            node,
            $"GET /media/{Node}/rtc/v1/validate{query} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 4\r\nConnection: close\r\n\r\nbody");
        Assert.StartsWith("HTTP/1.1 400", withBody, StringComparison.Ordinal);
        foreach (string forged in new[] { string.Empty, Token(now.AddMinutes(2), secret: "not-the-secret") })
        {
            using var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            await Assert.ThrowsAsync<WebSocketException>(() =>
                socket.ConnectAsync(SocketAddress(node, Node, "rtc", forged), CancellationToken.None));
            Assert.Equal(HttpStatusCode.Unauthorized, socket.HttpStatusCode);
        }

        Assert.Empty(_media.Requests);
        Assert.Equal(0, _media.Connections);
    }

    [Fact]
    public async Task No_log_line_of_the_node_holds_any_part_of_the_query_at_its_most_verbose_level()
    {
        string token = Token(DateTimeOffset.UtcNow.AddMinutes(2));
        await using (WebApplication app = await StartNodeAsync("Yanki:Logging:MinimumLevel=Verbose"))
        {
            Uri node = RoleHost.ClientAddress(app);

            // A proxied connection, a forwarded validation, a failed connection to a dead node, a refused route.
            using (var socket = new ClientWebSocket())
            {
                await socket.ConnectAsync(SocketAddress(node, Node, "rtc/v1", token), CancellationToken.None);
                Assert.Equal(FakeMediaNode.Greeting, await ReceiveTextAsync(socket));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }

            using var client = new HttpClient { BaseAddress = node };
            using (HttpResponseMessage validated = await client.GetAsync(new Uri($"/media/{Node}/rtc/v1/validate?access_token={token}&join_request={JoinRequest}", UriKind.Relative)))
            {
                Assert.Equal(HttpStatusCode.OK, validated.StatusCode);
            }

            using (HttpResponseMessage dead = await client.GetAsync(new Uri($"/media/{DeadNode}/rtc/v1/validate?access_token={Token(DateTimeOffset.UtcNow.AddMinutes(2))}&join_request={JoinRequest}", UriKind.Relative)))
            {
                Assert.Equal(HttpStatusCode.BadGateway, dead.StatusCode);
            }

            using (var socket = new ClientWebSocket())
            {
                await Assert.ThrowsAnyAsync<WebSocketException>(() =>
                    socket.ConnectAsync(SocketAddress(node, DeadNode, "rtc/v1", Token(DateTimeOffset.UtcNow.AddMinutes(2))), CancellationToken.None));
            }

            using (HttpResponseMessage refused = await client.GetAsync(new Uri($"/media/{Node}/metrics?access_token={token}", UriKind.Relative)))
            {
                Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            }
        }

        // The node is disposed: its file sink is flushed and closed. The JSON lines hold each event's template, every
        // property value and the exception's full text: everything the Application log's sink would render from the same
        // events (the test node has no event log sink; it would write to this machine's Application log).
        string[] files = Directory.GetFiles(Path.Combine(_dataDirectory, "logs"));
        Assert.NotEmpty(files);
        string log = string.Concat(files.Select(File.ReadAllText));
        string[] parts = token.Split('.');
        Assert.Contains("\"RequestPath\":\"/media/n1/rtc/v1\"", log, StringComparison.Ordinal);
        Assert.Contains("\"EventId\":{\"Id\":5401", log, StringComparison.Ordinal);
        Assert.Contains("\"EventId\":{\"Id\":5402", log, StringComparison.Ordinal);
        Assert.Contains("\"EventId\":{\"Id\":5400", log, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", log, StringComparison.Ordinal);
        Assert.DoesNotContain("join_request", log, StringComparison.Ordinal);
        Assert.DoesNotContain(JoinRequest[..16], log, StringComparison.Ordinal);
        Assert.DoesNotContain(parts[1], log, StringComparison.Ordinal);
        Assert.DoesNotContain(parts[2], log, StringComparison.Ordinal);
        Assert.DoesNotContain(_secret, log, StringComparison.Ordinal);
        Assert.DoesNotContain("Yarp", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_drain_closes_proxied_sockets_at_once_and_refuses_new_ones()
    {
        await using WebApplication app = await StartNodeAsync();
        Uri node = RoleHost.ClientAddress(app);
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(SocketAddress(node, Node, "rtc/v1", Token(DateTimeOffset.UtcNow.AddMinutes(2))), CancellationToken.None);
        Assert.Equal(FakeMediaNode.Greeting, await ReceiveTextAsync(socket));

        // A long drain begins (the stop of an update): the proxied socket must not wait for its end.
        IDrainCoordinator drain = app.Services.GetRequiredService<IDrainCoordinator>();
        using var endDrain = new CancellationTokenSource();
        Task draining = drain.BeginDrainAsync(TimeSpan.FromMinutes(5), endDrain.Token);
        var clock = Stopwatch.StartNew();
        await AssertClosedAsync(socket, TimeSpan.FromSeconds(5));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"closed after {clock.Elapsed}");
        Assert.False(draining.IsCompleted);

        using var client = new HttpClient { BaseAddress = node };
        using HttpResponseMessage refused = await client.GetAsync(new Uri($"/media/{Node}/rtc/v1/validate?access_token={Token(DateTimeOffset.UtcNow.AddMinutes(2))}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Single(_media.Requests);
        await endDrain.CancelAsync();
    }

    [Fact]
    public async Task A_dead_media_node_answers_at_once_and_one_that_goes_away_ends_the_clients_socket()
    {
        await using WebApplication app = await StartNodeAsync();
        Uri node = RoleHost.ClientAddress(app);

        // Nothing listens: 502 (the library counts it as a failed resume and tries again).
        var clock = Stopwatch.StartNew();
        using (var socket = new ClientWebSocket())
        {
            socket.Options.CollectHttpResponseDetails = true;
            await Assert.ThrowsAnyAsync<WebSocketException>(() =>
                socket.ConnectAsync(SocketAddress(node, DeadNode, "rtc/v1", Token(DateTimeOffset.UtcNow.AddMinutes(2))), CancellationToken.None));
            Assert.Equal(HttpStatusCode.BadGateway, socket.HttpStatusCode);
        }

        Assert.True(clock.Elapsed < MediaSignalProxy.ConnectTimeout + TimeSpan.FromSeconds(2), $"answered after {clock.Elapsed}");

        // The media node accepts the TCP connection and resets it before its 101 is out: also 502, as fast.
        clock.Restart();
        using (var socket = new ClientWebSocket())
        {
            socket.Options.CollectHttpResponseDetails = true;
            await Assert.ThrowsAnyAsync<WebSocketException>(() => socket.ConnectAsync(
                new Uri(SocketAddress(node, Node, "rtc/v1", Token(DateTimeOffset.UtcNow.AddMinutes(2))) + "&die=0"),
                CancellationToken.None));
            Assert.Equal(HttpStatusCode.BadGateway, socket.HttpStatusCode);
        }

        Assert.True(clock.Elapsed < MediaSignalProxy.ConnectTimeout + TimeSpan.FromSeconds(2), $"answered after {clock.Elapsed}");

        // The media node accepts, greets and, at the client's first frame, goes away (resets its connection): the client's
        // socket ends too.
        using (var socket = new ClientWebSocket())
        {
            await socket.ConnectAsync(
                new Uri(SocketAddress(node, Node, "rtc/v1", Token(DateTimeOffset.UtcNow.AddMinutes(2))) + "&die=1"),
                CancellationToken.None);
            Assert.Equal(FakeMediaNode.Greeting, await ReceiveTextAsync(socket));
            await socket.SendAsync(Encoding.UTF8.GetBytes("ping"), WebSocketMessageType.Text, true, CancellationToken.None);
            await AssertClosedAsync(socket, TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task An_http2_websocket_crosses_as_an_http11_upgrade_and_an_http2_validation_with_a_body_is_refused()
    {
        // Behind TLS, Chromium (Edge, WebView2) opens the signalling WebSocket over HTTP/2 (extended CONNECT); the media
        // node speaks HTTP/1.1. Here h2c with prior knowledge on an HTTP/2-only loopback endpoint (Kestrel refuses h2c on
        // an HTTP/1.1-and-2 endpoint): the same frames without a certificate.
        await using WebApplication app = await StartNodeAsync(
            new FixedKeys(new MediaNodeKey(ApiKey, _secret)),
            services => services.Configure<KestrelServerOptions>(kestrel =>
                kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2)));
        Uri node = RoleHost.ClientAddress(app);
        string token = Token(DateTimeOffset.UtcNow.AddMinutes(2));
        using var invoker = new HttpMessageInvoker(new SocketsHttpHandler());

        using (var socket = new ClientWebSocket())
        {
            socket.Options.HttpVersion = HttpVersion.Version20;
            socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            socket.Options.SetRequestHeader("Cookie", "yanki_session=session-secret");
            // RequestVersionExact: the handshake fails rather than fall back to HTTP/1.1.
            await socket.ConnectAsync(SocketAddress(node, Node, "rtc/v1", token), invoker, CancellationToken.None);

            Assert.Equal(FakeMediaNode.Greeting, await ReceiveTextAsync(socket));
            await socket.SendAsync(Encoding.UTF8.GetBytes("ping"), WebSocketMessageType.Text, true, CancellationToken.None);
            Assert.Equal("ping", await ReceiveTextAsync(socket));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }

        FakeMediaNode.SeenRequest seen = Assert.Single(_media.Requests);
        Assert.Equal("GET", seen.Method);
        Assert.Equal("/rtc/v1", seen.Path);
        Assert.Equal("HTTP/1.1", seen.Protocol);
        Assert.Equal("websocket", seen.Headers["Upgrade"], ignoreCase: true);
        Assert.Contains("upgrade", seen.Headers["Connection"], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("13", seen.Headers["Sec-WebSocket-Version"]);
        Assert.Equal(16, Convert.FromBase64String(seen.Headers["Sec-WebSocket-Key"]).Length);
        string[] allowed =
        [
            "Host", "Connection", "Upgrade", "Sec-WebSocket-Key", "Sec-WebSocket-Version", "Sec-WebSocket-Extensions",
            "Sec-WebSocket-Protocol", "User-Agent", "Accept", "X-Forwarded-For",
        ];
        Assert.All(seen.Headers.Keys, header => Assert.Contains(header, allowed, StringComparer.OrdinalIgnoreCase));

        // An HTTP/2 GET on a validation route whose HEADERS frame does not end the stream: DATA frames, no Content-Length.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(node, $"/media/{Node}/rtc/v1/validate?access_token={token}&join_request={JoinRequest}"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new UnknownLengthContent("body"),
        };
        using HttpResponseMessage withBody = await invoker.SendAsync(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.BadRequest, withBody.StatusCode);
        Assert.Single(_media.Requests);
    }

    [Fact]
    public async Task A_database_that_is_away_answers_503_and_a_value_that_is_no_token_does_not_read_the_key()
    {
        var keys = new UnreachableDatabaseKeys();
        await using (WebApplication app = await StartNodeAsync(keys))
        {
            Uri node = RoleHost.ClientAddress(app);
            using var client = new HttpClient { BaseAddress = node };

            using (HttpResponseMessage garbage = await client.GetAsync(new Uri($"/media/{Node}/rtc/v1/validate?access_token=x", UriKind.Relative)))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, garbage.StatusCode);
            }

            Assert.Equal(0, keys.Reads);

            for (int i = 0; i < 2; i++)
            {
                using HttpResponseMessage away = await client.GetAsync(new Uri($"/media/{Node}/rtc/v1/validate?access_token={Token(DateTimeOffset.UtcNow.AddMinutes(2))}", UriKind.Relative));
                Assert.Equal(HttpStatusCode.ServiceUnavailable, away.StatusCode);
            }

            Assert.Equal(2, keys.Reads);
        }

        Assert.Empty(_media.Requests);

        // One rate-gated 5403 line, and no line of a /media request carries the store's SqlException or an Error (the
        // node's background services log their own failed polls; those are not looked at).
        string[] lines = Directory.GetFiles(Path.Combine(_dataDirectory, "logs")).SelectMany(File.ReadAllLines).ToArray();
        Assert.Single(lines, line => line.Contains("\"EventId\":{\"Id\":5403", StringComparison.Ordinal));
        string[] media = lines.Where(line => line.Contains("/media/", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(media);
        Assert.DoesNotContain(media, line => line.Contains("SqlException", StringComparison.Ordinal) ||
                                             line.Contains("\"@l\":\"Error\"", StringComparison.Ordinal));
    }

    private Task<WebApplication> StartNodeAsync(params string[] settings) =>
        StartNodeAsync(new FixedKeys(new MediaNodeKey(ApiKey, _secret)), settings);

    private Task<WebApplication> StartNodeAsync(IMediaNodeKeyStore keys, params string[] settings) =>
        StartNodeAsync(keys, more: null, settings);

    private async Task<WebApplication> StartNodeAsync(IMediaNodeKeyStore keys, Action<IServiceCollection>? more, params string[] settings)
    {
        WebApplication app = RoleHost.Build(
            "api",
            _dataDirectory,
            services =>
            {
                services.AddSingleton(keys);
                more?.Invoke(services);
            },
            static services =>
            {
                // The product's media node probe (m5-integration registers the media module) would ask the fake upstream
                // for its rooms and read the key: these tests count what reaches the media node through the proxy.
                ServiceDescriptor probe = services.Single(static d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                    && d.ImplementationFactory?.Method.ReturnType == typeof(RoleGatedHostedService<Yanki.Media.Nodes.MediaNodeProber>));
                services.Remove(probe);
            },
            [
                $"Yanki:Media:Nodes:0:Name={Node}",
                $"Yanki:Media:Nodes:0:Url={_media.Address.ToString().TrimEnd('/')}",
                $"Yanki:Media:Nodes:1:Name={DeadNode}",
                $"Yanki:Media:Nodes:1:Url=http://127.0.0.1:{_deadPort}",
                .. settings,
            ]);

        // The proxy is the product's (Modules registers it and maps it on api nodes after UseWebSockets).
        await app.StartAsync();
        return app;
    }

    private string Token(DateTimeOffset expires, string? secret = null, string? issuer = null)
    {
        string header = B64("{\"alg\":\"HS256\",\"typ\":\"JWT\"}");
        string payload = B64(
            $"{{\"iss\":\"{issuer ?? ApiKey}\",\"sub\":\"0190d7a2-4b1e-7c3d-8e9f-0a1b2c3d4e5f\",\"exp\":{expires.ToUnixTimeSeconds()}," +
            "\"video\":{\"roomJoin\":true,\"room\":\"0190d7a2-0000-7000-8000-000000000001\"}}");
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret ?? _secret), Encoding.ASCII.GetBytes(header + "." + payload));
        return header + "." + payload + "." + B64(signature);
    }

    private static string Unsigned(DateTimeOffset expires) =>
        B64("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." +
        B64($"{{\"iss\":\"{ApiKey}\",\"exp\":{expires.ToUnixTimeSeconds()}}}") + ".";

    private static string B64(string text) => B64(Encoding.UTF8.GetBytes(text));

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Uri SocketAddress(Uri node, string nodeName, string route, string token) =>
        new($"ws://{node.Authority}/media/{nodeName}/{route}?access_token={token}&join_request={JoinRequest}");

    private static async Task<string> ReceiveTextAsync(ClientWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, timeout.Token);
        return Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    /// <summary>The socket ends (a close frame, or the connection's end) within <paramref name="limit"/>.</summary>
    private static async Task AssertClosedAsync(ClientWebSocket socket, TimeSpan limit)
    {
        using var timeout = new CancellationTokenSource(limit);
        var buffer = new byte[256];
        try
        {
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
            }
        }
        catch (WebSocketException)
        {
            // The connection ended without a close frame: ended all the same.
        }

        Assert.False(timeout.IsCancellationRequested, "the socket was still open");
    }

    /// <summary>Sends <paramref name="request"/> as written (an absolute target, a Host, a body) and reads the whole answer.</summary>
    private static async Task<string> RawRequestAsync(Uri node, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, node.Port);
        await using NetworkStream stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(timeout.Token);
    }

    private sealed class FixedKeys(MediaNodeKey key) : IMediaNodeKeyStore
    {
        public ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken) =>
            ValueTask.FromResult<MediaNodeKey?>(key);

        public Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>A store whose cache entry has expired while SQL is away: every read is a real, refused SQL connection.</summary>
    private sealed class UnreachableDatabaseKeys : IMediaNodeKeyStore
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public async ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            await using var connection = new SqlConnection(
                "Server=tcp:127.0.0.1,1;Database=yanki_unused;Integrated Security=true;Connect Timeout=1;Encrypt=false;Pooling=false;ConnectRetryCount=0");
            await connection.OpenAsync(cancellationToken);
            return null;
        }

        public Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>A body sent without a length: over HTTP/2, DATA frames with neither Content-Length nor Transfer-Encoding.</summary>
    private sealed class UnknownLengthContent(string text) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
