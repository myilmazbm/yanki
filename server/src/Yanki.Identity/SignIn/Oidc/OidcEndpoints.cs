using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity.Handoff;
using Yanki.Identity.Sessions;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>Body of <c>POST /api/v1/auth/oidc/redeem</c>.</summary>
/// <param name="Code">The one-time hand-over code the callback delivered to the native client's redirect URI.</param>
/// <param name="CodeVerifier">The PKCE verifier whose S256 challenge the native client sent to <c>start</c>.</param>
internal sealed record OidcRedeemRequest(string? Code, string? CodeVerifier)
{
    /// <summary>Never prints the code or the verifier.</summary>
    public override string ToString() => "OidcRedeemRequest { <redacted> }";
}

/// <summary>An enabled OIDC source, as a sign-in page lists it.</summary>
internal sealed record OidcSourceSummary(Guid Id, string Name);

/// <summary>
/// The OIDC endpoints under <c>/api/v1/auth/oidc</c> (decision K3): the server is the relying party.
/// <list type="bullet">
/// <item><c>GET sources</c>: enabled OIDC sources.</item>
/// <item><c>GET {sourceId}/start</c>: starts a sign-in and redirects the browser to the provider. A native
/// client adds <c>redirect_uri</c> (one of <see cref="OidcOptions.NativeRedirectUris"/>, exact match),
/// <c>code_challenge</c> + <c>code_challenge_method=S256</c> and optionally its own <c>state</c>; a browser
/// may add a local <c>return_path</c>.</item>
/// <item><c>GET callback</c>: the redirect URI registered at the provider. A browser ends with the session
/// cookie and a redirect to its return path; a native client is redirected to its redirect URI with a
/// one-time hand-over <c>code</c>.</item>
/// <item><c>POST redeem</c>: the native client exchanges the hand-over code and its PKCE verifier for a session.</item>
/// </list>
/// </summary>
internal static class OidcEndpoints
{
    private const string NotAvailable = "OIDC sign-in is not available on this node.";
    private const string SignInFailed = "Sign-in failed.";
    private const int MaxClientStateLength = 256;
    private const int MaxReturnPathLength = 512;

    public static RouteGroupBuilder Map(RouteGroupBuilder group)
    {
        RouteGroupBuilder oidc = group.MapGroup("/oidc").WithTags("auth");
        oidc.MapGet("/sources", ListSourcesAsync)
            .WithName("OidcListSources")
            .WithSummary("Lists the enabled OIDC sign-in sources (id and name) for a sign-in page.")
            .Produces<OidcSourceSummary[]>()
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        oidc.MapGet("/{sourceId:guid}/start", StartAsync)
            .WithName("OidcStart")
            .WithSummary("Starts an OIDC sign-in and redirects the browser to the identity provider.")
            .WithDescription(
                "A browser may add a local return_path. A native client adds redirect_uri (exactly one of the configured " +
                "native redirect URIs), code_challenge with code_challenge_method=S256 and optionally its own state.")
            .Produces(StatusCodes.Status302Found)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        oidc.MapGet("/callback", CallbackAsync)
            .WithName("OidcCallback")
            .WithSummary("The redirect URI registered at the identity provider; not called by clients directly.")
            .WithDescription(
                "A browser ends with the session cookie and a 303 to its return path; where the node serves the web " +
                "application, a failed sign-in ends with a 303 to its /signin?error=<code> page (a fixed code, " +
                "docs/identity-oidc.md) instead of a problem answer. A native client is redirected to its redirect " +
                "URI with a one-time hand-over code, or with error=access_denied.")
            .Produces(StatusCodes.Status302Found)
            .Produces(StatusCodes.Status303SeeOther)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        oidc.MapPost("/redeem", RedeemAsync)
            .WithName("OidcRedeem")
            .WithSummary("Exchanges a native client's one-time hand-over code and its PKCE verifier for a session.")
            .WithDescription(
                "Send X-Yanki-Session-Delivery: bearer to receive the token in the body; without it the token is set " +
                "as the session cookie only.")
            .Produces<SignInResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return oidc;
    }

    private static async Task<IResult> ListSourcesAsync(
        [FromServices] OidcAvailability availability,
        [FromServices] OidcSourceStore store,
        CancellationToken cancellationToken)
    {
        if (await availability.GetProblemAsync(cancellationToken) is not null)
        {
            return Unavailable();
        }

        IReadOnlyList<(Guid Id, string Name)> sources = await store.ListEnabledAsync(cancellationToken);
        return Results.Ok(sources.Select(static s => new OidcSourceSummary(s.Id, s.Name)).ToArray());
    }

    private static async Task<IResult> StartAsync(
        Guid sourceId,
        HttpContext context,
        [FromServices] OidcAvailability availability,
        [FromServices] OidcSourceStore store,
        [FromServices] OidcTokenService tokens,
        [FromServices] OidcStateProtector protector,
        [FromServices] IOptions<OidcOptions> options,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<OidcAvailability> logger,
        CancellationToken cancellationToken)
    {
        NoStore(context);
        if (await availability.GetProblemAsync(cancellationToken) is { } problem)
        {
            LogDisabled(availability, logger, problem);
            return Unavailable();
        }

        OidcOptions settings = options.Value;
        IQueryCollection query = context.Request.Query;
        string? nativeRedirect = Single(query, "redirect_uri");
        string? challenge = Single(query, "code_challenge");
        string? challengeMethod = Single(query, "code_challenge_method");
        string? clientState = Single(query, "state");
        string? returnPath = Single(query, "return_path");

        bool native = nativeRedirect is not null || challenge is not null || challengeMethod is not null || clientState is not null;
        if (native)
        {
            // Exact, ordinal, whole-string match: no prefix, no case folding, no normalisation.
            if (nativeRedirect is null || !settings.NativeRedirectUris.Contains(nativeRedirect, StringComparer.Ordinal) ||
                !string.Equals(challengeMethod, "S256", StringComparison.Ordinal) ||
                !IsS256Challenge(challenge) ||
                (clientState is not null && !IsClientState(clientState)) ||
                returnPath is not null)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid sign-in request.");
            }
        }
        else if (returnPath is not null && !IsLocalPath(returnPath))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid sign-in request.");
        }

        if (await store.FindEnabledAsync(sourceId, cancellationToken) is not { } source)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown sign-in source.");
        }

        OpenIdConnectConfiguration provider;
        try
        {
            provider = await tokens.GetMetadataAsync(source.Id, source.Config, forceRefresh: false, cancellationToken);
        }
        catch (OidcSignInException ex)
        {
            OidcLog.Refused(logger, source.Id, ex.Failure, ex.Detail);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "The identity provider is unavailable.");
        }

        string correlation = OidcStateProtector.NewSecret();
        DateTimeOffset expiresAt = timeProvider.GetUtcNow() + settings.StateLifetime;
        var state = new OidcState
        {
            Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            SourceId = source.Id,
            Nonce = OidcStateProtector.NewSecret(),
            CodeVerifier = OidcStateProtector.NewSecret(),
            CorrelationHash = OidcStateProtector.S256(correlation),
            ExpiresAtUnixMs = expiresAt.ToUnixTimeMilliseconds(),
            NativeRedirectUri = native ? nativeRedirect : null,
            NativeChallenge = native ? challenge : null,
            NativeClientState = native ? clientState : null,
            ReturnPath = native ? null : returnPath ?? settings.BrowserReturnPath,
        };

        context.Response.Cookies.Append(state.CookieName, correlation, CorrelationCookie(settings.StateLifetime));

        string authorize = QueryHelpers.AddQueryString(provider.AuthorizationEndpoint, new Dictionary<string, string?>
        {
            ["client_id"] = source.Config.ClientId,
            ["response_type"] = "code",
            ["response_mode"] = "query",
            ["scope"] = string.Join(' ', source.Config.Scopes),
            ["redirect_uri"] = availability.RedirectUri,
            ["state"] = protector.Protect(state),
            ["nonce"] = state.Nonce,
            ["code_challenge"] = OidcStateProtector.S256(state.CodeVerifier),
            ["code_challenge_method"] = "S256",
        });

        OidcLog.Started(logger, source.Id, native);
        return new SilentRedirectResult(authorize);
    }

    private static async Task<IResult> CallbackAsync(
        HttpContext context,
        [FromServices] OidcAvailability availability,
        [FromServices] OidcSourceStore store,
        [FromServices] OidcTokenService tokens,
        [FromServices] OidcStateProtector protector,
        [FromServices] OidcStateReplayGuard replayGuard,
        [FromServices] ISecretProtector secrets,
        [FromServices] ISignInHandoffStore handoffs,
        [FromServices] OidcWebSignInPage signInPage,
        [FromServices] IOptions<OidcOptions> options,
        [FromServices] TimeProvider timeProvider,
        [FromServices] ILogger<OidcAvailability> logger,
        CancellationToken cancellationToken)
    {
        NoStore(context);
        if (await availability.GetProblemAsync(cancellationToken) is { } problem)
        {
            LogDisabled(availability, logger, problem);
            return ToSignInPage(signInPage, OidcReturnError.Unavailable) ?? Unavailable();
        }

        // Resolved only once the area is known to be available: before the directory and sessions areas
        // are registered they do not exist, and the gate above has already answered 503.
        IDirectoryUserResolver users = context.RequestServices.GetRequiredService<IDirectoryUserResolver>();
        ISignInCompleter completer = context.RequestServices.GetRequiredService<ISignInCompleter>();

        IQueryCollection query = context.Request.Query;
        if (protector.TryUnprotect(Single(query, "state")) is not { } state)
        {
            // Not ours: nothing in the request can be trusted, so the entry names no source.
            OidcLog.Refused(logger, null, OidcFailure.InvalidState, null);
            await store.AuditAsync(
                OidcSourceStore.SignInAuditAction, null, null, "refused:" + OidcFailure.InvalidState,
                context.Connection.RemoteIpAddress, cancellationToken);
            return ToSignInPage(signInPage, OidcWebSignInPage.Classify(OidcFailure.InvalidState)) ??
                   Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: SignInFailed);
        }

        // From here the state is genuine; whatever happens, its correlation cookie is spent.
        string? correlation = context.Request.Cookies[state.CookieName];
        context.Response.Cookies.Delete(state.CookieName, CorrelationCookie(TimeSpan.Zero));

        DirectoryUser? user = null;
        try
        {
            DateTimeOffset expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(state.ExpiresAtUnixMs);
            if (timeProvider.GetUtcNow() >= expiresAt)
            {
                throw new OidcSignInException(OidcFailure.StateExpired);
            }

            if (correlation is null || !OidcStateProtector.FixedTimeEquals(OidcStateProtector.S256(correlation), state.CorrelationHash))
            {
                throw new OidcSignInException(OidcFailure.CorrelationMismatch);
            }

            if (!replayGuard.TryConsume(state.Id, expiresAt))
            {
                throw new OidcSignInException(OidcFailure.StateReplayed);
            }

            string? code = Single(query, "code");
            if (Single(query, "error") is not null || string.IsNullOrEmpty(code) || code.Length > 4096)
            {
                throw new OidcSignInException(OidcFailure.ProviderError);
            }

            if (await store.FindEnabledAsync(state.SourceId, cancellationToken) is not { } source)
            {
                throw new OidcSignInException(OidcFailure.SourceUnavailable);
            }

            string clientSecret;
            try
            {
                clientSecret = await secrets.UnprotectAsync(source.Config.ClientSecretProtected, cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or CryptographicException)
            {
                throw new OidcSignInException(OidcFailure.SourceUnavailable, ex.GetType().Name);
            }

            string externalId = await tokens.RedeemAsync(
                source.Id, source.Config, clientSecret, code, state, availability.RedirectUri!, cancellationToken);

            user = await users.FindByExternalIdAsync(source.Config.DirectorySourceId, externalId, cancellationToken)
                   ?? throw new OidcSignInException(OidcFailure.UnknownUser);
            if (user.State != UserState.Active)
            {
                throw new OidcSignInException(OidcFailure.InactiveUser);
            }

            if (state.IsNative)
            {
                string handoff = await handoffs.CreateAsync(
                    user.UserId, SessionAuthMethod.Oidc, state.NativeChallenge!, options.Value.HandoffLifetime, cancellationToken);
                await store.AuditAsync(
                    OidcSourceStore.SignInAuditAction, state.SourceId, user.UserId, "success",
                    context.Connection.RemoteIpAddress, cancellationToken);
                OidcLog.Succeeded(logger, user.UserId, state.SourceId, native: true);
                return new SilentRedirectResult(NativeRedirect(state, "code", handoff));
            }

            // The success entry is written once the result has seen the session cookie (or the refusal if not).
            IResult completed = await completer.CompleteAsync(context, user, SessionAuthMethod.Oidc, cancellationToken);
            DirectoryUser signedIn = user;
            Guid sourceId = state.SourceId;
            return new CookieThenRedirectResult(
                completed,
                state.ReturnPath ?? options.Value.BrowserReturnPath,
                signInPage.LocationOf(OidcReturnError.Failed),
                signedIn.UserId,
                logger,
                (cookieSet, ct) => store.AuditAsync(
                    OidcSourceStore.SignInAuditAction, sourceId, signedIn.UserId,
                    cookieSet ? "success" : "refused:CookieNotSet", context.Connection.RemoteIpAddress, ct),
                () => OidcLog.Succeeded(logger, signedIn.UserId, sourceId, native: false));
        }
        catch (OidcSignInException ex)
        {
            OidcLog.Refused(logger, state.SourceId, ex.Failure, ex.Detail);

            // Best effort, like every audit write after the state was spent: a failed write must not turn
            // the refusal into a 500 that leaves a native client's system browser stranded (oidc-2).
            try
            {
                await store.AuditAsync(
                    OidcSourceStore.SignInAuditAction, state.SourceId, user?.UserId, "refused:" + ex.Failure,
                    context.Connection.RemoteIpAddress, cancellationToken);
            }
            catch (Exception auditEx) when (!cancellationToken.IsCancellationRequested)
            {
                OidcLog.AuditFailed(logger, OidcSourceStore.SignInAuditAction, auditEx.GetType().Name);
            }

            return Refused(state, signInPage, OidcWebSignInPage.Classify(ex.Failure));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A transient failure after the state was spent (directory, SQL, provider metadata): the
            // native client must still get back to its app, and the attempt is audited when SQL allows.
            string type = ex.GetType().Name;
            OidcLog.Failed(logger, state.SourceId, type);
            try
            {
                await store.AuditAsync(
                    OidcSourceStore.SignInAuditAction, state.SourceId, user?.UserId, "error:" + type,
                    context.Connection.RemoteIpAddress, cancellationToken);
            }
            catch (Exception auditEx) when (!cancellationToken.IsCancellationRequested)
            {
                OidcLog.AuditFailed(logger, OidcSourceStore.SignInAuditAction, auditEx.GetType().Name);
            }

            return state.IsNative
                ? new SilentRedirectResult(NativeRedirect(state, "error", "access_denied"))
                : ToSignInPage(signInPage, OidcReturnError.Unavailable) ??
                  Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: SignInFailed);
        }
    }

    private static IResult Refused(OidcState state, OidcWebSignInPage signInPage, OidcReturnError error) =>
        state.IsNative
            ? new SilentRedirectResult(NativeRedirect(state, "error", "access_denied"))
            : ToSignInPage(signInPage, error) ?? Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: SignInFailed);

    /// <summary>
    /// A browser's failed return: a 303 to the web application's sign-in page with the fixed code, or null where the
    /// node serves no web application (the caller keeps its problem answer).
    /// </summary>
    private static SilentRedirectResult? ToSignInPage(OidcWebSignInPage signInPage, OidcReturnError error) =>
        signInPage.LocationOf(error) is { } location ? new SilentRedirectResult(location, StatusCodes.Status303SeeOther) : null;

    private static async Task<IResult> RedeemAsync(
        [FromBody] OidcRedeemRequest? request,
        HttpContext context,
        [FromServices] OidcAvailability availability,
        [FromServices] OidcSourceStore store,
        [FromServices] ISignInHandoffStore handoffs,
        [FromServices] ILogger<OidcAvailability> logger,
        CancellationToken cancellationToken)
    {
        NoStore(context);
        if (await availability.GetProblemAsync(cancellationToken) is not null)
        {
            return Unavailable();
        }

        IDirectoryUserResolver users = context.RequestServices.GetRequiredService<IDirectoryUserResolver>();
        ISignInCompleter completer = context.RequestServices.GetRequiredService<ISignInCompleter>();

        // A refused code names no user or source this node can trust: the entry has no target, and its
        // address is what an administrator follows up.
        if (request?.Code is not { Length: > 0 and <= 128 } code || !IsCodeVerifier(request.CodeVerifier))
        {
            OidcLog.RedeemRefused(logger, "malformed request");
            await store.AuditAsync(
                OidcSourceStore.RedeemAuditAction, null, null, "refused:MalformedRequest",
                context.Connection.RemoteIpAddress, cancellationToken);
            return InvalidGrant();
        }

        // The first attempt consumes the code whatever the outcome (ISignInHandoffStore contract).
        if (await handoffs.RedeemAsync(code, OidcStateProtector.S256(request.CodeVerifier!), cancellationToken) is not { } redemption)
        {
            OidcLog.RedeemRefused(logger, "unknown, expired, used or bound to another client");
            await store.AuditAsync(
                OidcSourceStore.RedeemAuditAction, null, null, "refused:InvalidCode",
                context.Connection.RemoteIpAddress, cancellationToken);
            return InvalidGrant();
        }

        // Resolve again through the directory: the user may have been disabled since the callback.
        DirectoryUser? user = null;
        if (await store.FindDirectoryKeyAsync(redemption.UserId, cancellationToken) is { } key)
        {
            user = await users.FindByExternalIdAsync(key.IdentitySourceId, key.ExternalId, cancellationToken);
        }

        if (user is null || user.UserId != redemption.UserId || user.State != UserState.Active)
        {
            OidcLog.RedeemRefused(logger, "user not active");
            await store.AuditAsync(
                OidcSourceStore.RedeemAuditAction, user?.IdentitySourceId, redemption.UserId,
                user is null ? "refused:UnknownUser" : "refused:InactiveUser",
                context.Connection.RemoteIpAddress, cancellationToken);
            return InvalidGrant();
        }

        await store.AuditAsync(
            OidcSourceStore.RedeemAuditAction, user.IdentitySourceId, user.UserId, "success",
            context.Connection.RemoteIpAddress, cancellationToken);
        OidcLog.Redeemed(logger, user.UserId);
        return await completer.CompleteAsync(context, user, redemption.AuthMethod, cancellationToken);
    }

    // The configuration reason is logged once at startup; only the key ring refusal, which appears at
    // run time, is worth a warning per request.
    private static void LogDisabled(OidcAvailability availability, ILogger logger, string problem)
    {
        if (ReferenceEquals(problem, availability.StaticProblem))
        {
            OidcLog.RefusedWhileDisabled(logger, problem);
        }
        else
        {
            OidcLog.Disabled(logger, problem);
        }
    }

    private static IResult Unavailable() =>
        Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: NotAvailable);

    private static IResult InvalidGrant() =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The sign-in code is invalid or has expired.");

    private static string NativeRedirect(OidcState state, string name, string value)
    {
        var parameters = new Dictionary<string, string?> { [name] = value };
        if (state.NativeClientState is { } clientState)
        {
            parameters["state"] = clientState;
        }

        return QueryHelpers.AddQueryString(state.NativeRedirectUri!, parameters);
    }

    private static CookieOptions CorrelationCookie(TimeSpan lifetime) => new()
    {
        HttpOnly = true,
        Secure = true,
        // Lax: the provider's redirect back is a top-level GET navigation, which carries Lax cookies.
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = lifetime,
        IsEssential = true,
    };

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static string? Single(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : (values.Count > 1 ? string.Empty : null);

    // RFC 7636 section 4.2: BASE64URL(SHA256(verifier)) is exactly 43 characters.
    private static bool IsS256Challenge(string? value) =>
        value is { Length: 43 } && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    // RFC 7636 section 4.1: 43-128 unreserved characters.
    private static bool IsCodeVerifier(string? value) =>
        value is { Length: >= 43 and <= 128 } && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~');

    private static bool IsClientState(string value) =>
        value.Length is > 0 and <= MaxClientStateLength && value.All(static c => c is > ' ' and < (char)0x7F);

    // A path on this site only: "/x", never "//host", "/\host", a scheme, or control characters.
    internal static bool IsLocalPath(string value) =>
        value.Length is > 0 and <= MaxReturnPathLength &&
        value[0] == '/' &&
        (value.Length == 1 || (value[1] != '/' && value[1] != '\\')) &&
        value.All(static c => c is > ' ' and < (char)0x7F && c != '\\');

    /// <summary>
    /// A 302 that does not log its target. The framework's redirect result logs the url at Information,
    /// and these urls carry the protected state, the nonce and the hand-over code.
    /// </summary>
    private sealed class SilentRedirectResult(string location, int statusCode = StatusCodes.Status302Found) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.Headers.Location = location;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Runs the sign-in completer's result, keeps what it set (the session cookie), drops its body and
    /// sends the browser to its return path. The completer owns the cookie; this only changes where the
    /// browser goes next. If the completer did not set the session cookie the sign-in is not completed:
    /// a body could carry the token, and a browser page must never show it. The audit entry is written
    /// here, after the cookie is known: "success" or "refused:CookieNotSet". Without the cookie the browser goes to
    /// the web application's sign-in page (<c>failureLocation</c>) where one is served, or gets a 500.
    /// </summary>
    private sealed class CookieThenRedirectResult(
        IResult inner,
        string location,
        string? failureLocation,
        Guid userId,
        ILogger logger,
        Func<bool, CancellationToken, Task> audit,
        Action succeeded) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            IHttpResponseBodyFeature original = httpContext.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
            await using var buffer = new MemoryStream();
            httpContext.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(buffer));
            try
            {
                await inner.ExecuteAsync(httpContext);
            }
            finally
            {
                httpContext.Features.Set(original);
            }

            HttpResponse response = httpContext.Response;
            bool cookieSet = response.Headers.SetCookie.Any(static header =>
                header is not null &&
                header.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal) &&
                header.Length > SessionCookie.Name.Length + 1 &&
                header[SessionCookie.Name.Length + 1] != ';');

            response.Headers.ContentType = default;
            response.Headers.ContentLength = default;
            if (cookieSet && response.StatusCode is >= 200 and < 300)
            {
                // The session exists and its cookie is set: a failed audit write must not throw it away
                // (UseExceptionHandler would clear Set-Cookie and answer 500, orphaning the session).
                await AuditBestEffortAsync(true, httpContext.RequestAborted);
                succeeded();
                response.StatusCode = StatusCodes.Status303SeeOther;
                response.Headers.Location = location;
                return;
            }

            OidcLog.CookieNotSet(logger, userId);
            await AuditBestEffortAsync(false, httpContext.RequestAborted);
            response.Headers.SetCookie = response.Headers.SetCookie
                .Where(static header => header is not null && !header.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal))
                .ToArray();
            if (failureLocation is not null)
            {
                response.StatusCode = StatusCodes.Status303SeeOther;
                response.Headers.Location = failureLocation;
                return;
            }

            response.StatusCode = StatusCodes.Status500InternalServerError;
        }

        private async Task AuditBestEffortAsync(bool cookieSet, CancellationToken cancellationToken)
        {
            try
            {
                await audit(cookieSet, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                OidcLog.AuditFailed(logger, OidcSourceStore.SignInAuditAction, ex.GetType().Name);
            }
        }
    }
}
