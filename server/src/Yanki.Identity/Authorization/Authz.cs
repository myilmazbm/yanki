using System.Collections.Frozen;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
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
/// so the extra indexed read is cheap.</para>
/// <para>Conversation roles (M2, plan T4, K9) come from the node's member cache
/// (<see cref="IConversationMembership"/>), the source delivery uses too: <c>conv_member</c> is any member
/// (role member or admin), <c>conv_owner</c> the member with role owner. The table is
/// <see cref="IsGranted"/>.</para>
/// </remarks>
internal sealed class Authz(IOrgAdminLookup orgAdmins, IConversationMembership memberships) : IAuthz
{
    /// <summary>Everything org_admin may do (M1, and M3's admin panel actions).</summary>
    internal static readonly FrozenSet<AuthzAction> OrgAdminActions = new[]
    {
        AuthzAction.IdentitySourcesRead,
        AuthzAction.IdentitySourcesWrite,
        AuthzAction.DirectorySyncTrigger,
        AuthzAction.SessionsRead,
        AuthzAction.SessionsRevoke,

        // M3 (K10, K4 a): the admin panel and the restricted team creation; org_admin holds every organisation-wide
        // action (m3-contracts-seams). The conversation and team rule tables (T5) are m3-chat's.
        AuthzAction.TeamsCreateWhenRestricted,
        AuthzAction.NodesRead,
        AuthzAction.MetricsRead,
        AuthzAction.ClientErrorsRead,
        AuthzAction.SearchStatusRead,
        AuthzAction.LossAuditRead,
        AuthzAction.AuditLogRead,
        AuthzAction.JobsRead,
        AuthzAction.TeamsModerate,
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

    public async ValueTask<bool> IsAllowedAsync(
        SessionPrincipal principal,
        ConversationAction action,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        if (principal is null)
        {
            return false;
        }

        ConversationMembership? membership = await memberships.GetAsync(conversationId, cancellationToken);
        return membership is not null
            && membership.TryGetMember(principal.UserId, out MemberRecord? member)
            && IsGranted(action, membership.Type, member.Role);
    }

    /// <summary>
    /// The conversation role table (K9). Every member reads; in a group every member adds members and may
    /// leave, and the owner also removes others. DMs and channels have no membership changes in M2 (channel
    /// management is M3), and an action appended later is refused until it is given here.
    /// </summary>
    internal static bool IsGranted(ConversationAction action, ConversationType type, ConversationRole role) => action switch
    {
        ConversationAction.Read => true,
        ConversationAction.AddMembers or ConversationAction.Leave => type == ConversationType.Group,
        ConversationAction.RemoveOthers => type == ConversationType.Group && role == ConversationRole.Owner,
        _ => false,
    };
}
