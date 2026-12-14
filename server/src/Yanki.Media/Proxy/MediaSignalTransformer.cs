using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Yarp.ReverseProxy.Forwarder;

namespace Yanki.Media.Proxy;

/// <summary>
/// T7's header rules, as allow-lists in both directions. Upstream: the WebSocket handshake's own headers and
/// <c>User-Agent</c> pass; everything else a client sent is dropped (above all <c>Cookie</c>, <c>Authorization</c>,
/// which would take the place of the address's token, and every forwarding header: <c>X-Forwarded-*</c>,
/// <c>Forwarded</c>, <c>X-Real-IP</c>, <c>CF-Connecting-IP</c>), and the proxy writes one <c>X-Forwarded-For</c> with the
/// client's address as the node sees it (after the trusted load balancer's forwarded headers, if configured). The
/// upstream address is the configured node's, with one of the four constant paths and the client's query. Downstream:
/// the handshake's headers and the content's type, length and cache policy pass; everything else the media node
/// answers is dropped, so that it cannot set a cookie, change the page's policies (content security, framing, CORS,
/// HSTS, permissions) or send the client elsewhere (<c>Location</c>, <c>Refresh</c>). No trailers are passed.
/// </summary>
/// <remarks>
/// LiveKit needs nothing but the handshake and the token in the query: it does not check <c>Origin</c>
/// (<c>CheckOrigin</c> is always true), it reads the token from <c>Authorization</c> and else from the query
/// (<c>pkg/service/auth.go</c>), and the client's address from <c>CF-Connecting-IP</c>, else the FIRST entry of
/// <c>X-Forwarded-For</c>, else <c>X-Real-IP</c>, else the socket (<c>pkg/service/utils.go</c> <c>GetClientIP</c>,
/// 1.14.0). It uses that address for the participant's client information and its logs.
/// </remarks>
internal sealed class MediaSignalTransformer : HttpTransformer
{
    /// <summary>The header the proxy writes with the client's address.</summary>
    public const string ForwardedForHeader = "X-Forwarded-For";

    /// <summary>Request headers passed upstream; every other header a client sent is dropped.</summary>
    private static readonly HashSet<string> RequestAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Upgrade",
        "Sec-WebSocket-Key",
        "Sec-WebSocket-Version",
        "Sec-WebSocket-Extensions",
        "Sec-WebSocket-Protocol",
        "User-Agent",
        "Accept",
    };

    /// <summary>Response headers passed to the client; every other header the media node sent is dropped.</summary>
    private static readonly HashSet<string> ResponseAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Upgrade",
        "Sec-WebSocket-Accept",
        "Sec-WebSocket-Extensions",
        "Sec-WebSocket-Protocol",
        "Content-Type",
        "Content-Length",
        "Cache-Control",
    };

    private readonly SignalRoute _route;
    private readonly Action? _upgraded;

    /// <summary>Creates the rules for one request to <paramref name="route"/>.</summary>
    /// <param name="route">The forwarded route; its constant path is the upstream path.</param>
    /// <param name="upgraded">Called once when the media node accepted the WebSocket (101).</param>
    public MediaSignalTransformer(SignalRoute route, Action? upgraded = null)
    {
        _route = route;
        _upgraded = upgraded;
    }

    /// <inheritdoc />
    public override async ValueTask TransformRequestAsync(
        HttpContext httpContext,
        HttpRequestMessage proxyRequest,
        string destinationPrefix,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(proxyRequest);

        // The base copies the request's headers (and sets the version); the allow-list then removes the rest.
        await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);
        RemoveAllBut(proxyRequest.Headers, RequestAllowed);
        if (proxyRequest.Content is not null)
        {
            RemoveAllBut(proxyRequest.Content.Headers, RequestAllowed);
        }

        // The upstream's own host, never the client's Host.
        proxyRequest.Headers.Host = null;

        string? client = httpContext.Connection.RemoteIpAddress?.ToString();
        if (client is not null)
        {
            proxyRequest.Headers.TryAddWithoutValidation(ForwardedForHeader, client);
        }

        proxyRequest.RequestUri = RequestUtilities.MakeDestinationAddress(
            destinationPrefix,
            new PathString(MediaSignalPaths.UpstreamPath(_route)),
            httpContext.Request.QueryString);
    }

    /// <inheritdoc />
    public override async ValueTask<bool> TransformResponseAsync(
        HttpContext httpContext,
        HttpResponseMessage? proxyResponse,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        bool proceed = await base.TransformResponseAsync(httpContext, proxyResponse, cancellationToken);
        if (proxyResponse is not null)
        {
            if (proxyResponse.StatusCode == System.Net.HttpStatusCode.SwitchingProtocols)
            {
                _upgraded?.Invoke();
            }

            // Only what the media node sent is looked at: headers this node's pipeline adds (its own security headers,
            // at the response's start) are not touched.
            IHeaderDictionary headers = httpContext.Response.Headers;
            DropNotAllowed(proxyResponse.Headers, headers);
            DropNotAllowed(proxyResponse.Content.Headers, headers);
        }

        return proceed;
    }

    /// <inheritdoc />
    public override ValueTask TransformResponseTrailersAsync(
        HttpContext httpContext,
        HttpResponseMessage proxyResponse,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private static void RemoveAllBut(HttpHeaders headers, HashSet<string> allowed)
    {
        List<string>? remove = null;
        foreach (KeyValuePair<string, HeaderStringValues> header in headers.NonValidated)
        {
            if (!allowed.Contains(header.Key))
            {
                (remove ??= []).Add(header.Key);
            }
        }

        if (remove is null)
        {
            return;
        }

        foreach (string name in remove)
        {
            headers.Remove(name);
        }
    }

    private static void DropNotAllowed(HttpHeaders upstream, IHeaderDictionary response)
    {
        foreach (KeyValuePair<string, HeaderStringValues> header in upstream.NonValidated)
        {
            if (!ResponseAllowed.Contains(header.Key))
            {
                response.Remove(header.Key);
            }
        }
    }
}
