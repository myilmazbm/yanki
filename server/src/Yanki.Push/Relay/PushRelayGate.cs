using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Push;

namespace Yanki.Push.Relay;

/// <summary>
/// The relay's gate (T15 c, docs/protocol.md "Aktarıcı (T15 c)"): sends one prepared push request to one push service
/// whose host is on the relay's own allow-list (<c>Yanki:Push:AllowedHosts</c> of the relay's configuration, checked here
/// whatever the inner node checked), <c>https</c> on port 443 only, to a public address only, with exactly the headers of
/// the closed set, the body's bytes untouched, no redirect followed and nothing waiting past the deadline. Runs on the
/// <c>push-relay</c> node behind its gRPC service; never registered as the node's own <see cref="IPushTransport"/>.
/// </summary>
/// <remarks>
/// <para>Holds nothing between calls but the pool of TLS connections to push services (each opened to an address judged
/// when it was opened). No cookie, no proxy, no automatic decompression, no redirect; the response body is never read.
/// A request the gate cannot express (a value outside the closed set's bounds) is an <see cref="ArgumentException"/>:
/// the gRPC service refuses such a request as <c>INVALID_ARGUMENT</c> before it gets here.</para>
/// <para>A name that resolves to any address outside the public internet (<see cref="RelayAddressRanges"/>) is refused as
/// <see cref="PushRefusal.NotAllowed"/>: a push service never lives there, so the target is not a push service, and the
/// sender should not retry it.</para>
/// </remarks>
public sealed class PushRelayGate : IPushTransport, IDisposable
{
    private const int HttpsPort = 443;

    private readonly PushHostAllowList _allowList;
    private readonly string[] _suffixes;
    private readonly PushRelayEgress _egress;
    private readonly TimeProvider _time;
    private readonly ILogger<PushRelayGate> _logger;
    private readonly SocketsHttpHandler _handler;
    private readonly HttpMessageInvoker _invoker;

    /// <summary>Creates the gate from the relay's settings.</summary>
    public PushRelayGate(IOptions<PushOptions> options, PushRelayEgress egress, TimeProvider timeProvider, ILogger<PushRelayGate> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(egress);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _suffixes = [.. (options.Value.AllowedHosts ?? []).Select(static s => s.ToLowerInvariant())];
        _allowList = new PushHostAllowList(_suffixes);
        _egress = egress;
        _time = timeProvider;
        _logger = logger;
        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PreAuthenticate = false,
            Credentials = null,
            MaxResponseHeadersLength = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectCallback = ConnectAsync,
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    _egress.ValidateServerCertificate(certificate, chain, errors),
            },
        };
        _invoker = new HttpMessageInvoker(_handler, disposeHandler: true);
    }

    /// <summary>The allow-list entry <paramref name="host"/> matches, or <c>-</c>: the only part of a target a log line names.</summary>
    /// <param name="host">A target's host.</param>
    public string SuffixOf(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        string name = host.TrimEnd('.');
        foreach (string suffix in _suffixes)
        {
            if (PushContract.HostMatches(name, suffix))
            {
                return suffix;
            }
        }

        return "-";
    }

    /// <inheritdoc />
    public async Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckBounds(request);

        long started = _time.GetTimestamp();
        PushRefusal refusal = _allowList.Check(request.Target);
        if (refusal == PushRefusal.None && request.Target.HostNameType != UriHostNameType.Dns)
        {
            // An IP literal is never a push service's address (and no suffix can match one).
            refusal = PushRefusal.NotAllowed;
        }

        string suffix = refusal == PushRefusal.None ? SuffixOf(request.Target.IdnHost) : "-";
        if (refusal != PushRefusal.None)
        {
            return Refuse(refusal, suffix, started, exceptionType: "-");
        }

        TimeSpan remaining = request.Deadline - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return Refuse(PushRefusal.Deadline, suffix, started, exceptionType: "-");
        }

        using var deadline = new CancellationTokenSource(remaining, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using HttpRequestMessage message = Build(request);
        try
        {
            using HttpResponseMessage response = await _invoker.SendAsync(message, linked.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
            {
                return Refuse(PushRefusal.Redirect, suffix, started, exceptionType: "-");
            }

            long elapsed = ElapsedMs(started);
            if (status is >= 200 and < 300)
            {
                PushRelayLog.Accepted(_logger, suffix, status, elapsed);
            }
            else
            {
                PushRelayLog.Answered(_logger, suffix, status, elapsed);
            }

            return PushDelivery.Answered(status, RetryAfter(response.Headers.RetryAfter));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            return Refuse(PushRefusal.Deadline, suffix, started, ex.GetType().Name);
        }
        catch (HttpRequestException ex) when (FindInward(ex))
        {
            PushRelayLog.InwardAddress(_logger, suffix);
            return Refuse(PushRefusal.NotAllowed, suffix, started, nameof(InwardAddressException));
        }
        catch (HttpRequestException ex)
        {
            return Refuse(PushRefusal.Unreachable, suffix, started, ex.GetType().Name);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _invoker.Dispose();

    /// <summary>
    /// The request's own bounds (relay.proto): the gRPC service checks them before calling, so a violation here is the
    /// caller's defect, never a push service's answer.
    /// </summary>
    private static void CheckBounds(PushRequest request)
    {
        if (request.Body.Length > PushContract.MaxBodyBytes)
        {
            throw new ArgumentException("The push body is longer than the relay forwards.", nameof(request));
        }

        var seen = new HashSet<PushHeader>();
        foreach (PushHeaderValue header in request.Headers)
        {
            if (!Enum.IsDefined(header.Name) || !seen.Add(header.Name) || !IsHeaderValue(header.Value))
            {
                throw new ArgumentException("A push header is outside the closed set, repeated, or not a plain ASCII value.", nameof(request));
            }
        }
    }

    /// <summary>ASCII from space to tilde, at most <see cref="PushContract.MaxRelayHeaderValueLength"/> characters: no CR, LF or other control.</summary>
    /// <param name="value">A header's value.</param>
    public static bool IsHeaderValue([NotNullWhen(true)] string? value)
    {
        if (value is null || value.Length > PushContract.MaxRelayHeaderValueLength)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c is < ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    private static HttpRequestMessage Build(PushRequest request)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, request.Target)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
            Content = new ReadOnlyMemoryContent(request.Body),
        };
        message.Headers.ExpectContinue = false;
        message.Headers.ConnectionClose = false;
        message.Content.Headers.ContentLength = request.Body.Length;
        foreach (PushHeaderValue header in request.Headers)
        {
            // Validated by CheckBounds: no character that could end the header line.
            bool added = header.Name switch
            {
                PushHeader.ContentEncoding => message.Content.Headers.TryAddWithoutValidation("Content-Encoding", header.Value),
                PushHeader.ContentType => message.Content.Headers.TryAddWithoutValidation("Content-Type", header.Value),
                PushHeader.Ttl => message.Headers.TryAddWithoutValidation("TTL", header.Value),
                PushHeader.Urgency => message.Headers.TryAddWithoutValidation("Urgency", header.Value),
                PushHeader.Topic => message.Headers.TryAddWithoutValidation("Topic", header.Value),
                PushHeader.Authorization => message.Headers.TryAddWithoutValidation("Authorization", header.Value),
                _ => false,
            };
            if (!added)
            {
                message.Dispose();
                throw new ArgumentException("A push header could not be written.", nameof(request));
            }
        }

        return message;
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;

        // The request was checked for https:443 and an allowed name; the connection repeats the facts it relies on.
        if (port != HttpsPort || !_allowList.Matches(host))
        {
            throw new InwardAddressException();
        }

        IPAddress[] addresses = await _egress.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        foreach (IPAddress address in addresses)
        {
            if (!_egress.IsPermitted(address))
            {
                // One inward answer is enough: the name is not a push service's.
                throw new InwardAddressException();
            }
        }

        Exception? last = null;
        foreach (IPAddress address in addresses)
        {
            try
            {
                return await _egress.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                last = ex;
            }
        }

        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static bool FindInward(Exception exception)
    {
        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            if (e is InwardAddressException)
            {
                return true;
            }
        }

        return false;
    }

    private TimeSpan? RetryAfter(RetryConditionHeaderValue? header)
    {
        if (header?.Delta is { } delta)
        {
            return delta > TimeSpan.Zero ? delta : null;
        }

        if (header?.Date is { } date)
        {
            TimeSpan wait = date - _time.GetUtcNow();
            return wait > TimeSpan.Zero ? TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds)) : null;
        }

        return null;
    }

    private PushDelivery Refuse(PushRefusal refusal, string suffix, long started, string exceptionType)
    {
        string reason = refusal.ToString();
        long elapsed = ElapsedMs(started);
        PushRelayLog.Refused(_logger, suffix, reason, elapsed, exceptionType);
        return PushDelivery.Refused(refusal);
    }

    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;

    /// <summary>A connection the gate refused to open: the name is not a push service's (an inward address).</summary>
    private sealed class InwardAddressException : Exception
    {
        public InwardAddressException()
            : base("The relay refused to connect.")
        {
        }
    }
}
