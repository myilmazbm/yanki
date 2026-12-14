using System.Net.Security;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Yanki.Cluster.V1;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Push;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The relay's one service (M5, T15 c; <c>api/proto/yanki/cluster/v1/relay.proto</c>): served on the relay's own
/// listener only (mutual TLS; the host's port gate), never on the mesh port or a client port. It checks the dialling
/// inner node's certificate again (the listener's callback is not the only gate), checks the request's bounds
/// (<c>INVALID_ARGUMENT</c>, nothing sent), and hands the request to the gate it was built with, the relay's
/// <c>PushRelayGate</c>, never the node's own <see cref="IPushTransport"/>.
/// </summary>
/// <remarks>
/// Log lines (5620–5639) carry a field name, a verdict, a certificate thumbprint; never the target, a header value or
/// the body. An error's detail text names a field, never its value.
/// </remarks>
public sealed class PushRelayGrpcService : PushRelayService.PushRelayServiceBase
{
    /// <summary>Largest relay message either side reads or writes: a 2048-character target, six 4096-character header values and a 4096-byte body, with room.</summary>
    public const int MaxMessageBytes = 64 * 1024;

    private readonly IPushTransport _gate;
    private readonly PushRelayPeerPolicies _policies;
    private readonly IDrainCoordinator _drain;
    private readonly TimeProvider _time;
    private readonly ILogger<PushRelayGrpcService> _logger;

    /// <summary>Creates the service around the relay's gate.</summary>
    /// <param name="gate">The relay's gate (<c>PushRelayGate</c>).</param>
    /// <param name="policies">The relay connection's certificate policies.</param>
    /// <param name="drain">The node's drain: a draining relay answers <c>UNAVAILABLE</c>.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="logger">The service's logger.</param>
    public PushRelayGrpcService(
        IPushTransport gate,
        PushRelayPeerPolicies policies,
        IDrainCoordinator drain,
        TimeProvider timeProvider,
        ILogger<PushRelayGrpcService> logger)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(drain);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _gate = gate;
        _policies = policies;
        _drain = drain;
        _time = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task<PushSendResponse> Send(PushSendRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        HttpContext http = context.GetHttpContext();
        var peer = http.Connection.ClientCertificate;
        MeshPeerVerdict verdict = Judge(peer);
        if (!MeshPeerCertificatePolicy.IsAccepted(verdict))
        {
            string thumbprint = peer?.Thumbprint ?? "-";
            PushRelayServiceLog.ClientRefused(_logger, verdict, thumbprint);
            throw new RpcException(new Status(StatusCode.Unauthenticated, "The inner node is not authenticated."));
        }

        if (_drain.IsDraining)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "The relay is shutting down."));
        }

        if (Check(request) is { } field)
        {
            PushRelayServiceLog.OutsideBounds(_logger, field);
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"The request's {field} is outside the relay's bounds."));
        }

        var target = new Uri(request.TargetUrl, UriKind.Absolute);
        var headers = new List<PushHeaderValue>(request.Headers.Count);
        foreach (RelayHeader header in request.Headers)
        {
            headers.Add(new PushHeaderValue(ToPushHeader(header.Name), header.Value));
        }

        var push = new PushRequest(
            target,
            headers,
            request.Body.Memory,
            _time.GetUtcNow().AddMilliseconds(request.DeadlineMs));
        PushDelivery delivery = await _gate.SendAsync(push, context.CancellationToken);
        return ToResponse(delivery);
    }

    /// <summary>
    /// The connection's certificate judged again, without a network fetch: the listener's TLS callback already applied
    /// the revocation rule to this connection, and a DMZ relay usually cannot reach the inner CA's revocation lists (a
    /// fetch on every call would stall it). Identity, validity, usage and the chain itself are judged here as there.
    /// </summary>
    private MeshPeerVerdict Judge(System.Security.Cryptography.X509Certificates.X509Certificate2? peer)
    {
        if (peer is null)
        {
            return MeshPeerVerdict.Missing;
        }

        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid(MeshPeerCertificatePolicy.ClientAuthenticationOid));
        SslPolicyErrors errors = chain.Build(peer) ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors;
        return _policies.InnerNodes.Evaluate(peer, chain, errors, MeshCertificatePurpose.Client);
    }

    /// <summary>
    /// The first field of <paramref name="request"/> outside relay.proto's bounds, or null: a target that is not an
    /// absolute ASCII URL of at most 2048 characters with a host and without user information or fragment, an
    /// unspecified, unknown or repeated header name, a header value that is not plain ASCII or longer than 4096
    /// characters, a body longer than 4096 bytes, a deadline outside 1–30000 ms. Scheme, port and host are the gate's
    /// refusals, not bounds.
    /// </summary>
    /// <param name="request">The request.</param>
    public static string? Check(PushSendRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        string url = request.TargetUrl;
        if (url.Length is 0 or > PushContract.MaxEndpointLength ||
            url.Any(static c => c is < '!' or > '~') ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? target) ||
            target.Host.Length == 0 ||
            target.UserInfo.Length > 0 ||
            target.Fragment.Length > 0 ||
            url.Contains('#', StringComparison.Ordinal))
        {
            return "target_url";
        }

        var seen = new HashSet<RelayHeaderName>();
        foreach (RelayHeader header in request.Headers)
        {
            if (header.Name == RelayHeaderName.Unspecified || !Enum.IsDefined(header.Name) || !seen.Add(header.Name))
            {
                return "headers.name";
            }

            if (header.Value.Length > PushContract.MaxRelayHeaderValueLength || header.Value.Any(static c => c is < ' ' or > '~'))
            {
                return "headers.value";
            }
        }

        if (request.Body.Length > PushContract.MaxBodyBytes)
        {
            return "body";
        }

        if (request.DeadlineMs is 0 or > PushContract.MaxRelayDeadlineMs)
        {
            return "deadline_ms";
        }

        return null;
    }

    /// <summary>The wire name of a header of the closed set.</summary>
    public static RelayHeaderName ToWire(PushHeader header) => header switch
    {
        PushHeader.Ttl => RelayHeaderName.Ttl,
        PushHeader.Urgency => RelayHeaderName.Urgency,
        PushHeader.Topic => RelayHeaderName.Topic,
        PushHeader.ContentEncoding => RelayHeaderName.ContentEncoding,
        PushHeader.ContentType => RelayHeaderName.ContentType,
        PushHeader.Authorization => RelayHeaderName.Authorization,
        _ => throw new ArgumentOutOfRangeException(nameof(header)),
    };

    /// <summary>The wire's refusal reason as the seam's (RELAY_UNREACHABLE is never on the wire).</summary>
    public static PushRefusal FromWire(RelayRefusalReason reason) => reason switch
    {
        RelayRefusalReason.NotAllowed => PushRefusal.NotAllowed,
        RelayRefusalReason.NotHttps443 => PushRefusal.NotHttps443,
        RelayRefusalReason.Redirect => PushRefusal.Redirect,
        RelayRefusalReason.Deadline => PushRefusal.Deadline,
        RelayRefusalReason.Unreachable => PushRefusal.Unreachable,
        _ => PushRefusal.RelayUnreachable,
    };

    private static PushHeader ToPushHeader(RelayHeaderName name) => name switch
    {
        RelayHeaderName.Ttl => PushHeader.Ttl,
        RelayHeaderName.Urgency => PushHeader.Urgency,
        RelayHeaderName.Topic => PushHeader.Topic,
        RelayHeaderName.ContentEncoding => PushHeader.ContentEncoding,
        RelayHeaderName.ContentType => PushHeader.ContentType,
        RelayHeaderName.Authorization => PushHeader.Authorization,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static PushSendResponse ToResponse(PushDelivery delivery)
    {
        if (delivery.Refusal == PushRefusal.None)
        {
            uint retry = delivery.RetryAfter is { } wait
                ? (uint)Math.Clamp(Math.Ceiling(wait.TotalSeconds), 0, uint.MaxValue)
                : 0;
            return new PushSendResponse
            {
                Delivered = new PushServiceAnswer { StatusCode = (uint)delivery.StatusCode, RetryAfterSeconds = retry },
            };
        }

        RelayRefusalReason reason = delivery.Refusal switch
        {
            PushRefusal.NotAllowed => RelayRefusalReason.NotAllowed,
            PushRefusal.NotHttps443 => RelayRefusalReason.NotHttps443,
            PushRefusal.Redirect => RelayRefusalReason.Redirect,
            PushRefusal.Deadline => RelayRefusalReason.Deadline,
            _ => RelayRefusalReason.Unreachable,
        };
        return new PushSendResponse { Refused = new RelayRefusal { Reason = reason } };
    }
}

/// <summary>The relay service's log lines (5620–5639).</summary>
internal static partial class PushRelayServiceLog
{
    /// <summary>5620: a request outside relay.proto's bounds, refused INVALID_ARGUMENT (Information).</summary>
    public const int OutsideBoundsId = YankiLogEventIds.PushRelayFirst + 20;

    /// <summary>5621: a dialling node's certificate refused (Warning).</summary>
    public const int ClientRefusedId = YankiLogEventIds.PushRelayFirst + 21;

    [LoggerMessage(EventId = OutsideBoundsId, Level = LogLevel.Information,
        Message = "Push relay request refused as INVALID_ARGUMENT: its {Field} is outside the bounds; nothing was sent.")]
    public static partial void OutsideBounds(ILogger logger, string field);

    [LoggerMessage(EventId = ClientRefusedId, Level = LogLevel.Warning,
        Message = "Push relay refused a dialling node's certificate: {Verdict} (thumbprint {Thumbprint}). Only the inner nodes of Yanki:Push:Relay:AllowedClientThumbprints and AllowedClientSubjects are served.")]
    public static partial void ClientRefused(ILogger logger, MeshPeerVerdict verdict, string thumbprint);
}
