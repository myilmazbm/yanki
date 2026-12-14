using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Yanki.IntegrationTests.Media;

/// <summary>
/// A stand-in for a LiveKit node's HTTP port on loopback: it counts every TCP connection it accepts, records every request
/// (method, path, query, headers), answers the connection routes with a WebSocket that greets and echoes (or, with
/// <c>die=1</c> in the query, greets, waits for the client's first frame and then aborts its connection; with <c>die=0</c>,
/// aborts its connection before the 101), and the
/// validation routes with a body and the headers a hostile node could send.
/// </summary>
internal sealed class FakeMediaNode : IAsyncDisposable
{
    public const string Greeting = "hello from the media node";

    private readonly WebApplication _app;
    private int _connections;

    private FakeMediaNode(WebApplication app) => _app = app;

    /// <summary>Every request the node saw.</summary>
    public ConcurrentQueue<SeenRequest> Requests { get; } = new();

    /// <summary>TCP connections the node accepted.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>The node's address (<c>http://127.0.0.1:port</c>).</summary>
    public Uri Address { get; private set; } = null!;

    public static async Task<FakeMediaNode> StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        FakeMediaNode? node = null;
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Use(next => connection =>
        {
            Interlocked.Increment(ref node!._connections);
            return next(connection);
        })));

        WebApplication app = builder.Build();
        node = new FakeMediaNode(app);
        app.UseWebSockets();
        app.Run(node.HandleAsync);
        await app.StartAsync();
        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        node.Address = new Uri(address);
        return node;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        Requests.Enqueue(new SeenRequest(
            request.Method,
            request.Protocol,
            request.Path.Value ?? string.Empty,
            request.QueryString.Value ?? string.Empty,
            request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));

        if (context.WebSockets.IsWebSocketRequest)
        {
            if (request.Query["die"] == "0")
            {
                // A node that accepted the TCP connection and resets it before its 101 is out.
                context.Abort();
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync(Encoding.UTF8.GetBytes(Greeting), WebSocketMessageType.Text, true, context.RequestAborted);
            var buffer = new byte[4096];
            if (request.Query["die"] == "1")
            {
                // An abort drops whatever Kestrel has not yet handed to the socket, the 101 included: aborting right after
                // the greeting let a loaded machine reset the connection before the 101 left, and the proxy rightly
                // answered 502 (a node that dies before its handshake is a failed connect). The node goes away only once
                // the client's first frame has crossed: the client then has its 101 and the greeting, nothing is pending.
                await socket.ReceiveAsync(buffer, context.RequestAborted);
                context.Abort();
                return;
            }

            try
            {
                while (true)
                {
                    WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        return;
                    }

                    await socket.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, context.RequestAborted);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
            {
                // The proxy closed the connection (drain, client gone).
            }

            return;
        }

        // A hostile answer: everything here but the body and its type must stay with the proxy.
        IHeaderDictionary headers = context.Response.Headers;
        headers.SetCookie = "media=stolen; Path=/";
        headers.ContentSecurityPolicy = "default-src *";
        headers.AccessControlAllowOrigin = "*";
        headers.XFrameOptions = "ALLOWALL";
        headers.StrictTransportSecurity = "max-age=0";
        headers.Location = "https://elsewhere.corp.example/";
        headers["Permissions-Policy"] = "camera=*";
        headers["Refresh"] = "0; url=https://elsewhere.corp.example/";
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength = 9;
        await context.Response.WriteAsync("validated", context.RequestAborted);
    }

    /// <summary>One request as the media node saw it (<paramref name="Protocol"/>: <c>HTTP/1.1</c>, <c>HTTP/2</c>).</summary>
    internal sealed record SeenRequest(string Method, string Protocol, string Path, string Query, IReadOnlyDictionary<string, string> Headers);
}
