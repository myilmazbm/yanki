namespace Yanki.Core.Push;

/// <summary>
/// M5 (T15 c): sends one prepared request to one push endpoint and returns the push service's status, or the reason it
/// was not sent. The request is complete when it arrives here: the body is already encrypted (RFC 8291) and the
/// authorization header already signed (RFC 8292) on the inner node; this seam adds nothing and keeps nothing.
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-push-relay (the relay's client: a unary call to the <c>push-relay</c> node in the DMZ,
/// dialled by the inner node; the default when <c>Yanki:Push:DirectSend</c> is off) and m5-push-core (the direct
/// sender behind <c>Yanki:Push:DirectSend</c>, and the fake push service for tests). Exactly one is registered, chosen
/// by the settings. <b>Called by</b> m5-push-core's sender (the push rule's job on an <c>api</c> node), never on the
/// send path of a message.</para>
/// <para><b>Promises.</b> One attempt, no retry: the caller owns retries (it reads <see cref="PushDelivery.RetryAfter"/>)
/// and removes a subscription the service calls gone (404, 410) through <see cref="IPushSubscriptionStore"/>. The target
/// is checked against the allow-list (<see cref="PushHostAllowList"/>) before anything leaves the node, and again at the
/// relay; a redirect is never followed. Nothing waits past <see cref="PushRequest.Deadline"/>. Cancellation ends the
/// attempt with <see cref="OperationCanceledException"/>; every other failure is a <see cref="PushDelivery"/>, not an
/// exception. Not idempotent: two calls are two pushes (the push service may show both).</para>
/// <para><b>What it may log.</b> The refusal reason, the status code, the elapsed time and the target's host suffix
/// entry that matched (never the target URL, its path or query, a header value, the body, or who the push is for).</para>
/// </remarks>
public interface IPushTransport
{
    /// <summary>Sends <paramref name="request"/> once.</summary>
    Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The headers a push request may carry: a closed set (T15 c). The ones Web Push needs today and an authorization header
/// for M6's providers. Anything else cannot be expressed, so cannot be sent.
/// </summary>
public enum PushHeader
{
    /// <summary><c>TTL</c> (RFC 8030 §5.2), seconds.</summary>
    Ttl = 0,

    /// <summary><c>Urgency</c> (RFC 8030 §5.3).</summary>
    Urgency = 1,

    /// <summary><c>Topic</c> (RFC 8030 §5.4).</summary>
    Topic = 2,

    /// <summary><c>Content-Encoding</c> (<c>aes128gcm</c>, RFC 8291).</summary>
    ContentEncoding = 3,

    /// <summary><c>Content-Type</c>.</summary>
    ContentType = 4,

    /// <summary><c>Authorization</c> (VAPID, RFC 8292; M6's providers' bearer token). A credential: never logged.</summary>
    Authorization = 5,
}

/// <summary>One header of a push request.</summary>
/// <param name="Name">From the closed set.</param>
/// <param name="Value">The header's value; ASCII.</param>
public sealed record PushHeaderValue(PushHeader Name, string Value)
{
    /// <summary>Names the header only: a value can be a credential.</summary>
    public override string ToString() => $"PushHeaderValue {{ Name = {Name} }}";
}

/// <summary>One prepared push request.</summary>
/// <param name="Target">The push endpoint: an <c>https</c> URL on port 443 whose host is on the allow-list.</param>
/// <param name="Headers">The headers to send, from the closed set.</param>
/// <param name="Body">The body's bytes, already encrypted for web push; never inspected.</param>
/// <param name="Deadline">The instant after which the attempt is abandoned (<see cref="PushRefusal.Deadline"/>).</param>
public sealed record PushRequest(Uri Target, IReadOnlyList<PushHeaderValue> Headers, ReadOnlyMemory<byte> Body, DateTimeOffset Deadline)
{
    /// <summary>Says nothing about the target or the body: the endpoint identifies a person's browser.</summary>
    public override string ToString() => $"PushRequest {{ Headers = {Headers.Count}, BodyBytes = {Body.Length} }}";
}

/// <summary>Why a push request was not sent (or got no answer). The relay's own refusals (T15 c) and the transport's.</summary>
public enum PushRefusal
{
    /// <summary>Not refused: the push service answered (<see cref="PushDelivery.StatusCode"/>).</summary>
    None = 0,

    /// <summary>The target's host is not on the allow-list.</summary>
    NotAllowed = 1,

    /// <summary>The target is not <c>https</c> on port 443.</summary>
    NotHttps443 = 2,

    /// <summary>The push service answered with a redirect; it was not followed.</summary>
    Redirect = 3,

    /// <summary>The deadline passed before the push service answered.</summary>
    Deadline = 4,

    /// <summary>The push service could not be reached (name resolution, connection, TLS).</summary>
    Unreachable = 5,

    /// <summary>The relay itself could not be reached or refused this node (a transport failure of the relay's client; never on the relay's wire).</summary>
    RelayUnreachable = 6,
}

/// <summary>The result of one push attempt.</summary>
/// <param name="Refusal"><see cref="PushRefusal.None"/> when the push service answered.</param>
/// <param name="StatusCode">The push service's HTTP status code when it answered; 0 otherwise.</param>
/// <param name="RetryAfter">The service's <c>Retry-After</c> (429, 503) when it gave one.</param>
public sealed record PushDelivery(PushRefusal Refusal, int StatusCode, TimeSpan? RetryAfter)
{
    /// <summary>The push service accepted the message (2xx).</summary>
    public bool Accepted => Refusal == PushRefusal.None && StatusCode is >= 200 and < 300;

    /// <summary>The push service says the subscription no longer exists (404, 410): remove it.</summary>
    public bool SubscriptionGone => Refusal == PushRefusal.None && StatusCode is 404 or 410;

    /// <summary>An answer from the push service.</summary>
    public static PushDelivery Answered(int statusCode, TimeSpan? retryAfter = null) => new(PushRefusal.None, statusCode, retryAfter);

    /// <summary>A refusal before or instead of an answer.</summary>
    public static PushDelivery Refused(PushRefusal refusal) => new(refusal, 0, null);
}
