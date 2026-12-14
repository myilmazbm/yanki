using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Media;
using Yarp.ReverseProxy.Forwarder;

namespace Yanki.Media.Proxy;

/// <summary>
/// T7 with P9: the signalling proxy. Every request under <c>/media</c> ends here and is decided here; nothing under
/// <c>/media</c> reaches the web application's fallback or its <c>PublicUrl</c> redirect. A request is forwarded only
/// when all of these hold, in this order, and answered at once otherwise (nothing is opened upstream):
/// <list type="number">
/// <item>its first segment is a configured node's name (else 404) and the rest is one of the four signalling routes
/// (else 404); <c>/media/{node}</c> itself answers a <c>HEAD</c> with 200 (the library's reachability check) and nothing
/// else (405);</item>
/// <item>the method is the library's: a WebSocket handshake (HTTP/1.1 upgrade or HTTP/2 extended CONNECT) on the two
/// connection routes, a plain <c>GET</c> on the two validation routes (else 405), without a body (else 400);</item>
/// <item>this node is not draining (else 503: the library resumes through another node);</item>
/// <item>the query holds exactly one <c>access_token</c> of a token's shape (else 401, without reading the key), the
/// node's key can be read through <see cref="IMediaNodeKeyStore"/> (else 503, also when the database is away), and the
/// token's envelope holds (<see cref="MediaTokenEnvelope"/>: else
/// 401).</item>
/// </list>
/// The upstream address is the configured node's <c>Url</c> with one of four constant paths and the client's query;
/// nothing the client sends (path, <c>Host</c>, an absolute request target, a header) can choose or alter it. Headers
/// follow <see cref="MediaSignalTransformer"/>. A media node that refuses the connection or does not answer gives the
/// client 502 or 504 (the library counts it as a failed resume and tries again, docs/spike-media.md §6 f); one that goes
/// away under a running WebSocket ends the client's connection at once.
/// </summary>
/// <remarks>
/// <para><b>Lifetime.</b> A proxied WebSocket lives as long as the call. It holds no thread: YARP copies both directions
/// asynchronously. When the node begins to drain (<see cref="IDrainCoordinator.DrainToken"/>, or the host's stop if no
/// drain runs), every proxied request is aborted at once, so none holds the stop until the shutdown timeout; requests
/// arriving during the drain are answered 503.</para>
/// <para><b>The token never reaches a log.</b> This class logs only <see cref="MediaProxyLog"/>'s lines. YARP's own
/// categories are closed in the node's logging configuration (its forwarding line writes the whole upstream address at
/// Information). The invoker is built here, not through <c>IHttpClientFactory</c>, whose logging handler writes request
/// addresses.</para>
/// </remarks>
internal sealed class MediaSignalProxy : IDisposable
{
    /// <summary>How long a media node may take to accept the TCP connection (a dead node answers 502 after at most this).</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// YARP's idle limit, reset by every frame. The library sends a ping every five seconds and gives up after fifteen
    /// (LiveKit 1.14.0, <c>PingIntervalSeconds</c>, <c>PingTimeoutSeconds</c>); YARP's default of 100 seconds is kept
    /// and written down here.
    /// </summary>
    public static readonly TimeSpan ActivityTimeout = TimeSpan.FromSeconds(100);

    private const string TokenParameter = "access_token";
    private const string UnknownNodeName = "-";
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private static readonly ForwarderRequestConfig RequestConfig = new()
    {
        ActivityTimeout = ActivityTimeout,
        Version = HttpVersion.Version11,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    private readonly IHttpForwarder _forwarder;
    private readonly IMediaNodeKeyStore _keys;
    private readonly IDrainCoordinator _drain;
    private readonly TimeProvider _time;
    private readonly ILogger<MediaSignalProxy> _logger;
    private readonly MediaProxyMetrics _metrics;
    private readonly HttpMessageInvoker _invoker;
    private readonly Dictionary<string, string> _nodes;
    private readonly ConcurrentDictionary<string, LogRateGate> _upstreamGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LogRateGate> _keyGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<HttpContext, byte> _inFlight = new();
    private readonly CancellationTokenRegistration _onDrain;
    private readonly CancellationTokenRegistration _onStopping;
    private int _closing;

    public MediaSignalProxy(
        IHttpForwarder forwarder,
        IMediaNodeKeyStore keys,
        IDrainCoordinator drain,
        IHostApplicationLifetime lifetime,
        IOptions<MediaOptions> media,
        TimeProvider time,
        MediaProxyMetrics metrics,
        ILogger<MediaSignalProxy> logger)
    {
        ArgumentNullException.ThrowIfNull(forwarder);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(drain);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(media);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);

        _forwarder = forwarder;
        _keys = keys;
        _drain = drain;
        _time = time;
        _metrics = metrics;
        _logger = logger;

        // Validated at start (ValidateMediaOptions): unique names of a-z, 0-9 and '-', absolute http(s) addresses.
        _nodes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (MediaNodeOptions? node in media.Value.Nodes ?? [])
        {
            if (node is not null && CallContract.IsMediaNodeName(node.Name))
            {
                _nodes[node.Name] = node.Url;
            }
        }

        _invoker = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            ConnectTimeout = ConnectTimeout,
            EnableMultipleHttp2Connections = true,
        });

        _onDrain = drain.DrainToken.Register(static state => ((MediaSignalProxy)state!).CloseAll(), this);
        _onStopping = lifetime.ApplicationStopping.Register(static state => ((MediaSignalProxy)state!).CloseAll(), this);
    }

    /// <summary>True once the drain or the stop began: nothing more is forwarded.</summary>
    private bool Closing => Volatile.Read(ref _closing) != 0 || _drain.IsDraining;

    /// <summary>The endpoint's handler for every request under <c>/media</c>.</summary>
    public async Task HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        SignalRoute route = MediaSignalPaths.Parse(context.GetRouteValue("rest") as string, out string? name);
        if (name is null || !_nodes.TryGetValue(name, out string? upstream))
        {
            Refuse(context, null, route, name is null ? RefusalReason.UnknownPath : RefusalReason.UnknownNode);
            return;
        }

        if (route == SignalRoute.None)
        {
            Refuse(context, name, route, RefusalReason.UnknownPath);
            return;
        }

        HttpRequest request = context.Request;
        if (route == SignalRoute.Prefix)
        {
            if (HttpMethods.IsHead(request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.Headers.CacheControl = "no-store";
            }
            else
            {
                Refuse(context, name, route, RefusalReason.Method);
            }

            return;
        }

        if (!MethodFits(context, route))
        {
            Refuse(context, name, route, RefusalReason.Method);
            return;
        }

        // An HTTP/2 GET whose HEADERS frame lacks END_STREAM carries DATA frames without either header; the server knows
        // it can have a body. Not on a connection route: an extended CONNECT's stream is open by its nature.
        if (request.ContentLength is > 0 || request.Headers.TransferEncoding.Count > 0 ||
            (!MediaSignalPaths.IsConnection(route) && context.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: true }))
        {
            Refuse(context, name, route, RefusalReason.Body);
            return;
        }

        if (Closing)
        {
            Refuse(context, name, route, RefusalReason.Draining);
            return;
        }

        Microsoft.Extensions.Primitives.StringValues tokens = request.Query[TokenParameter];
        if (tokens.Count != 1 || string.IsNullOrEmpty(tokens[0]))
        {
            Refuse(context, name, route, RefusalReason.TokenMissing);
            return;
        }

        // The shape first: a value that cannot be a token is refused without reading the key (and the database).
        if (MediaTokenEnvelope.CheckShape(tokens[0]!) != TokenCheck.Valid)
        {
            Refuse(context, name, route, RefusalReason.TokenInvalid);
            return;
        }

        MediaNodeKey? key = await ReadKeyAsync(name, context.RequestAborted);
        if (key is null)
        {
            Refuse(context, name, route, RefusalReason.KeyUnavailable);
            return;
        }

        switch (MediaTokenEnvelope.Check(tokens[0]!, key, _time.GetUtcNow()))
        {
            case TokenCheck.Valid:
                break;
            case TokenCheck.Expired:
                Refuse(context, name, route, RefusalReason.TokenExpired);
                return;
            default:
                Refuse(context, name, route, RefusalReason.TokenInvalid);
                return;
        }

        await ForwardAsync(context, name, upstream, route);
    }

    public void Dispose()
    {
        _onDrain.Dispose();
        _onStopping.Dispose();
        _invoker.Dispose();
    }

    /// <summary>The library's methods: a WebSocket handshake on a connection route, a plain GET on a validation route.</summary>
    private static bool MethodFits(HttpContext context, SignalRoute route)
    {
        HttpRequest request = context.Request;
        IHttpExtendedConnectFeature? connect = context.Features.Get<IHttpExtendedConnectFeature>();
        bool extendedConnect = connect is { IsExtendedConnect: true };
        bool upgrade = HttpMethods.IsGet(request.Method) &&
                       context.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true };

        if (MediaSignalPaths.IsConnection(route))
        {
            if (extendedConnect)
            {
                return string.Equals(connect!.Protocol, "websocket", StringComparison.OrdinalIgnoreCase);
            }

            return upgrade && string.Equals(request.Headers.Upgrade.ToString(), "websocket", StringComparison.OrdinalIgnoreCase);
        }

        return HttpMethods.IsGet(request.Method) && !upgrade && !extendedConnect;
    }

    private async ValueTask<MediaNodeKey?> ReadKeyAsync(string node, CancellationToken cancellationToken)
    {
        string? failure;
        try
        {
            MediaNodeKey? key = await _keys.GetAsync(node, cancellationToken);
            if (key is not null)
            {
                return key;
            }

            failure = "no key is set";
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // The client went away; SqlClient reports a cancelled command as a SqlException ("Operation cancelled by user").
            throw new OperationCanceledException(null, ex, cancellationToken);
        }
        catch (DbException)
        {
            // The store reads SQL on a cache miss (SqlClusterSecretStore): a database that is away is a 503, not a 500.
            failure = "the database is unavailable";
        }
        catch (DataUnavailableException)
        {
            failure = "the database is unavailable";
        }
        catch (InvalidOperationException)
        {
            // Raised both when this node has no secret protection and when the connection pool is exhausted.
            failure = "no secret protection on this node, or no free database connection";
        }
        catch (CryptographicException)
        {
            failure = "the stored key cannot be unprotected here";
        }

        LogRateGate gate = _keyGates.GetOrAdd(node, _ => new LogRateGate(LogInterval, _time));
        if (_logger.IsEnabled(LogLevel.Warning) && gate.TryEnter(out long suppressed))
        {
            MediaProxyLog.KeyUnavailable(_logger, node, failure, suppressed);
        }

        return null;
    }

    private async Task ForwardAsync(HttpContext context, string node, string upstream, SignalRoute route)
    {
        bool connection = MediaSignalPaths.IsConnection(route);
        bool upgraded = false;
        var transformer = new MediaSignalTransformer(route, () =>
        {
            upgraded = true;
            _metrics.Opened(route);
        });

        _inFlight[context] = 0;
        long started = _time.GetTimestamp();
        ForwarderError error;
        try
        {
            // Re-checked after the registration: a drain that began in between has already looked at the set.
            if (Closing)
            {
                context.Abort();
                return;
            }

            error = await _forwarder.SendAsync(context, upstream, _invoker, RequestConfig, transformer, context.RequestAborted);
        }
        finally
        {
            _inFlight.TryRemove(context, out _);
            if (upgraded)
            {
                _metrics.Closed();
            }
        }

        long elapsedMs = (long)_time.GetElapsedTime(started).TotalMilliseconds;
        bool closedByDrain = Closing;
        UpstreamError? failure = error == ForwarderError.None || closedByDrain ? null : Classify(error);
        string outcome = error == ForwarderError.None ? "completed"
            : closedByDrain ? "closed_by_drain"
            : failure is null ? "client_closed"
            : "upstream_" + MediaProxyMetrics.Name(failure.Value);

        if (failure is { } failed)
        {
            _metrics.UpstreamFailed(failed);
            LogUpstreamFailure(context, node, route, failed, elapsedMs);
        }

        string routeName = MediaSignalPaths.Name(route);
        if (connection && upgraded)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                MediaProxyLog.ConnectionEnded(_logger, node, routeName, outcome, elapsedMs);
            }
        }
        else if (_logger.IsEnabled(LogLevel.Debug))
        {
            MediaProxyLog.ValidationForwarded(_logger, node, routeName, context.Response.StatusCode, outcome, elapsedMs);
        }
    }

    /// <summary>
    /// The upstream's failures; null for the client's side (it went away or cancelled), which is not the media node's
    /// failure and is not counted.
    /// </summary>
    private static UpstreamError? Classify(ForwarderError error) => error switch
    {
        ForwarderError.Request or ForwarderError.RequestCreation or ForwarderError.NoAvailableDestinations => UpstreamError.Connect,
        ForwarderError.RequestTimedOut or ForwarderError.UpgradeActivityTimeout => UpstreamError.TimedOut,
        ForwarderError.ResponseHeaders or ForwarderError.ResponseBodyDestination or ForwarderError.RequestBodyDestination => UpstreamError.Response,
        ForwarderError.UpgradeRequestDestination or ForwarderError.UpgradeResponseDestination => UpstreamError.Upgrade,
        ForwarderError.RequestCanceled or ForwarderError.RequestBodyCanceled or ForwarderError.RequestBodyClient or
            ForwarderError.ResponseBodyCanceled or ForwarderError.ResponseBodyClient or ForwarderError.UpgradeRequestCanceled or
            ForwarderError.UpgradeRequestClient or ForwarderError.UpgradeResponseCanceled or ForwarderError.UpgradeResponseClient => null,
        _ => UpstreamError.Other,
    };

    private void LogUpstreamFailure(HttpContext context, string node, SignalRoute route, UpstreamError failure, long elapsedMs)
    {
        LogRateGate gate = _upstreamGates.GetOrAdd(node, _ => new LogRateGate(LogInterval, _time));
        if (!_logger.IsEnabled(LogLevel.Warning) || !gate.TryEnter(out long suppressed))
        {
            return;
        }

        // The exception's type and a socket's error code only: a message may carry an address, and is in the system's
        // language besides.
        Exception? exception = context.Features.Get<IForwarderErrorFeature>()?.Exception;
        string exceptionType = exception?.GetType().Name ?? "none";
        string socketError = FindSocketError(exception);
        string routeName = MediaSignalPaths.Name(route);
        string errorName = MediaProxyMetrics.Name(failure);
        int status = context.Response.StatusCode;
        MediaProxyLog.UpstreamFailed(_logger, node, routeName, errorName, exceptionType, socketError, status, elapsedMs, suppressed);
    }

    private static string FindSocketError(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket)
            {
                return socket.SocketErrorCode.ToString();
            }
        }

        return "none";
    }

    private void Refuse(HttpContext context, string? node, SignalRoute route, RefusalReason reason)
    {
        int status = reason switch
        {
            RefusalReason.UnknownNode or RefusalReason.UnknownPath => StatusCodes.Status404NotFound,
            RefusalReason.Method => StatusCodes.Status405MethodNotAllowed,
            RefusalReason.Body => StatusCodes.Status400BadRequest,
            RefusalReason.TokenMissing or RefusalReason.TokenInvalid or RefusalReason.TokenExpired => StatusCodes.Status401Unauthorized,
            _ => StatusCodes.Status503ServiceUnavailable,
        };

        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        _metrics.Refuse(reason);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            // A node name is logged only when it is a configured one: the client's text is never written.
            string routeName = MediaSignalPaths.Name(route);
            string reasonName = MediaProxyMetrics.Name(reason);
            MediaProxyLog.Refused(_logger, node ?? UnknownNodeName, routeName, reasonName, status);
        }
    }

    /// <summary>The drain (or the stop) began: abort every proxied request now, so none holds the stop.</summary>
    private void CloseAll()
    {
        bool first = Interlocked.Exchange(ref _closing, 1) == 0;
        long count = 0;
        foreach (HttpContext context in _inFlight.Keys)
        {
            context.Abort();
            count++;
        }

        if (first && count > 0 && _logger.IsEnabled(LogLevel.Information))
        {
            MediaProxyLog.DrainClosing(_logger, count);
        }
    }
}
