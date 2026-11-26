namespace Yanki.Core.Sessions;

/// <summary>Why a session was revoked. Used for logs and audit entries; not stored on the session.</summary>
public enum SessionRevocationReason
{
    /// <summary>The user signed out.</summary>
    SignOut = 0,

    /// <summary>An administrator revoked it (admin API).</summary>
    Administrator = 1,

    /// <summary>The user was disabled or removed in the directory.</summary>
    UserDisabled = 2,
}

/// <summary>
/// Revokes sessions. Implemented by Yanki.Identity <c>Sessions</c> (m1-sessions); called by the
/// sign-out endpoint, the admin API (m1-admin) and directory sync when a user is disabled
/// (m1-directory).
/// </summary>
/// <remarks>
/// Revocation is durable first: the implementation sets <c>sessions.revoked_at</c> in SQL, and every
/// node, the calling one included, learns about it from its revocation poll (decision K4) and closes
/// the session's open WebSocket connections through <see cref="ISessionConnectionCloser"/>. The
/// contract is that those connections are closed within one second of this call returning, on every
/// node. Revoking an already revoked session is a no-op.
/// </remarks>
public interface ISessionRevoker
{
    /// <summary>Revokes one session.</summary>
    /// <returns><see langword="true"/> when the session existed and was active until now.</returns>
    ValueTask<bool> RevokeSessionAsync(Guid sessionId, SessionRevocationReason reason, CancellationToken cancellationToken);

    /// <summary>Revokes every active session of one user.</summary>
    /// <returns>The number of sessions this call revoked.</returns>
    ValueTask<int> RevokeUserSessionsAsync(Guid userId, SessionRevocationReason reason, CancellationToken cancellationToken);
}
