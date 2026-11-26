using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>How a client asks for its session token.</summary>
public static class SessionDelivery
{
    /// <summary>
    /// Request header a non-browser client (desktop, mobile, scripts) sends with value
    /// <see cref="Bearer"/> to receive the token in the response body. Without it the token is set
    /// as the <see cref="SessionCookie"/> only and never appears in the body, which is what a browser
    /// (form post, redirect) gets.
    /// </summary>
    public const string HeaderName = "X-Yanki-Session-Delivery";

    /// <summary>Value of <see cref="HeaderName"/> that asks for the token in the body.</summary>
    public const string Bearer = "bearer";
}

/// <summary>Body of a successful sign-in.</summary>
/// <param name="SessionId">The new session.</param>
/// <param name="UserId">The signed-in user.</param>
/// <param name="ExpiresAt">Sliding expiry.</param>
/// <param name="AbsoluteExpiresAt">Expiry no use can extend.</param>
/// <param name="Token">The Bearer token; present only when the client sent <c>X-Yanki-Session-Delivery: bearer</c>, absent otherwise.</param>
public sealed record SignInResponse(
    Guid SessionId,
    Guid UserId,
    DateTimeOffset ExpiresAt,
    DateTimeOffset AbsoluteExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Token = null)
{
    /// <summary>Never prints the token.</summary>
    public override string ToString() =>
        $"SignInResponse {{ SessionId = {SessionId}, UserId = {UserId}, Token = {(Token is null ? "<none>" : "<redacted>")} }}";
}

/// <summary>
/// <see cref="ISignInCompleter"/>: one new session per sign-in, handed out as the browser cookie or,
/// on request, in the body. The cookie is <c>__Host-</c>, <c>HttpOnly</c>, <c>Secure</c>,
/// <c>Path=/</c>, <see cref="SessionOptions.CookieSameSite"/>, and lives until the absolute expiry.
/// </summary>
internal sealed class SignInCompleter(ISessionIssuer issuer, IOptions<SessionOptions> options) : ISignInCompleter
{
    private readonly SessionOptions _options = options.Value;

    public async Task<IResult> CompleteAsync(HttpContext context, DirectoryUser user, SessionAuthMethod method, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);
        if (user.State != UserState.Active)
        {
            throw new InvalidOperationException($"User {user.UserId} is not active; no session is issued.");
        }

        IssuedSession issued = await issuer.IssueAsync(
            new SessionIssueRequest(
                user.UserId,
                method,
                DeviceId: null,
                context.Connection.RemoteIpAddress,
                context.Request.Headers.UserAgent.Count == 1 ? context.Request.Headers.UserAgent[0] : null),
            cancellationToken);

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";

        bool bearer = WantsBearer(context.Request);
        if (!bearer)
        {
            context.Response.Cookies.Append(SessionCookie.Name, issued.Token, CookieOptions(_options, issued.AbsoluteExpiresAt));
        }

        return Results.Ok(new SignInResponse(
            issued.SessionId,
            user.UserId,
            issued.ExpiresAt,
            issued.AbsoluteExpiresAt,
            bearer ? issued.Token : null));
    }

    /// <summary>The attributes of the session cookie; deleting it uses the same ones.</summary>
    internal static CookieOptions CookieOptions(SessionOptions options, DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = options.CookieSameSite,
        Path = "/",
        IsEssential = true,
        Expires = expires,
    };

    private static bool WantsBearer(HttpRequest request) =>
        request.Headers.TryGetValue(SessionDelivery.HeaderName, out Microsoft.Extensions.Primitives.StringValues value) &&
        value.Count == 1 &&
        string.Equals(value[0], SessionDelivery.Bearer, StringComparison.OrdinalIgnoreCase);
}
