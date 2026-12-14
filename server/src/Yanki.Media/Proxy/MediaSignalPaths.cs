namespace Yanki.Media.Proxy;

/// <summary>
/// T7: the addresses under <c>/media</c> and the only paths of a media node the proxy forwards to. The list is LiveKit
/// 1.14.0's signalling routes (<c>pkg/service/rtcservice.go</c>: <c>/rtc</c>, <c>/rtc/validate</c>, <c>/rtc/v1</c>,
/// <c>/rtc/v1/validate</c>), the four the browser library 2.26.3 requests (docs/spike-media.md §2). The upstream path is
/// always one of these constants, never text of the client's request.
/// </summary>
internal static class MediaSignalPaths
{
    /// <summary>The prefix of every signalling address on the binary's own origin.</summary>
    public const string Prefix = "/media";

    /// <summary>The route that catches everything under <see cref="Prefix"/> (the prefix itself included).</summary>
    public const string RoutePattern = Prefix + "/{**rest}";

    /// <summary>
    /// Reads the path under <see cref="Prefix"/> (as routing captured it: Kestrel has already decoded it and removed dot
    /// segments; an encoded slash stays <c>%2F</c> and so never matches): the node name and the signalling route.
    /// </summary>
    /// <param name="rest">The text after <c>/media/</c>, or null for the prefix alone.</param>
    /// <param name="node">The first segment (not yet checked against the configuration), or null.</param>
    /// <returns>The route, <see cref="SignalRoute.Prefix"/> for <c>/media/{node}</c>, or <see cref="SignalRoute.None"/>.</returns>
    public static SignalRoute Parse(string? rest, out string? node)
    {
        node = null;
        if (string.IsNullOrEmpty(rest))
        {
            return SignalRoute.None;
        }

        int slash = rest.IndexOf('/', StringComparison.Ordinal);
        node = slash < 0 ? rest : rest[..slash];
        if (node.Length == 0)
        {
            node = null;
            return SignalRoute.None;
        }

        string under = slash < 0 ? string.Empty : rest[(slash + 1)..];
        return under switch
        {
            "" => SignalRoute.Prefix,
            "rtc" => SignalRoute.Rtc,
            "rtc/validate" => SignalRoute.RtcValidate,
            "rtc/v1" => SignalRoute.RtcV1,
            "rtc/v1/validate" => SignalRoute.RtcV1Validate,
            _ => SignalRoute.None,
        };
    }

    /// <summary>The media node's path for <paramref name="route"/> (a constant).</summary>
    public static string UpstreamPath(SignalRoute route) => route switch
    {
        SignalRoute.Rtc => "/rtc",
        SignalRoute.RtcValidate => "/rtc/validate",
        SignalRoute.RtcV1 => "/rtc/v1",
        SignalRoute.RtcV1Validate => "/rtc/v1/validate",
        _ => throw new ArgumentOutOfRangeException(nameof(route), route, "Not a forwarded route."),
    };

    /// <summary>True for the two connection routes (a WebSocket); false for the two validation requests (a plain GET).</summary>
    public static bool IsConnection(SignalRoute route) => route is SignalRoute.Rtc or SignalRoute.RtcV1;

    /// <summary>The route's name in logs and metric tags (a closed set).</summary>
    public static string Name(SignalRoute route) => route switch
    {
        SignalRoute.Rtc => "rtc",
        SignalRoute.RtcValidate => "rtc_validate",
        SignalRoute.RtcV1 => "rtc_v1",
        SignalRoute.RtcV1Validate => "rtc_v1_validate",
        SignalRoute.Prefix => "prefix",
        _ => "none",
    };
}

/// <summary>A request's place under <c>/media/{node}</c>.</summary>
internal enum SignalRoute
{
    /// <summary>Not an address of the proxy.</summary>
    None,

    /// <summary><c>/media/{node}</c>: the library's reachability <c>HEAD</c>, answered by the proxy.</summary>
    Prefix,

    /// <summary><c>/rtc</c>: the older connection path (WebSocket).</summary>
    Rtc,

    /// <summary><c>/rtc/validate</c>: the older path's validation request.</summary>
    RtcValidate,

    /// <summary><c>/rtc/v1</c>: the connection path (WebSocket).</summary>
    RtcV1,

    /// <summary><c>/rtc/v1/validate</c>: its validation request.</summary>
    RtcV1Validate,
}
