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
    /// <summary>The <c>code</c> values, one per WebSocket <c>ErrorCode</c>, plus <see cref="NotImplementedCode"/>.</summary>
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

    /// <summary>The placeholder answer of every chat endpoint until m2-chat fills it.</summary>
    public static ProblemHttpResult NotImplemented() =>
        Create(StatusCodes.Status501NotImplemented, NotImplementedCode, "Not implemented.");
}
