namespace Yanki.Core.Sessions;

/// <summary>Why the session behind open connections ended.</summary>
public enum SessionEndReason
{
    /// <summary><c>sessions.revoked_at</c> was set (sign-out, administrator, disabled user).</summary>
    Revoked = 0,

    /// <summary>The session reached its sliding or absolute expiry while connections were open.</summary>
    Expired = 1,
}

/// <summary>
/// Closes this node's realtime connections whose session has ended. Implemented by Yanki.Realtime;
/// called by Yanki.Identity <c>Sessions</c> (m1-sessions) from its revocation poll and its expiry
/// check. Each matching connection receives <c>Error{UNAUTHENTICATED}</c> without a <c>rid</c> and is
/// then closed with 1008, the sequence <c>docs/protocol.md</c> ("Oturumun sona ermesi") defines and
/// <c>api/fixtures/ws/session_revoked.json</c> pins.
/// </summary>
public interface ISessionConnectionCloser
{
    /// <summary>
    /// Closes every connection on this node whose <see cref="SessionPrincipal.SessionId"/> is in
    /// <paramref name="sessionIds"/>. Non-blocking: frames are queued and the close is requested; it
    /// does not wait for the transport.
    /// </summary>
    /// <remarks>
    /// The caller passes every session that ended, on every node, whether or not this node holds a
    /// connection for it: the call also records the sessions for handshakes still authenticating, and
    /// that record is what keeps a session ending mid-handshake from getting a live connection.
    /// </remarks>
    /// <param name="sessionIds">Sessions that ended. Pass one set per poll, not one call per session.</param>
    /// <param name="reason">Selects the diagnostic message of the Error frame.</param>
    /// <returns>The number of connections asked to close.</returns>
    int CloseSessions(IReadOnlySet<Guid> sessionIds, SessionEndReason reason);
}
