using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>The origins a session cookie is accepted from on HTTP: the node's public origin (decision K7).</summary>
internal sealed class SessionCookieOrigins(IOptions<ServerOptions> serverOptions)
{
    public OriginAllowList AllowList { get; } = OriginAllowList.FromServerOptions(serverOptions.Value);
}

/// <summary>
/// The <see cref="IdentityAuthenticationSchemes.Session"/> scheme. Never the default scheme: it runs
/// only for endpoints that call <c>RequireSession()</c>.
/// </summary>
/// <remarks>
/// <para>Credential: <c>Authorization: Bearer &lt;token&gt;</c>, otherwise the session cookie. Bearer
/// is explicit and is not subject to the Origin rule.</para>
/// <para>The cookie is ambient, so for every state-changing method (anything but GET and HEAD, which
/// never change state here and on which browsers send no Origin for same-origin requests) the request
/// must carry exactly one <c>Origin</c> that <see cref="OriginAllowList"/> allows. That decision comes
/// before the token is looked up: a refused cookie is never looked up, so it moves no sliding expiry,
/// writes no last-seen and leaves no timing difference.</para>
/// <para>A rejected credential is a 401 with <c>WWW-Authenticate: Bearer</c> (never Negotiate, which
/// would make a browser prompt). A lookup that is temporarily unavailable is a 503, not a 401, so a
/// client does not throw away a valid session.</para>
/// </remarks>
internal sealed class SessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    ISessionAuthenticator authenticator,
    SessionCookieOrigins cookieOrigins)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    /// <summary>Claim type of <see cref="SessionPrincipal.SessionId"/>.</summary>
    public const string SessionIdClaim = "yanki:sid";

    private const string BearerPrefix = "Bearer ";

    private bool _unavailable;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!TryGetCredential(out SessionCredential credential, out string? failure))
        {
            return failure is null ? AuthenticateResult.NoResult() : AuthenticateResult.Fail(failure);
        }

        SessionPrincipal? principal;
        try
        {
            principal = await authenticator.AuthenticateAsync(credential, Context.RequestAborted);
        }
        catch (OperationCanceledException) when (Context.RequestAborted.IsCancellationRequested)
        {
            return AuthenticateResult.NoResult();
        }
        catch (Exception ex) when (ex is TimeoutException or Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            SessionsLog.LookupUnavailable(Logger, ex);
            _unavailable = true;
            return AuthenticateResult.Fail("The session could not be checked right now.");
        }

        if (principal is null)
        {
            return AuthenticateResult.Fail("The session was rejected.");
        }

        Context.SetSessionPrincipal(principal);
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, principal.UserId.ToString("D")),
                new Claim(SessionIdClaim, principal.SessionId.ToString("D")),
            ],
            Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (_unavailable)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            Response.Headers.RetryAfter = "1";
            return Task.CompletedTask;
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }

    /// <summary>
    /// False with a null <paramref name="failure"/> when the request carries no session credential;
    /// false with a reason when it carries one that must not be looked up.
    /// </summary>
    private bool TryGetCredential(out SessionCredential credential, out string? failure)
    {
        credential = default;
        failure = null;

        Microsoft.Extensions.Primitives.StringValues authorization = Request.Headers.Authorization;
        if (authorization.Count > 0)
        {
            string? value = authorization.Count == 1 ? authorization[0] : null;
            if (value is null || !value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // Another scheme (or several headers) belongs to another handler; nothing for this one.
                return false;
            }

            credential = SessionCredential.Bearer(value[BearerPrefix.Length..].Trim());
            return true;
        }

        if (!Request.Cookies.TryGetValue(SessionCookie.Name, out string? cookie) || string.IsNullOrEmpty(cookie))
        {
            return false;
        }

        if (!HttpMethods.IsGet(Request.Method) && !HttpMethods.IsHead(Request.Method))
        {
            Microsoft.Extensions.Primitives.StringValues origin = Request.Headers.Origin;
            if (origin.Count != 1 || !cookieOrigins.AllowList.IsAllowed(origin[0]))
            {
                SessionsLog.CookieOriginRefused(Logger, Request.Method);
                failure = "The session cookie is not accepted from this origin.";
                return false;
            }
        }

        credential = SessionCredential.Cookie(cookie);
        return true;
    }
}
