namespace Yanki.Core.Sessions;

/// <summary>
/// Resolves a session credential (Bearer token or session cookie) to a <see cref="SessionPrincipal"/>.
/// Implemented by Yanki.Identity (M1, <c>Sessions</c>); a development-only implementation accepts
/// <c>dev:&lt;userId&gt;</c> Bearer tokens when explicitly enabled in configuration, and without
/// either every credential is refused. Called by the realtime handshake (<c>Hello</c>) and by the
/// HTTP authentication handler. Implementations must be cheap on the hot path (node-local cache;
/// revocations reach it within the poll interval, decision K4).
/// </summary>
public interface ISessionAuthenticator
{
    /// <summary>Returns the principal, or <see langword="null"/> when the credential is unknown, expired or revoked.</summary>
    /// <remarks>
    /// <para>Contract: the realtime Hello timeout stops once the Hello frame has been received, so
    /// nothing else bounds this call. Implementations must honour <paramref name="cancellationToken"/>
    /// and bound their own duration (for example a timeout on LDAP or SQL calls).</para>
    /// <para>Returning <see langword="null"/> means the credential is rejected: the client gets
    /// <c>Error{UNAUTHENTICATED}</c> and close 1008. Throwing means "temporarily unavailable": the
    /// connection is closed with a retryable code and the client may reconnect with backoff.</para>
    /// <para>A <see cref="SessionCredentialKind.Cookie"/> credential is ambient (the browser attaches
    /// it to any request, cross-site ones included), so an implementation must reject it unless
    /// <see cref="SessionCredential.Origin"/> is on the origin allow-list (<c>Yanki:Server:PublicUrl</c>
    /// plus configured origins). A <see cref="SessionCredentialKind.Bearer"/> credential is not
    /// ambient and is judged by the token alone.</para>
    /// <para>The token is a secret: it must never reach a log, an exception message or a frame.</para>
    /// </remarks>
    /// <param name="credential">What the client presented, and where it came from.</param>
    /// <param name="cancellationToken">Cancelled when the connection, the request or the host goes away.</param>
    ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken);
}
