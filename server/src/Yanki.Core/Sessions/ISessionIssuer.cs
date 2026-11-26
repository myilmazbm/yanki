using System.Net;
using Yanki.Core.Domain;

namespace Yanki.Core.Sessions;

/// <summary>
/// Creates a session for a user whose identity a sign-in path has just proven. Implemented by
/// Yanki.Identity <c>Sessions</c> (m1-sessions); called by the sign-in endpoints (Negotiate, LDAP
/// bind, OIDC). Every call creates a new token: a session is never reused or extended by a sign-in,
/// so there is no session fixation.
/// </summary>
public interface ISessionIssuer
{
    /// <summary>Issues a new session and returns its token, which exists nowhere else afterwards.</summary>
    /// <param name="request">Who signed in, how, and from where.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="InvalidOperationException">The user does not exist or is not <see cref="UserState.Active"/>.</exception>
    ValueTask<IssuedSession> IssueAsync(SessionIssueRequest request, CancellationToken cancellationToken);
}

/// <summary>Input of <see cref="ISessionIssuer.IssueAsync"/>.</summary>
/// <param name="UserId">Row id in <c>users</c>; the caller has already checked the user is active.</param>
/// <param name="AuthMethod">How the identity was proven; stored on the session.</param>
/// <param name="DeviceId">Row id in <c>devices</c> when the client registered one, otherwise null.</param>
/// <param name="RemoteAddress">Client address after forwarded-header processing, when known.</param>
/// <param name="UserAgent">Client <c>User-Agent</c>, when known; the implementation truncates it.</param>
public sealed record SessionIssueRequest(
    Guid UserId,
    SessionAuthMethod AuthMethod,
    Guid? DeviceId,
    IPAddress? RemoteAddress,
    string? UserAgent)
{
    /// <summary>Leaves out the client address and user agent, which are personal data.</summary>
    public override string ToString() =>
        $"SessionIssueRequest {{ UserId = {UserId}, AuthMethod = {AuthMethod}, DeviceId = {DeviceId?.ToString() ?? "<none>"} }}";
}

/// <summary>
/// Result of <see cref="ISessionIssuer.IssueAsync"/>. <see cref="Token"/> is the only copy of the
/// secret (the database keeps its hash): hand it to the client as a Bearer token or as the
/// <see cref="SessionCookie"/> value, and nowhere else.
/// </summary>
/// <param name="SessionId">Row id in <c>sessions</c>.</param>
/// <param name="Token">The opaque token (32 random bytes, encoded). Never logged.</param>
/// <param name="ExpiresAt">Current (sliding) expiry.</param>
/// <param name="AbsoluteExpiresAt">Expiry the sliding window can never extend past.</param>
public sealed record IssuedSession(
    Guid SessionId,
    string Token,
    DateTimeOffset ExpiresAt,
    DateTimeOffset AbsoluteExpiresAt)
{
    /// <summary>Never prints the token.</summary>
    public override string ToString() =>
        $"IssuedSession {{ SessionId = {SessionId}, ExpiresAt = {ExpiresAt:O}, AbsoluteExpiresAt = {AbsoluteExpiresAt:O}, Token = <redacted> }}";
}
