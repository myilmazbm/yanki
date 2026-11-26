using Yanki.Core.Configuration;

namespace Yanki.Core.Sessions;

/// <summary>
/// The origins a browser session cookie is accepted from (decision K7). The session cookie is an
/// ambient credential: a browser attaches it to requests that other sites start, so before a cookie is
/// even looked up the caller checks the request's <c>Origin</c> here. Used by the realtime handshake
/// (every WebSocket upgrade from a browser carries <c>Origin</c>) and by the HTTP session handler for
/// state-changing methods (m1-sessions).
/// </summary>
/// <remarks>
/// <para>The list is the origin (scheme, host, port) of <c>Yanki:Server:PublicUrl</c>; without a public
/// url no origin is allowed and no cookie is accepted.</para>
/// <para>Comparison is exact on the serialized origin after the normalisation RFC 6454 implies:
/// scheme and host are case-insensitive, and an explicit default port equals the implicit one
/// (<c>https://a</c> = <c>https://a:443</c>). Everything else differs: another port, <c>http</c> versus
/// <c>https</c>, a host with a trailing dot (<c>a.</c> is not <c>a</c>), a subdomain. Refused outright:
/// a missing or empty Origin, the opaque origin <c>null</c> (sandboxed frames, <c>file:</c>, some
/// redirects), anything that is not a bare <c>http(s)://host[:port]</c> (path, query, fragment,
/// user info, other schemes).</para>
/// </remarks>
public sealed class OriginAllowList
{
    private readonly HashSet<string> _origins;

    /// <summary>Builds the list from origins or urls; a url contributes its origin, unparsable entries are ignored.</summary>
    public OriginAllowList(IEnumerable<string?> allowedOriginsOrUrls)
    {
        ArgumentNullException.ThrowIfNull(allowedOriginsOrUrls);
        _origins = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? entry in allowedOriginsOrUrls)
        {
            if (!string.IsNullOrWhiteSpace(entry) &&
                Uri.TryCreate(entry.Trim(), UriKind.Absolute, out Uri? uri) &&
                IsHttp(uri))
            {
                _origins.Add(Serialize(uri));
            }
        }
    }

    /// <summary>The allow-list of a node: the origin of <see cref="ServerOptions.PublicUrl"/>.</summary>
    public static OriginAllowList FromServerOptions(ServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new OriginAllowList([options.PublicUrl]);
    }

    /// <summary>Number of distinct allowed origins.</summary>
    public int Count => _origins.Count;

    /// <summary>Whether a request whose <c>Origin</c> header is <paramref name="origin"/> may use the session cookie.</summary>
    /// <param name="origin">The raw header value; null or empty when the request had none.</param>
    public bool IsAllowed(string? origin)
    {
        if (string.IsNullOrEmpty(origin) || _origins.Count == 0)
        {
            return false;
        }

        // A serialized origin is exactly scheme://host[:port]: no path (not even "/"), no query,
        // no fragment, no user info. "null" fails the absolute-uri parse below.
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) ||
            !IsHttp(uri) ||
            uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/" ||
            origin.EndsWith('/'))
        {
            return false;
        }

        return _origins.Contains(Serialize(uri));
    }

    private static bool IsHttp(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp;

    // Uri lower-cases scheme and host and reports the default port when none is given. The host is
    // taken as written apart from case (IdnHost keeps a trailing dot), so "a." stays distinct from "a".
    private static string Serialize(Uri uri) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}");
}
