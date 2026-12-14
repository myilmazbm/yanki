using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;

namespace Yanki.Push.Relay;

/// <summary>
/// The relay's log lines (5600–5699, m5-push-relay). A line names the allow-list entry that matched (or <c>-</c>), the
/// push service's status or the refusal reason, and the duration; never the target address, its path or query, a header
/// value, the body, an address the name resolved to, or an exception's message (only its type). The gate's category is
/// <c>Yanki.Push.Relay.PushRelayGate</c>.
/// </summary>
/// <remarks>
/// Ranges: 5600–5619 the gate (this assembly); 5620–5639 the relay's gRPC service and 5640–5659 the inner node's relay
/// client (<c>Yanki.Realtime.Cluster</c>); 5660–5679 the host (listener, start, doctor; <c>Yanki.Server</c>).
/// </remarks>
public static partial class PushRelayLog
{
    /// <summary>5600: the push service accepted a relayed request, 2xx (Debug).</summary>
    public const int AcceptedId = YankiLogEventIds.PushRelayFirst;

    /// <summary>5601: the gate refused a request or the exchange ended without an answer (Information).</summary>
    public const int RefusedId = YankiLogEventIds.PushRelayFirst + 1;

    /// <summary>5602: an allowed name resolved to an address the relay never connects to (Warning).</summary>
    public const int InwardAddressId = YankiLogEventIds.PushRelayFirst + 2;

    /// <summary>5603: the push service answered a relayed request with a status other than 2xx (Information).</summary>
    public const int AnsweredId = YankiLogEventIds.PushRelayFirst + 3;

    /// <summary>First id of the relay's gRPC service (Yanki.Realtime).</summary>
    public const int ServiceFirst = YankiLogEventIds.PushRelayFirst + 20;

    /// <summary>First id of the inner node's relay client (Yanki.Realtime).</summary>
    public const int ClientFirst = YankiLogEventIds.PushRelayFirst + 40;

    /// <summary>First id of the host's relay lines (Yanki.Server).</summary>
    public const int HostFirst = YankiLogEventIds.PushRelayFirst + 60;

    [LoggerMessage(EventId = AcceptedId, Level = LogLevel.Debug,
        Message = "Push relayed to {Suffix}: the push service answered {StatusCode} after {ElapsedMs} ms.")]
    internal static partial void Accepted(ILogger logger, string suffix, int statusCode, long elapsedMs);

    [LoggerMessage(EventId = AnsweredId, Level = LogLevel.Information,
        Message = "Push relayed to {Suffix}: the push service answered {StatusCode} after {ElapsedMs} ms.")]
    internal static partial void Answered(ILogger logger, string suffix, int statusCode, long elapsedMs);

    [LoggerMessage(EventId = RefusedId, Level = LogLevel.Information,
        Message = "Push not relayed to {Suffix}: {Reason} after {ElapsedMs} ms ({ExceptionType}).")]
    internal static partial void Refused(ILogger logger, string suffix, string reason, long elapsedMs, string exceptionType);

    [LoggerMessage(EventId = InwardAddressId, Level = LogLevel.Warning,
        Message = "Push not relayed to {Suffix}: the name resolved to an address inside a private, loopback, link-local or reserved range; the relay connects only to public addresses. Check the DMZ's DNS.")]
    internal static partial void InwardAddress(ILogger logger, string suffix);
}
