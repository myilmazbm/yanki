using Yanki.Core.Sessions;

namespace Yanki.Core.Identity;

/// <summary>
/// Organisation-wide actions that need a role. M1 has one meaningful role, org_admin, which holds all
/// of them; team and conversation roles (M2/M3) add resource-scoped checks next to these. Values are
/// only ever appended.
/// </summary>
public enum AuthzAction
{
    /// <summary>List and read identity sources (secrets are never readable).</summary>
    IdentitySourcesRead = 0,

    /// <summary>Create, update, enable, disable and delete identity sources.</summary>
    IdentitySourcesWrite = 1,

    /// <summary>Trigger a directory sync.</summary>
    DirectorySyncTrigger = 2,

    /// <summary>List sessions of any user.</summary>
    SessionsRead = 3,

    /// <summary>Revoke a session, or every session of a user.</summary>
    SessionsRevoke = 4,
}

/// <summary>
/// The single authorization decision point (plan §3.6 "tek Authz sınıfı"). Implemented by
/// Yanki.Identity <c>Authorization</c> (m1-admin); called by every endpoint that needs a role, the
/// admin API first. Default deny: an unknown action or a missing principal is refused.
/// </summary>
public interface IAuthz
{
    /// <summary>Whether <paramref name="principal"/> may perform <paramref name="action"/>.</summary>
    ValueTask<bool> IsAllowedAsync(SessionPrincipal principal, AuthzAction action, CancellationToken cancellationToken);
}
