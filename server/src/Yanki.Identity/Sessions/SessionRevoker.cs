using Microsoft.Extensions.Logging;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>
/// <see cref="ISessionRevoker"/>: sets <c>revoked_at</c> in SQL (durable first), then lets this node
/// react at once (cache drop, connections closed) instead of at its next poll. Every other node learns
/// about it from its end poll (decision K4). M5 (T15 b, P25): the session's web push subscriptions are deleted in the
/// revocation's own SQL transaction (sign-out, an administrator's revocation, every session of a person, a disabled
/// account; <see cref="SqlSessionStore"/>), so a shared computer's next person is never notified and no subscription
/// outlives a committed revocation.
/// </summary>
internal sealed class SessionRevoker(
    SqlSessionStore store,
    SessionEndDispatcher dispatcher,
    TimeProvider timeProvider,
    ILogger<SessionRevoker> logger) : ISessionRevoker
{
    /// <inheritdoc />
    public async ValueTask<bool> RevokeSessionAsync(Guid sessionId, SessionRevocationReason reason, CancellationToken cancellationToken)
    {
        DateTime now = IdentitySql.Truncate(timeProvider.GetUtcNow());
        DateTime? revokedAt = await store.RevokeAsync(sessionId, now, cancellationToken);
        if (revokedAt is not { } at)
        {
            return false;
        }

        SessionsLog.SessionRevoked(logger, sessionId, reason);
        dispatcher.DispatchLocalRevocations([new RevokedSession(sessionId, at)]);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<int> RevokeUserSessionsAsync(Guid userId, SessionRevocationReason reason, CancellationToken cancellationToken)
    {
        DateTime now = IdentitySql.Truncate(timeProvider.GetUtcNow());
        IReadOnlyList<RevokedSession> revoked = await store.RevokeUserAsync(userId, now, cancellationToken);
        if (revoked.Count == 0)
        {
            return 0;
        }

        SessionsLog.UserSessionsRevoked(logger, revoked.Count, userId, reason);
        dispatcher.DispatchLocalRevocations(revoked);
        return revoked.Count;
    }
}
