using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;

namespace Yanki.Media.Proxy;

/// <summary>
/// The signalling proxy's instruments (meter <see cref="MeterName"/>). Every tag comes from a closed set: <c>route</c>
/// (<c>rtc</c>, <c>rtc_v1</c>), <c>reason</c> (<see cref="RefusalReason"/>), <c>error</c> (<see cref="UpstreamError"/>).
/// No node name, address, token or any part of a query is ever a tag.
/// </summary>
internal sealed class MediaProxyMetrics : IDisposable
{
    /// <summary>The media module's meter (m5-integration adds it to <c>YankiInstruments.Meters</c>).</summary>
    public const string MeterName = Core.Diagnostics.YankiInstruments.Meters.Media;

    /// <summary>Up-down counter, <c>{connection}</c>: proxied signalling WebSockets open now.</summary>
    public const string ConnectionsOpen = YankiInstruments.MediaProxy.ConnectionsOpen;

    /// <summary>Counter, <c>{connection}</c>: proxied signalling WebSockets the media node accepted (101). Tag <c>route</c>.</summary>
    public const string ConnectionsOpened = "yanki.media.proxy.connections_opened";

    /// <summary>Counter, <c>{request}</c>: requests the proxy answered itself and never forwarded. Tag <c>reason</c>.</summary>
    public const string Refused = "yanki.media.proxy.refused";

    /// <summary>Counter, <c>{request}</c>: forwarded requests whose upstream failed (refused, timed out, went away). Tag <c>error</c>.</summary>
    public const string UpstreamFailures = YankiInstruments.MediaProxy.UpstreamFailures;

    private const string RouteTag = "route";
    private const string ErrorTag = YankiInstruments.MediaProxy.ErrorTag;

    private readonly Meter _meter;
    private readonly UpDownCounter<long> _open;
    private readonly Counter<long> _opened;
    private readonly Counter<long> _refused;
    private readonly Counter<long> _upstreamFailures;

    public MediaProxyMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(MeterName);
        _open = _meter.CreateUpDownCounter<long>(ConnectionsOpen, "{connection}", "Proxied media signalling WebSockets open on this node.");
        _opened = _meter.CreateCounter<long>(ConnectionsOpened, "{connection}", "Proxied media signalling WebSockets the media node accepted, by route.");
        _refused = _meter.CreateCounter<long>(Refused, "{request}", "Requests under /media the proxy answered itself without opening anything upstream, by reason.");
        _upstreamFailures = _meter.CreateCounter<long>(UpstreamFailures, "{request}", "Forwarded media signalling requests whose media node failed, by error.");
    }

    /// <summary>A WebSocket was accepted upstream and now runs.</summary>
    public void Opened(SignalRoute route)
    {
        _opened.Add(1, new KeyValuePair<string, object?>(RouteTag, MediaSignalPaths.Name(route)));
        _open.Add(1);
    }

    /// <summary>A running WebSocket ended.</summary>
    public void Closed() => _open.Add(-1);

    /// <summary>A request was answered by the proxy.</summary>
    public void Refuse(RefusalReason reason) =>
        _refused.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Reason, Name(reason)));

    /// <summary>A forwarded request's upstream failed.</summary>
    public void UpstreamFailed(UpstreamError error) =>
        _upstreamFailures.Add(1, new KeyValuePair<string, object?>(ErrorTag, Name(error)));

    public void Dispose() => _meter.Dispose();

    /// <summary>The reason's name in logs and tags.</summary>
    public static string Name(RefusalReason reason) => reason switch
    {
        RefusalReason.UnknownNode => "unknown_node",
        RefusalReason.UnknownPath => "unknown_path",
        RefusalReason.Method => "method",
        RefusalReason.Body => "body",
        RefusalReason.TokenMissing => "token_missing",
        RefusalReason.TokenInvalid => "token_invalid",
        RefusalReason.TokenExpired => "token_expired",
        RefusalReason.KeyUnavailable => "key_unavailable",
        RefusalReason.Draining => "draining",
        _ => "other",
    };

    /// <summary>The error's name in logs and tags.</summary>
    public static string Name(UpstreamError error) => error switch
    {
        UpstreamError.Connect => YankiInstruments.MediaProxy.ErrorConnect,
        UpstreamError.TimedOut => YankiInstruments.MediaProxy.ErrorTimedOut,
        UpstreamError.Response => "response",
        UpstreamError.Upgrade => "upgrade",
        _ => "other",
    };
}

/// <summary>Why the proxy answered a request itself.</summary>
internal enum RefusalReason
{
    /// <summary>The node name is not one of <c>Yanki:Media:Nodes</c> (404).</summary>
    UnknownNode,

    /// <summary>The path is not one of the four signalling routes nor the prefix (404).</summary>
    UnknownPath,

    /// <summary>The method (or, on a connection route, the missing WebSocket handshake) is not what the library sends (405).</summary>
    Method,

    /// <summary>The request carries a body; none of the routes takes one (400).</summary>
    Body,

    /// <summary>No single <c>access_token</c> in the query (401).</summary>
    TokenMissing,

    /// <summary>The token is malformed, not HS256, not signed with the node's secret or not issued for its key (401).</summary>
    TokenInvalid,

    /// <summary>The token is past its time or not yet valid, beyond LiveKit's leeway (401).</summary>
    TokenExpired,

    /// <summary>The node's key is not set or cannot be read on this node (503).</summary>
    KeyUnavailable,

    /// <summary>This node is draining for a stop (503): the library resumes through another node.</summary>
    Draining,
}

/// <summary>How a forwarded request's upstream failed (from YARP's <c>ForwarderError</c>).</summary>
internal enum UpstreamError
{
    /// <summary>The media node could not be reached or refused the connection (502).</summary>
    Connect,

    /// <summary>No answer in time (504), or an upgraded socket idle beyond the activity timeout.</summary>
    TimedOut,

    /// <summary>The media node's answer broke off (headers or body).</summary>
    Response,

    /// <summary>The upgraded WebSocket's upstream side failed or went away.</summary>
    Upgrade,

    /// <summary>Anything else YARP reports.</summary>
    Other,
}
