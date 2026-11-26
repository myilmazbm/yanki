namespace Yanki.Core.Sessions;

/// <summary>Convenience overloads for <see cref="ISessionAuthenticator"/>.</summary>
public static class SessionAuthenticatorExtensions
{
    /// <summary>Authenticates a Bearer token without request context (tests, CLI, tools).</summary>
    /// <param name="authenticator">The authenticator.</param>
    /// <param name="bearerToken">The opaque session token.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static ValueTask<SessionPrincipal?> AuthenticateAsync(
        this ISessionAuthenticator authenticator,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        return authenticator.AuthenticateAsync(SessionCredential.Bearer(bearerToken), cancellationToken);
    }
}
