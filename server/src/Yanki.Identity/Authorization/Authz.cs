using System.Collections.Frozen;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Authorization;

/// <summary>
/// The single authorization decision point (<see cref="IAuthz"/>). Default deny: a missing principal,
/// an action no role grants, or a role the database no longer confirms is refused.
/// </summary>
/// <remarks>
/// <para>M1 has one meaningful role, org_admin, which holds every organisation-wide action in
/// <see cref="OrgAdminActions"/>. A value appended to <see cref="AuthzAction"/> later is refused until
/// a role is given it here explicitly; nothing widens implicitly.</para>
/// <para>org_admin needs both the session's flag (<see cref="SessionPrincipal.IsOrgAdmin"/>, fixed
/// when the session was authenticated) and the user's current row (<see cref="IOrgAdminLookup"/>):
/// a directory sync that drops the admin group, a removed emergency grant or a disabled user takes
/// effect on the next admin request, not when a cached principal expires. Admin requests are rare,
/// so the extra indexed read is cheap. Team and conversation roles (M2/M3) will add resource-scoped
/// checks next to this one, with their own lookups.</para>
/// </remarks>
internal sealed class Authz(IOrgAdminLookup orgAdmins) : IAuthz
{
    /// <summary>Everything org_admin may do in M1.</summary>
    internal static readonly FrozenSet<AuthzAction> OrgAdminActions = new[]
    {
        AuthzAction.IdentitySourcesRead,
        AuthzAction.IdentitySourcesWrite,
        AuthzAction.DirectorySyncTrigger,
        AuthzAction.SessionsRead,
        AuthzAction.SessionsRevoke,
    }.ToFrozenSet();

    public async ValueTask<bool> IsAllowedAsync(SessionPrincipal principal, AuthzAction action, CancellationToken cancellationToken)
    {
        // The contract says a missing principal is refused, not an argument error.
        if (principal is null || !OrgAdminActions.Contains(action) || !principal.IsOrgAdmin)
        {
            return false;
        }

        return await orgAdmins.IsEffectiveOrgAdminAsync(principal.UserId, cancellationToken);
    }
}
