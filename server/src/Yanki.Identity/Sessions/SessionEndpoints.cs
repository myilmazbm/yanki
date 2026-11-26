using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>The current session as the client sees it.</summary>
/// <param name="SessionId">The session (not the WebSocket connection id).</param>
/// <param name="UserId">The signed-in user.</param>
/// <param name="HomeDomain">Federation domain of the user.</param>
/// <param name="DisplayName">Display name of the user.</param>
/// <param name="IsOrgAdmin">Whether the user holds org_admin.</param>
public sealed record CurrentSessionResponse(Guid SessionId, Guid UserId, string HomeDomain, string DisplayName, bool IsOrgAdmin)
{
    /// <summary>Ids and state only; never the display name or domain.</summary>
    public override string ToString() =>
        $"CurrentSessionResponse {{ SessionId = {SessionId}, UserId = {UserId}, IsOrgAdmin = {IsOrgAdmin} }}";
}

/// <summary>Session endpoints under <c>/api/v1/auth</c>.</summary>
internal static class SessionEndpoints
{
    /// <summary>Route of the sign-out endpoint, relative to the auth group.</summary>
    public const string SignOutRoute = "/signout";

    /// <summary>Route of the current-session endpoint, relative to the auth group.</summary>
    public const string SessionRoute = "/session";

    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost(SignOutRoute, SignOutAsync)
            .RequireSession()
            .WithName("SignOut")
            .WithTags("auth")
            .WithSummary("Revokes the current session and clears the session cookie.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized);

        group.MapGet(SessionRoute, GetSession)
            .RequireSession()
            .WithName("GetSession")
            .WithTags("auth")
            .WithSummary("Returns the current session.")
            .Produces<CurrentSessionResponse>()
            .Produces(StatusCodes.Status401Unauthorized);
    }

    private static async Task<IResult> SignOutAsync(
        HttpContext context,
        ISessionRevoker revoker,
        IOptions<SessionOptions> options,
        CancellationToken cancellationToken)
    {
        SessionPrincipal principal = context.GetSessionPrincipal()
            ?? throw new InvalidOperationException("The session handler attached no principal to a request that requires a session.");

        await revoker.RevokeSessionAsync(principal.SessionId, SessionRevocationReason.SignOut, cancellationToken);
        context.Response.Cookies.Delete(SessionCookie.Name, SignInCompleter.CookieOptions(options.Value, expires: null));
        return Results.NoContent();
    }

    private static IResult GetSession(HttpContext context)
    {
        SessionPrincipal principal = context.GetSessionPrincipal()
            ?? throw new InvalidOperationException("The session handler attached no principal to a request that requires a session.");

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new CurrentSessionResponse(
            principal.SessionId,
            principal.UserId,
            principal.HomeDomain,
            principal.DisplayName,
            principal.IsOrgAdmin));
    }
}
