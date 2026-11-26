using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// The failure answers of the Windows sign-in endpoints (Negotiate and LDAP bind). Each is one fixed
/// body: no trace id, no reason, nothing that differs between an unknown user, a wrong password, a
/// disabled or a locked account. <c>code</c> is what clients translate (the texts are i18n keys there).
/// </summary>
internal static class SignInResponses
{
    /// <summary>Content type of every body here.</summary>
    public const string ProblemContentType = "application/problem+json";

    /// <summary><c>code</c> of <see cref="Failed"/>.</summary>
    public const string FailedCode = "sign_in_failed";

    /// <summary><c>code</c> of <see cref="Refused"/>.</summary>
    public const string RefusedCode = "sign_in_refused";

    /// <summary><c>code</c> of <see cref="TooManyAttempts"/>.</summary>
    public const string TooManyAttemptsCode = "too_many_attempts";

    /// <summary><c>code</c> of <see cref="Unavailable"/>.</summary>
    public const string UnavailableCode = "sign_in_unavailable";

    /// <summary><c>code</c> of <see cref="BadRequest"/>.</summary>
    public const string BadRequestCode = "bad_request";

    /// <summary><c>code</c> of <see cref="HttpsRequired"/>.</summary>
    public const string HttpsRequiredCode = "https_required";

    /// <summary>LDAP form: the name and password were not accepted, whatever the reason (401).</summary>
    public static IResult Failed { get; } = Problem(StatusCodes.Status401Unauthorized, "Sign-in failed.", FailedCode);

    /// <summary>Negotiate: the Windows identity may not sign in here, whatever the reason (403).</summary>
    public static IResult Refused { get; } = Problem(StatusCodes.Status403Forbidden, "Sign-in refused.", RefusedCode);

    /// <summary>The directory or the database is not available; try again later (503).</summary>
    public static IResult Unavailable { get; } = Problem(StatusCodes.Status503ServiceUnavailable, "Sign-in is temporarily unavailable.", UnavailableCode);

    /// <summary>The request body is not a sign-in request (400).</summary>
    public static IResult BadRequest { get; } = Problem(StatusCodes.Status400BadRequest, "Malformed sign-in request.", BadRequestCode);

    /// <summary>A password was sent over plain HTTP to a node that is not an explicit insecure lab node (403).</summary>
    public static IResult HttpsRequired { get; } = Problem(StatusCodes.Status403Forbidden, "Sign-in requires HTTPS.", HttpsRequiredCode);

    private static readonly IResult TooManyAttemptsBody =
        Problem(StatusCodes.Status429TooManyRequests, "Too many sign-in attempts.", TooManyAttemptsCode);

    /// <summary>A rate limit refused the attempt (429) with <c>Retry-After</c>.</summary>
    public static IResult TooManyAttempts(HttpContext context, TimeSpan retryAfter)
    {
        ArgumentNullException.ThrowIfNull(context);
        long seconds = Math.Max(1, (long)Math.Ceiling(retryAfter.TotalSeconds));
        context.Response.Headers[HeaderNames.RetryAfter] = seconds.ToString(CultureInfo.InvariantCulture);
        return TooManyAttemptsBody;
    }

    // A plain record, not ProblemDetails: the framework fills a ProblemDetails in (type, trace id), and
    // these bodies must be byte-for-byte the same for every request that gets them.
    private static IResult Problem(int status, string title, string code) =>
        Results.Json(new SignInProblem(title, status, code), options: null, contentType: ProblemContentType, statusCode: status);

    /// <summary>RFC 9457 problem body (<c>type</c> omitted, so <c>about:blank</c>) with the client's <c>code</c>.</summary>
    private sealed record SignInProblem(string Title, int Status, string Code);
}

/// <summary>The client address of a sign-in request, as the audit row stores it.</summary>
internal static class SignInClient
{
    /// <summary>
    /// The remote address after forwarded-header processing (the host honours <c>X-Forwarded-For</c>
    /// only from <c>Yanki:Server:KnownProxies</c>), with an IPv4-mapped IPv6 address unmapped and the
    /// scope id dropped.
    /// </summary>
    public static IPAddress? Address(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        IPAddress? address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0
            ? new IPAddress(address.GetAddressBytes())
            : address;
    }

    /// <summary>Text form for <c>audit_logs.ip_address</c> (at most 45 characters), or null.</summary>
    public static string? Format(IPAddress? address) => address?.ToString();

    /// <summary>Partition key of the per-address limit.</summary>
    public static string Key(IPAddress? address) => address?.ToString() ?? "unknown";
}
