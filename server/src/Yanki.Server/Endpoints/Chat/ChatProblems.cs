using Microsoft.AspNetCore.Http.HttpResults;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// The chat problem body (docs/protocol.md "Hata eşlemesi"): RFC 9457 <c>application/problem+json</c>
/// <c>{"title", "status", "code"}</c>, on 429 also <c>"retryAfterMs"</c> (and the <c>Retry-After</c>
/// header, whole seconds rounded up, set by the handler). The same code gives a byte-identical body, so
/// titles are fixed English strings that never carry an id or user data. The code values are frozen;
/// m2-chat owns the rest of this file (it may add helpers and must keep bodies byte-identical per code).
/// Request-specific and default fields (<c>traceId</c>, <c>type</c>) are removed for every chat route, and
/// the 401 of the session challenge and the 500/503 of the pipeline get their <c>code</c>, by
/// <c>ChatEndpointsRegistration.ShapeChatProblem</c> (frozen), so the bodies need not do it.
/// </summary>
public static class ChatProblems
{
    /// <summary>
    /// The <c>code</c> values: one per WebSocket <c>ErrorCode</c> (M2), and M4's file codes, which have no WebSocket
    /// counterpart; <see cref="NotImplementedCode"/> is the wave-0 placeholder.
    /// </summary>
    public static class Codes
    {
        public const string Unauthenticated = "unauthenticated";
        public const string BadRequest = "bad_request";
        public const string Forbidden = "forbidden";
        public const string NotFound = "not_found";
        public const string Conflict = "conflict";
        public const string LimitExceeded = "limit_exceeded";
        public const string RateLimited = "rate_limited";
        public const string Unavailable = "unavailable";
        public const string Internal = "internal";

        // M4 (m4-contracts): the file codes (docs/protocol.md "Dosya hata kodları (M4)"), HTTP only.
        public const string FileTypeBlocked = "file_type_blocked";
        public const string PartDigestMismatch = "part_digest_mismatch";
        public const string PartsMissing = "parts_missing";
        public const string UploadExpired = "upload_expired";
        public const string FileUnavailable = "file_unavailable";

        // M5 (m5-contracts): the call and push codes (docs/protocol.md "Arama hata kodları (M5)", "Push hata kodları
        // (M5)"), HTTP only. Each is a place where the client acts differently; what would leak that something exists is
        // the one 404.
        public const string RingNotAllowed = "ring_not_allowed";
        public const string CallEnded = "call_ended";
        public const string CallRemoved = "call_removed";
        public const string CallFull = "call_full";
        public const string SeatMoved = "seat_moved";
        public const string MediaUnavailable = "media_unavailable";
        public const string DeviceRequired = "device_required";
        public const string PushDisabled = "push_disabled";
        public const string PushEndpointRefused = "push_endpoint_refused";
    }

    /// <summary>Code of the wave-0 placeholder answer; not part of the protocol and never documented.</summary>
    public const string NotImplementedCode = "not_implemented";

    /// <summary>A chat problem.</summary>
    /// <param name="statusCode">HTTP status.</param>
    /// <param name="code">One of <see cref="Codes"/>.</param>
    /// <param name="title">Fixed English text.</param>
    /// <param name="retryAfter">For 429: the retry hint, written as <c>retryAfterMs</c>.</param>
    public static ProblemHttpResult Create(int statusCode, string code, string title, TimeSpan? retryAfter = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(title);

        var extensions = new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code };
        if (retryAfter is { } delay)
        {
            extensions["retryAfterMs"] = (long)Math.Ceiling(delay.TotalMilliseconds);
        }

        return TypedResults.Problem(title: title, statusCode: statusCode, extensions: extensions);
    }

    /// <summary>The fixed titles, one per code (the same code gives a byte-identical body).</summary>
    internal static class Titles
    {
        public const string Unauthenticated = "Unauthorized";
        public const string BadRequest = "Bad Request";
        public const string Forbidden = "Forbidden";
        public const string NotFound = "Not Found";
        public const string LimitExceeded = "Limit Exceeded";
        public const string RateLimited = "Too Many Requests";
        public const string Unavailable = "Service Unavailable";
    }

    /// <summary><c>401 unauthenticated</c>, the same body as the session challenge's.</summary>
    public static ProblemHttpResult Unauthenticated() =>
        Create(StatusCodes.Status401Unauthorized, Codes.Unauthenticated, Titles.Unauthenticated);

    /// <summary><c>400 bad_request</c>.</summary>
    public static ProblemHttpResult BadRequest() =>
        Create(StatusCodes.Status400BadRequest, Codes.BadRequest, Titles.BadRequest);

    /// <summary><c>403 forbidden</c>.</summary>
    public static ProblemHttpResult Forbidden() =>
        Create(StatusCodes.Status403Forbidden, Codes.Forbidden, Titles.Forbidden);

    /// <summary>
    /// <c>404 not_found</c>: the one answer for no such conversation, not a member, a malformed path id and an
    /// unknown user alike (docs/protocol.md "Üye olmayana yanıt").
    /// </summary>
    public static ProblemHttpResult NotFound() =>
        Create(StatusCodes.Status404NotFound, Codes.NotFound, Titles.NotFound);

    /// <summary><c>422 limit_exceeded</c>.</summary>
    public static ProblemHttpResult LimitExceeded() =>
        Create(StatusCodes.Status422UnprocessableEntity, Codes.LimitExceeded, Titles.LimitExceeded);

    /// <summary><c>413 limit_exceeded</c>: the request body is over the size the server reads.</summary>
    public static ProblemHttpResult BodyTooLarge() =>
        Create(StatusCodes.Status413PayloadTooLarge, Codes.LimitExceeded, Titles.LimitExceeded);

    /// <summary>
    /// <c>429 rate_limited</c> with <c>retryAfterMs</c> (milliseconds, rounded up, at least 1) and the
    /// <c>Retry-After</c> header (whole seconds, rounded up, at least 1) set on <paramref name="context"/>.
    /// </summary>
    public static ProblemHttpResult RateLimited(HttpContext context, TimeSpan retryAfter)
    {
        ArgumentNullException.ThrowIfNull(context);
        TimeSpan delay = retryAfter < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : retryAfter;
        long seconds = Math.Max(1L, (long)Math.Ceiling(delay.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Create(StatusCodes.Status429TooManyRequests, Codes.RateLimited, Titles.RateLimited, delay);
    }

    /// <summary><c>503 unavailable</c>: a transient backend failure; the client retries with back-off.</summary>
    public static ProblemHttpResult Unavailable() =>
        Create(StatusCodes.Status503ServiceUnavailable, Codes.Unavailable, Titles.Unavailable);

    /// <summary>The placeholder answer of every chat endpoint until m2-chat fills it.</summary>
    public static ProblemHttpResult NotImplemented() =>
        Create(StatusCodes.Status501NotImplemented, NotImplementedCode, "Not implemented.");
}
