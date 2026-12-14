using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yanki.IntegrationTests.Host;
using Yanki.Push.Relay;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// A stand-in for a push service (WNS, FCM) on loopback, over HTTPS with a self-signed certificate: it counts the TCP
/// connections it accepts and records every request (method, path, headers, body), and answers with what the test set
/// (status, headers, a delay). Nothing of it reaches beyond 127.0.0.1.
/// </summary>
internal sealed class FakePushEndpoint : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _connections;

    private FakePushEndpoint(WebApplication app, X509Certificate2 certificate)
    {
        _app = app;
        Certificate = certificate;
    }

    /// <summary>The service's certificate (self-signed, for <c>push.test.example</c>).</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>Every request the service saw.</summary>
    public ConcurrentQueue<SeenPush> Requests { get; } = new();

    /// <summary>TCP connections the service accepted.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>The loopback port.</summary>
    public int Port { get; private set; }

    /// <summary>What the service answers; set by a test before its call.</summary>
    public Func<HttpContext, Task> Answer { get; set; } = static context =>
    {
        context.Response.StatusCode = StatusCodes.Status201Created;
        return Task.CompletedTask;
    };

    public static async Task<FakePushEndpoint> StartAsync()
    {
        X509Certificate2 certificate = RoleHost.CreateNodeCertificate("CN=push.test.example");
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        FakePushEndpoint? service = null;
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Use(next => connection =>
            {
                Interlocked.Increment(ref service!._connections);
                return next(connection);
            });
            listen.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = certificate });
        }));

        WebApplication app = builder.Build();
        service = new FakePushEndpoint(app, certificate);
        app.Run(service.HandleAsync);
        await app.StartAsync();
        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        service.Port = new Uri(address).Port;
        return service;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Certificate.Dispose();
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);
        Requests.Enqueue(new SeenPush(
            context.Request.Method,
            context.Request.Path + context.Request.QueryString,
            context.Request.Headers.ToDictionary(static h => h.Key, static h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
            body.ToArray()));
        await Answer(context);
    }
}

/// <summary>One request the stand-in saw.</summary>
internal sealed record SeenPush(string Method, string PathAndQuery, IReadOnlyDictionary<string, string> Headers, byte[] Body);

/// <summary>
/// The relay's way out, pointed at the stand-in: names resolve from a table (an unknown name does not resolve), loopback
/// is permitted besides the public addresses (the stand-in lives there; every other inward range is still refused), a
/// connect to port 443 goes to the stand-in's port, and the stand-in's self-signed certificate is the one trusted.
/// Counts the connects it was asked for.
/// </summary>
internal sealed class StandInEgress(FakePushEndpoint service, IReadOnlyDictionary<string, IPAddress[]> names) : PushRelayEgress
{
    private int _connects;

    /// <summary>Connects the gate asked for.</summary>
    public int Connects => Volatile.Read(ref _connects);

    public override Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        names.TryGetValue(host.TrimEnd('.'), out IPAddress[]? addresses)
            ? Task.FromResult(addresses)
            : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

    public override bool IsPermitted(IPAddress address) => IPAddress.IsLoopback(address) || base.IsPermitted(address);

    public override ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _connects);
        return base.ConnectAsync(IPAddress.Loopback, port == 443 ? service.Port : port, cancellationToken);
    }

    public override bool ValidateServerCertificate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        certificate is not null &&
        string.Equals(certificate.GetCertHashString(), service.Certificate.Thumbprint, StringComparison.OrdinalIgnoreCase);
}
