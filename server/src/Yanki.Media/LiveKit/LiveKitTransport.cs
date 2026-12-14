using System.Net;

namespace Yanki.Media.LiveKit;

/// <summary>
/// The HTTP stack the binary speaks to its media nodes with (the room service calls and the health probe). By default a
/// <see cref="SocketsHttpHandler"/> of its own: no system proxy, no redirects, no cookies, no trace headers, and never
/// <c>IHttpClientFactory</c>, whose logging handler writes request addresses. Tests register their own instance with
/// the fake LiveKit's handler before <c>AddYankiMedia</c> (which registers this with <c>TryAdd</c>).
/// </summary>
public sealed class LiveKitTransport : IDisposable
{
    /// <summary>How long a media node may take to accept a TCP connection.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    private readonly bool _ownsHandler;

    /// <summary>The product's transport.</summary>
    public LiveKitTransport()
        : this(CreateDefaultHandler(), ownsHandler: true)
    {
    }

    /// <summary>A transport over <paramref name="handler"/> (tests: the fake LiveKit).</summary>
    /// <param name="handler">The handler every call goes through.</param>
    /// <param name="ownsHandler">Dispose the handler with this transport.</param>
    public LiveKitTransport(HttpMessageHandler handler, bool ownsHandler = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _ownsHandler = ownsHandler;
        Invoker = new HttpMessageInvoker(handler, disposeHandler: ownsHandler);
    }

    /// <summary>The invoker of every call.</summary>
    public HttpMessageInvoker Invoker { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHandler)
        {
            Invoker.Dispose();
        }
    }

    private static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = ConnectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        ActivityHeadersPropagator = null,
    };
}
