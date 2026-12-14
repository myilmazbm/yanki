using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Push;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The inner node's way to the push relay (M5, T15 c): <see cref="IPushTransport"/> over the relay's one unary call.
/// The inner node always dials, to <c>Yanki:Push:Relay:Url</c>; it presents its cluster certificate
/// (<c>Yanki:Cluster:Certificate</c>, through <see cref="IMeshCertificateProvider"/>, which works with the mesh off too)
/// and accepts only the relay of <c>Yanki:Push:Relay:AllowedThumbprints</c> / <c>AllowedSubjects</c>
/// (<see cref="PushRelayPeerPolicies.Relay"/>). One attempt, no retry; every failure is a <see cref="PushDelivery"/>.
/// </summary>
/// <remarks>
/// <para>Before anything leaves the node the target is checked against this node's allow-list (<c>Yanki:Push:AllowedHosts</c>);
/// the relay checks it again against its own. The call's deadline is the request's deadline plus
/// <see cref="CallMargin"/>, so nothing waits longer than that; the push service's wait is the relay's (<c>deadline_ms</c>).</para>
/// <para>Failures: the relay's own refusals keep their reason; a relay that cannot be reached, whose certificate this node
/// refuses, that refuses this node, that is shutting down or that answers anything but the contract is
/// <see cref="PushRefusal.RelayUnreachable"/>; a call that runs past its deadline is <see cref="PushRefusal.Deadline"/>.
/// An answer outside the contract includes a status outside 100–599; a <c>Retry-After</c> longer than
/// <see cref="MaxRetryAfter"/> is cut to it. A channel that cannot be built (no <c>Relay:Url</c>, a certificate that
/// does not load) is <see cref="PushRefusal.RelayUnreachable"/> too, and is tried again on the next push.
/// Log lines (5640–5659) carry the reason, the gRPC status name, the allow-list entry and the duration.</para>
/// </remarks>
public sealed class PushRelayClient : IPushTransport, IDisposable
{
    /// <summary>Time the call may run past the request's deadline (the relay's own answer after its wait).</summary>
    public static readonly TimeSpan CallMargin = TimeSpan.FromSeconds(3);

    /// <summary>Longest wait for the TCP connection to the relay.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Longest <c>Retry-After</c> passed on to the rule: a push service's longer wait (or a broken relay's) is cut to one
    /// day, past which a web push is stale anyway.
    /// </summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromDays(1);

    private readonly PushOptions _options;
    private readonly PushHostAllowList _allowList;
    private readonly IMeshCertificateProvider _certificate;
    private readonly PushRelayPeerPolicies _policies;
    private readonly TimeProvider _time;
    private readonly ILogger<PushRelayClient> _logger;
    private readonly Lock _channelLock = new();
    private GrpcChannel? _channel;
    private bool _disposed;

    /// <summary>Creates the client; the channel is opened on first use.</summary>
    public PushRelayClient(
        IOptions<PushOptions> options,
        IMeshCertificateProvider certificate,
        PushRelayPeerPolicies policies,
        TimeProvider timeProvider,
        ILogger<PushRelayClient> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        _allowList = new PushHostAllowList(_options.AllowedHosts ?? []);
        _certificate = certificate;
        _policies = policies;
        _time = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        long started = _time.GetTimestamp();
        PushRefusal local = _allowList.Check(request.Target);
        if (local == PushRefusal.None && request.Target.HostNameType != UriHostNameType.Dns)
        {
            local = PushRefusal.NotAllowed;
        }

        if (local != PushRefusal.None)
        {
            return NotDelivered(local, "-", "-", started);
        }

        string suffix = SuffixOf(request.Target.IdnHost);
        TimeSpan remaining = request.Deadline - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
        {
            return NotDelivered(PushRefusal.Deadline, suffix, "-", started);
        }

        PushSendRequest wire = ToWire(request, remaining);
        if (TryGetChannel() is not { } channel)
        {
            return NotDelivered(PushRefusal.RelayUnreachable, suffix, "-", started);
        }

        try
        {
            var client = new PushRelayService.PushRelayServiceClient(channel);
            DateTime callDeadline = (_time.GetUtcNow() + remaining + CallMargin).UtcDateTime;
            PushSendResponse response = await client.SendAsync(wire, deadline: callDeadline, cancellationToken: cancellationToken);
            PushDelivery delivery = response.ResultCase switch
            {
                PushSendResponse.ResultOneofCase.Delivered => FromAnswer(response.Delivered),
                PushSendResponse.ResultOneofCase.Refused => PushDelivery.Refused(PushRelayGrpcService.FromWire(response.Refused.Reason)),
                _ => PushDelivery.Refused(PushRefusal.RelayUnreachable),
            };

            if (delivery.Refusal != PushRefusal.None)
            {
                return NotDelivered(delivery.Refusal, suffix, "OK", started);
            }

            long elapsed = ElapsedMs(started);
            int status = delivery.StatusCode;
            PushRelayClientLog.Delivered(_logger, suffix, status, elapsed);
            return delivery;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded)
        {
            return NotDelivered(PushRefusal.Deadline, suffix, ex.StatusCode.ToString(), started);
        }
        catch (RpcException ex)
        {
            return NotDelivered(PushRefusal.RelayUnreachable, suffix, ex.StatusCode.ToString(), started);
        }
    }

    /// <summary>
    /// <c>yanki doctor</c> on an inner node: dials the relay with this node's certificate, completes mutual TLS and sends
    /// one call the relay refuses before it sends anything (an empty request: <c>INVALID_ARGUMENT</c>). True with that
    /// answer; otherwise the gRPC status that came instead (<c>Unavailable</c> for a refused handshake either way).
    /// </summary>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>Whether the relay answered as itself, and the status it gave.</returns>
    public async Task<(bool Reached, StatusCode Status, string Detail)> ProbeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var client = new PushRelayService.PushRelayServiceClient(GetChannel());
            DateTime deadline = (_time.GetUtcNow() + ConnectTimeout + CallMargin).UtcDateTime;
            _ = await client.SendAsync(new PushSendRequest(), deadline: deadline, cancellationToken: cancellationToken);
            return (false, StatusCode.OK, "the relay accepted an empty request");
        }
        catch (RpcException ex)
        {
            return (ex.StatusCode == StatusCode.InvalidArgument, ex.StatusCode, ex.Status.Detail);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_channelLock)
        {
            _disposed = true;
            _channel?.Dispose();
            _channel = null;
        }
    }

    /// <summary>
    /// The push service's answer as the relay carried it. A status outside 100–599 is no HTTP answer: the relay broke the
    /// contract (<see cref="PushRefusal.RelayUnreachable"/>). A wait longer than <see cref="MaxRetryAfter"/> is cut to it.
    /// </summary>
    internal static PushDelivery FromAnswer(PushServiceAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (answer.StatusCode is < 100 or > 599)
        {
            return PushDelivery.Refused(PushRefusal.RelayUnreachable);
        }

        TimeSpan? retryAfter = answer.RetryAfterSeconds == 0
            ? null
            : TimeSpan.FromSeconds(Math.Min(answer.RetryAfterSeconds, MaxRetryAfter.TotalSeconds));
        return PushDelivery.Answered((int)answer.StatusCode, retryAfter);
    }

    /// <summary>The channel, built on first use; a failed build is not kept (the next call tries again).</summary>
    private GrpcChannel GetChannel()
    {
        lock (_channelLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _channel ??= CreateChannel();
        }
    }

    /// <summary><see cref="GetChannel"/> for a push: a channel that cannot be built is logged (5643) and gives null.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Every failure of a push is a PushDelivery, never an exception (IPushTransport's promise).")]
    private GrpcChannel? TryGetChannel()
    {
        try
        {
            return GetChannel();
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            string type = ex.GetType().Name;
            PushRelayClientLog.ChannelFailed(_logger, type);
            return null;
        }
    }

    private static PushSendRequest ToWire(PushRequest request, TimeSpan remaining)
    {
        if (request.Body.Length > PushContract.MaxBodyBytes)
        {
            throw new ArgumentException("The push body is longer than the relay forwards.", nameof(request));
        }

        var wire = new PushSendRequest
        {
            TargetUrl = request.Target.AbsoluteUri,
            Body = ByteString.CopyFrom(request.Body.Span),
            DeadlineMs = (uint)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, PushContract.MaxRelayDeadlineMs),
        };
        foreach (PushHeaderValue header in request.Headers)
        {
            wire.Headers.Add(new RelayHeader { Name = PushRelayGrpcService.ToWire(header.Name), Value = header.Value });
        }

        if (PushRelayGrpcService.Check(wire) is { } field)
        {
            throw new ArgumentException($"The push request's {field} is outside the relay's bounds.", nameof(request));
        }

        return wire;
    }

    private GrpcChannel CreateChannel()
    {
        string url = _options.Relay?.Url ?? throw new InvalidOperationException("Yanki:Push:Relay:Url is not set.");
        X509Certificate2 certificate = _certificate.GetCertificate();
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            EnableMultipleHttp2Connections = true,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [certificate],
                CertificateRevocationCheckMode = X509RevocationMode.Online,
                RemoteCertificateValidationCallback = (_, peer, chain, errors) => AcceptRelay(peer as X509Certificate2, chain, errors),
            },
        };
        return GrpcChannel.ForAddress(new Uri(url, UriKind.Absolute), new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = true,
            MaxReceiveMessageSize = PushRelayGrpcService.MaxMessageBytes,
            MaxSendMessageSize = PushRelayGrpcService.MaxMessageBytes,
            HttpVersion = HttpVersion.Version20,
        });
    }

    private bool AcceptRelay(X509Certificate2? peer, X509Chain? chain, SslPolicyErrors errors)
    {
        MeshPeerVerdict verdict = _policies.Relay.Evaluate(peer, chain, errors, MeshCertificatePurpose.Server);
        if (MeshPeerCertificatePolicy.IsAccepted(verdict))
        {
            return true;
        }

        string thumbprint = peer?.Thumbprint ?? "-";
        PushRelayClientLog.RelayRefused(_logger, verdict, thumbprint);
        return false;
    }

    private string SuffixOf(string host)
    {
        string name = host.TrimEnd('.');
        foreach (string suffix in _options.AllowedHosts ?? [])
        {
            if (PushContract.HostMatches(name, suffix))
            {
                return suffix.ToLowerInvariant();
            }
        }

        return "-";
    }

    private PushDelivery NotDelivered(PushRefusal refusal, string suffix, string status, long started)
    {
        string reason = refusal.ToString();
        long elapsed = ElapsedMs(started);
        PushRelayClientLog.NotDelivered(_logger, suffix, reason, status, elapsed);
        return PushDelivery.Refused(refusal);
    }

    private long ElapsedMs(long started) => (long)_time.GetElapsedTime(started).TotalMilliseconds;
}

/// <summary>The inner node's relay client log lines (5640–5659).</summary>
internal static partial class PushRelayClientLog
{
    /// <summary>5640: a push that reached no push service's answer (Information).</summary>
    public const int NotDeliveredId = YankiLogEventIds.PushRelayFirst + 40;

    /// <summary>5641: the relay's certificate refused (Warning).</summary>
    public const int RelayRefusedId = YankiLogEventIds.PushRelayFirst + 41;

    /// <summary>5642: the push service answered through the relay (Debug).</summary>
    public const int DeliveredId = YankiLogEventIds.PushRelayFirst + 42;

    /// <summary>5643: the channel to the relay could not be built (Warning).</summary>
    public const int ChannelFailedId = YankiLogEventIds.PushRelayFirst + 43;

    [LoggerMessage(EventId = NotDeliveredId, Level = LogLevel.Information,
        Message = "Push to {Suffix} not delivered through the relay: {Reason} (gRPC status {Status}) after {ElapsedMs} ms.")]
    public static partial void NotDelivered(ILogger logger, string suffix, string reason, string status, long elapsedMs);

    [LoggerMessage(EventId = RelayRefusedId, Level = LogLevel.Warning,
        Message = "The push relay's certificate was refused: {Verdict} (thumbprint {Thumbprint}). This node accepts only the relay of Yanki:Push:Relay:AllowedThumbprints and AllowedSubjects.")]
    public static partial void RelayRefused(ILogger logger, MeshPeerVerdict verdict, string thumbprint);

    [LoggerMessage(EventId = DeliveredId, Level = LogLevel.Debug,
        Message = "Push to {Suffix} answered {StatusCode} through the relay after {ElapsedMs} ms.")]
    public static partial void Delivered(ILogger logger, string suffix, int statusCode, long elapsedMs);

    [LoggerMessage(EventId = ChannelFailedId, Level = LogLevel.Warning,
        Message = "The channel to the push relay could not be built ({ExceptionType}): check Yanki:Push:Relay:Url and Yanki:Cluster:Certificate. The next push tries again.")]
    public static partial void ChannelFailed(ILogger logger, string exceptionType);
}
