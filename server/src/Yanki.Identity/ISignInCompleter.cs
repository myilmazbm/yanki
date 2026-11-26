using Microsoft.AspNetCore.Http;
using Yanki.Core.Domain;
using Yanki.Core.Identity;

namespace Yanki.Identity;

/// <summary>
/// Ends every successful sign-in the same way, whichever path proved the identity: issues the session
/// through <c>Yanki.Core.Sessions.ISessionIssuer</c> and hands the token to the client, as the
/// <c>Yanki.Core.Sessions.SessionCookie</c> for a browser or in the response body for a Bearer client.
/// Cookie attributes and the response shape therefore live in one place.
/// </summary>
/// <remarks>
/// Implemented by the sessions area (m1-sessions); called by the Negotiate, LDAP and OIDC sign-in
/// endpoints after they have resolved an active <see cref="DirectoryUser"/>. The caller writes its own
/// audit entry (method, source, outcome); the completer never logs the token.
/// </remarks>
public interface ISignInCompleter
{
    /// <summary>Issues a session for <paramref name="user"/> and returns the HTTP result to send.</summary>
    /// <param name="context">The sign-in request; client address, user agent and the client's choice of cookie or body come from it.</param>
    /// <param name="user">The signed-in user; must be <see cref="UserState.Active"/>.</param>
    /// <param name="method">How the identity was proven.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<IResult> CompleteAsync(HttpContext context, DirectoryUser user, SessionAuthMethod method, CancellationToken cancellationToken);
}
