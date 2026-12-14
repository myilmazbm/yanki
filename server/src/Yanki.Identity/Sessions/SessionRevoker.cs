using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;
using Yanki.Core.Push;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>
/// <see cref="ISessionRevoker"/>: sets <c>revoked_at</c> in SQL (durable first), then lets this node
/// react at once (cache drop, connections closed) instead of at its next poll. Every other node learns
/// about it from its end poll (decision K4). M5 (T15 b, m5-push-core): right after the revocation the session's web push
/// subscriptions are removed (sign-out, an administrator's revocation, every session of a person, a disabled account), so
/// a shared computer's next person is never notified; a removal that fails changes nothing for the revocation (the push
/// rule never reads an ended session's subscription, and the sweeper's delete removes it).
/// </summary>
internal sealed class SessionRevoker(
    SqlSessionStore store,
    SessionEndDispatcher dispatcher,
    TimeProvider timeProvider,
    ILogger<SessionRevoker> logger,
    IPushSubscriptionStore? pushSubscriptions = null) : ISessionRevoker
{
    private static readonly Action<ILogger, string, Exception?> PushRemovalFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(YankiLogEventIds.PushFirst + 7, "PushSessionEndRemovalFailed"),
        "The web push subscriptions of an ended session could not be removed ({ExceptionType}); the push rule never sends to an ended session, and the session sweeper removes them.");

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
        await RemovePushSubscriptionsAsync(store => store.RemoveForSessionsAsync([sessionId], CancellationToken.None));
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
        await RemovePushSubscriptionsAsync(store => store.RemoveForUserAsync(userId, CancellationToken.None));
        return revoked.Count;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The revocation is committed; a failed clean-up must not turn it into an error (see the type's remark).")]
    private async Task RemovePushSubscriptionsAsync(Func<IPushSubscriptionStore, Task<int>> remove)
    {
        if (pushSubscriptions is null)
        {
            return;
        }

        try
        {
            await remove(pushSubscriptions);
        }
        catch (Exception ex)
        {
            string type = ex.GetType().Name;
            PushRemovalFailed(logger, type, null);
        }
    }
}
