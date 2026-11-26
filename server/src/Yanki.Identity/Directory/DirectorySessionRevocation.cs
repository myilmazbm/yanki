using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Directory;

/// <summary>
/// Revokes the sessions of users the directory disabled, through <see cref="ISessionRevoker"/> (m1-sessions).
/// Resolved when first needed, not at construction, so the directory area starts on a node where the
/// sessions area is not registered; a sync that then has something to revoke fails and is retried.
/// </summary>
internal sealed class DirectorySessionRevocation(IServiceProvider services)
{
    /// <summary>Revokes every active session of each user.</summary>
    /// <returns>Number of sessions revoked.</returns>
    /// <exception cref="InvalidOperationException">No <see cref="ISessionRevoker"/> is registered.</exception>
    public async Task<int> RevokeAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
        {
            return 0;
        }

        ISessionRevoker revoker = services.GetService<ISessionRevoker>()
            ?? throw new InvalidOperationException("No ISessionRevoker is registered: sessions of disabled directory users cannot be revoked.");
        int revoked = 0;
        foreach (Guid userId in userIds)
        {
            revoked += await revoker.RevokeUserSessionsAsync(userId, SessionRevocationReason.UserDisabled, cancellationToken);
        }

        return revoked;
    }
}
