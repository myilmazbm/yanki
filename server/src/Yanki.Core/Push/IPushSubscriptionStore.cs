namespace Yanki.Core.Push;

/// <summary>
/// M5 (T15 b): web push subscriptions. A subscription belongs to the session that registered it (and through it to a
/// person and a device). Nothing here sends anything.
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-schema (<c>Yanki.Data.Push.SqlPushSubscriptionStore</c>). <b>Called by</b>
/// m5-push-core: the registration endpoints (<see cref="PutAsync"/>, <see cref="RemoveAsync"/>), the sender
/// (<see cref="RemoveGoneAsync"/> when the push service answers 404 or 410), the push rule
/// (<see cref="ReadForUsersAsync"/>) and the session-end hooks (<see cref="RemoveForSessionsAsync"/>,
/// <see cref="RemoveForUserAsync"/>).</para>
/// <para><b>Where a session ends today</b> (the places m5-push-core calls from; this package edits none of them): every
/// revocation goes through <c>Yanki.Identity.Sessions.SessionRevoker</c> (<c>ISessionRevoker</c>):
/// <c>RevokeSessionAsync</c> (sign-out from <c>SessionEndpoints</c>, an administrator's single revocation from
/// <c>SessionAdmin</c>) and <c>RevokeUserSessionsAsync</c> (an administrator's "all sessions" from <c>SessionAdmin</c>,
/// a user disabled or removed in the directory from <c>DirectorySessionRevocation</c>). The call belongs right after the
/// store's revocation returned rows: <see cref="RemoveForSessionsAsync"/> with the revoked session, and
/// <see cref="RemoveForUserAsync"/> for the user-wide revocation. Expiry has no call site (the end poll only finds it:
/// <c>SessionEndDispatcher.DispatchExpired</c>); it needs none: <see cref="ReadForUsersAsync"/> never returns a
/// subscription whose session is revoked or expired, and the session sweeper's delete removes the rows by cascade.
/// So a missed removal call can never make a push reach a session that ended.</para>
/// <para><b>What it may log.</b> Counts and result kinds. Never an endpoint, a key, or a user–subscription pair.</para>
/// </remarks>
public interface IPushSubscriptionStore
{
    /// <summary>
    /// Puts the session's subscription. One row per endpoint: registering an endpoint again replaces its row, whoever
    /// held it before (the same browser under another person's session moves to that person). Idempotent.
    /// </summary>
    /// <returns><see cref="PushSubscriptionPut.SessionGone"/> when the session is not this user's live session (nothing written).</returns>
    Task<PushSubscriptionPut> PutAsync(PushSubscriptionRegistration registration, CancellationToken cancellationToken);

    /// <summary>Removes the subscription with this endpoint if it belongs to <paramref name="userId"/>; another person's is left alone.</summary>
    /// <returns>True when a row was removed.</returns>
    Task<bool> RemoveAsync(Guid userId, string endpoint, CancellationToken cancellationToken);

    /// <summary>Removes the subscription with this endpoint whoever it belongs to: the push service said it is gone.</summary>
    Task<bool> RemoveGoneAsync(string endpoint, CancellationToken cancellationToken);

    /// <summary>Removes every subscription of these sessions (sign-out, revocation). Idempotent.</summary>
    /// <returns>The number of rows removed.</returns>
    Task<int> RemoveForSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken cancellationToken);

    /// <summary>Removes every subscription of the person (all their sessions were revoked). Idempotent.</summary>
    /// <returns>The number of rows removed.</returns>
    Task<int> RemoveForUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// The push rule's look-up: the subscriptions of these people whose session is live (not revoked, not expired at
    /// <paramref name="now"/>), each with the session's device (T15 a: the rule is per device). One seek per person.
    /// </summary>
    Task<IReadOnlyList<PushTarget>> ReadForUsersAsync(IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken cancellationToken);
}

/// <summary>A subscription to put.</summary>
/// <param name="UserId">The calling session's user.</param>
/// <param name="SessionId">The calling session.</param>
/// <param name="Endpoint">Passes <see cref="PushBounds.IsValidEndpoint"/>.</param>
/// <param name="P256dh">65 bytes, an uncompressed P-256 point.</param>
/// <param name="Auth">16 bytes.</param>
/// <param name="Now">The node's clock, UTC.</param>
public sealed record PushSubscriptionRegistration(Guid UserId, Guid SessionId, string Endpoint, byte[] P256dh, byte[] Auth, DateTime Now)
{
    /// <summary>No endpoint, no key.</summary>
    public override string ToString() => "PushSubscriptionRegistration";
}

/// <summary>What a put did.</summary>
public enum PushSubscriptionPut
{
    /// <summary>A new row.</summary>
    Created = 0,

    /// <summary>The endpoint had a row; it was replaced.</summary>
    Replaced = 1,

    /// <summary>The session is revoked, expired or not this user's: nothing was written.</summary>
    SessionGone = 2,
}

/// <summary>One subscription the push rule may send to.</summary>
/// <param name="UserId">The person.</param>
/// <param name="SessionId">The session that registered it (the rule skips a session with an open connection).</param>
/// <param name="DeviceId">The session's device, when it registered one.</param>
/// <param name="Endpoint">The push service's URL.</param>
/// <param name="P256dh">The browser's public key.</param>
/// <param name="Auth">The authentication secret.</param>
public sealed record PushTarget(Guid UserId, Guid SessionId, Guid? DeviceId, string Endpoint, byte[] P256dh, byte[] Auth)
{
    /// <summary>No endpoint, no key, no user–session pair.</summary>
    public override string ToString() => "PushTarget";
}
