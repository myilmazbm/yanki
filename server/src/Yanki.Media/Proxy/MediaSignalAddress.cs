using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;

namespace Yanki.Media.Proxy;

/// <summary>
/// T7: the signalling address a client is handed for a media node: <c>wss://{PublicUrl's host}/media/{node}</c>
/// (<c>ws://</c> when <c>PublicUrl</c> is plain http). It is on the binary's own public origin, so the web application's
/// content security policy (<c>connect-src 'self'</c> and the <c>ws(s)</c> origin of <c>PublicUrl</c>) covers it
/// unchanged, and the client never learns the media node's own address. The browser library appends its paths
/// (<c>/rtc/v1</c>, ...) and the token to it.
/// </summary>
/// <remarks>
/// <b>Called by</b> m5-livekit when it hands out a seat (with the node the call is placed on). Registered by
/// <see cref="MediaProxyRegistration.AddYankiMediaProxy"/>.
/// </remarks>
public sealed class MediaSignalAddress
{
    private readonly Uri? _origin;
    private readonly HashSet<string> _nodes;

    /// <summary>Reads <c>Yanki:Server:PublicUrl</c> and <c>Yanki:Media:Nodes</c> once.</summary>
    public MediaSignalAddress(IOptions<ServerOptions> server, IOptions<MediaOptions> media)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(media);
        _origin = SocketOrigin(server.Value.PublicUrl);
        _nodes = new HashSet<string>(
            (media.Value.Nodes ?? []).Where(static n => n is not null && CallContract.IsMediaNodeName(n.Name)).Select(static n => n.Name),
            StringComparer.Ordinal);
    }

    /// <summary>
    /// The signalling address of <paramref name="nodeName"/>, or null when the node is not configured or
    /// <c>Yanki:Server:PublicUrl</c> is not set (then no browser can hold a session either; the caller answers 503).
    /// </summary>
    /// <param name="nodeName">A configured media node's name.</param>
    public Uri? For(string nodeName)
    {
        if (_origin is null || nodeName is null || !_nodes.Contains(nodeName))
        {
            return null;
        }

        return new Uri(_origin, MediaSignalPaths.Prefix + "/" + nodeName);
    }

    /// <summary>The <c>ws</c>/<c>wss</c> origin of a public URL (its path, query and fragment dropped), or null.</summary>
    internal static Uri? SocketOrigin(string? publicUrl)
    {
        if (string.IsNullOrWhiteSpace(publicUrl) ||
            !Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        var builder = new UriBuilder(uri.GetLeftPart(UriPartial.Authority))
        {
            Scheme = uri.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs,
            Port = uri.IsDefaultPort ? -1 : uri.Port,
        };
        return builder.Uri;
    }
}
