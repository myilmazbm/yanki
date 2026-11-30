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
/// <para>M3 (T5): the conversation and team rule tables live here once, in <see cref="ConversationRules"/> and
/// <see cref="TeamRules"/> (docs/protocol.md "Takımlar ve kanallar", the table, P4, P13 (a)). The write batches take the
/// entry as a parameter and compare it with the committed role under their lock. <see cref="Permits"/> is that
/// comparison, written out for the tests and for <see cref="IsAllowedAsync(SessionPrincipal, ConversationAction, Guid, CancellationToken)"/>;
/// it is internal to this assembly, so the batches (Yanki.Data, mostly SQL) and the team code restate it and must keep
/// its three rules: (1) a caller with no stored role is permitted only with
/// <see cref="ConversationRoleRequirement.TeamOwnerWithoutMembership"/> and only as the channel's team owner; (2) the
/// team owner is raised to <c>owner</c> only in a channel; (3) roles compare by their order
/// <c>member &lt; admin &lt; owner</c> (the stored tinyint order). Only the table is shared; the rows of
/// <c>ConversationRuleTableTests</c> are the oracle a restatement is checked against.</para>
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
        // action (m3-contracts-seams).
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

    /// <summary>
    /// The conversation rule table (T5): per action the least role per conversation type, <see langword="null"/> where
    /// nobody may. Roles are ordered <c>member &lt; admin &lt; owner</c>; in a channel the role compared is the effective
    /// one (the stored channel role, <c>owner</c> for the team's owner, <see cref="Permits"/>). Every
    /// <see cref="ConversationAction"/> has an entry; an action appended later and not listed here is refused everywhere.
    /// </summary>
    /// <remarks>
    /// Sources, row by row: K9 and M2's "HTTP API (M2)" (read, group add, leave, group remove); "Silme (M3)" (moderator
    /// delete: channels only, "Grupta ve DM'de yalnız gönderen siler"); "Mention ve sayaçlar (T4)" (above
    /// <c>everyoneMaxMembers</c>: owner or admin, in a channel the effective role, in a group the group role); the table of
    /// "Takımlar ve kanallar" with P4 and P13 (a) (channel object writes without membership for the team owner; member
    /// writes and the admin role only for channel members). The M2 group endpoints answer <c>400</c> on a channel
    /// ("HTTP API (M3)"), so their actions have no channel entry: channel membership goes through
    /// <see cref="ConversationAction.ManageChannelMembers"/>.
    /// </remarks>
    internal static readonly FrozenDictionary<ConversationAction, ConversationRoleRequirement> ConversationRules =
        new Dictionary<ConversationAction, ConversationRoleRequirement>
        {
            // Content and member list: every member; a team owner who is not a channel member reads nothing (404).
            [ConversationAction.Read] = new(ConversationRole.Member, ConversationRole.Member, ConversationRole.Member),

            // M2 group membership (K9). DMs never change members; channels use the channel endpoints.
            [ConversationAction.AddMembers] = new(null, ConversationRole.Member, null),
            [ConversationAction.RemoveOthers] = new(null, ConversationRole.Owner, null),

            // Leaving: a group member; a channel member (General is refused by its own rule, not by a role).
            [ConversationAction.Leave] = new(null, ConversationRole.Member, ConversationRole.Member),

            // K5: only in a channel; the team owner needs channel membership (P4: "mesaj kaldırmak için kanalın üyesi").
            [ConversationAction.DeleteOthersMessage] = new(null, null, ConversationRole.Admin),

            // K6 above the threshold: owner or admin on every type (at or below it the batch lets every member).
            [ConversationAction.MentionEveryone] = new(ConversationRole.Admin, ConversationRole.Admin, ConversationRole.Admin),

            // Channel object (title, topic, archive): owner or admin; the team owner also without membership.
            [ConversationAction.UpdateChannel] = new(null, null, ConversationRole.Admin, TeamOwnerWithoutMembership: true),

            // Channel member writes (add, remove another): channel membership and owner or admin.
            [ConversationAction.ManageChannelMembers] = new(null, null, ConversationRole.Admin),

            // P13 (b): give or take the channel admin role: channel membership and effective role owner.
            [ConversationAction.SetChannelAdmin] = new(null, null, ConversationRole.Owner),
        }.ToFrozenDictionary();

    /// <summary>
    /// The team rule table (docs/protocol.md "Takımlar ve kanallar", the table's first two rows): the least team role per
    /// action. Every <see cref="TeamAction"/> has an entry.
    /// </summary>
    internal static readonly FrozenDictionary<TeamAction, TeamMemberRole> TeamRules =
        new Dictionary<TeamAction, TeamMemberRole>
        {
            // Read the team, its members and channels; leave; create a channel; join an open channel.
            [TeamAction.Member] = TeamMemberRole.Member,

            // Name and description, add members, remove another member, give or take the owner role.
            [TeamAction.Update] = TeamMemberRole.Owner,
            [TeamAction.AddMembers] = TeamMemberRole.Owner,
            [TeamAction.RemoveOthers] = TeamMemberRole.Owner,
            [TeamAction.SetRole] = TeamMemberRole.Owner,
        }.ToFrozenDictionary();

    public async ValueTask<bool> IsAllowedAsync(SessionPrincipal principal, AuthzAction action, CancellationToken cancellationToken)
    {
        // The contract says a missing principal is refused, not an argument error.
        if (principal is null || !OrgAdminActions.Contains(action) || !principal.IsOrgAdmin)
        {
            return false;
        }

        return await orgAdmins.IsEffectiveOrgAdminAsync(principal.UserId, cancellationToken);
    }

    /// <summary>
    /// The cached answer for a conversation action (M2 callers ask <see cref="ConversationAction.Read"/>). It compares the
    /// stored role from the member cache with <see cref="ConversationRules"/>; the cache does not know team ownership, so
    /// in a channel it never raises a member to <c>owner</c> and never lets a non-member act: it may refuse what the
    /// write batch (which reads the team role under its lock) would allow, never the other way round.
    /// </summary>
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

    /// <inheritdoc />
    public ConversationRoleRequirement RequiredRoles(ConversationAction action) =>
        ConversationRules.TryGetValue(action, out ConversationRoleRequirement? requirement) ? requirement : ConversationRoleRequirement.Nobody;

    /// <inheritdoc />
    public TeamMemberRole? RequiredTeamRole(TeamAction action) =>
        TeamRules.TryGetValue(action, out TeamMemberRole role) ? role : null;

    /// <summary>A member with <paramref name="role"/> (no team ownership known) against the table.</summary>
    internal static bool IsGranted(ConversationAction action, ConversationType type, ConversationRole role) =>
        ConversationRules.TryGetValue(action, out ConversationRoleRequirement? requirement)
        && Permits(requirement, type, role, isTeamOwner: false);

    /// <summary>
    /// The comparison every batch applies to an entry of <see cref="ConversationRules"/> (docs/protocol.md "Takımlar ve
    /// kanallar", "Yetki"): in a channel the effective role is the stored channel role, raised to <c>owner</c> when the
    /// caller owns the team; a caller who is not a member has no role and is permitted only where the entry lets the team
    /// owner act without membership. Outside channels team ownership means nothing.
    /// </summary>
    /// <param name="requirement">The action's entry.</param>
    /// <param name="type">The conversation's type.</param>
    /// <param name="storedRole">The caller's stored role; <see langword="null"/> when the caller is not a member.</param>
    /// <param name="isTeamOwner">The caller owns the channel's team (channels only).</param>
    internal static bool Permits(ConversationRoleRequirement requirement, ConversationType type, ConversationRole? storedRole, bool isTeamOwner)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        if (requirement.For(type) is not { } least)
        {
            return false;
        }

        bool teamOwner = type == ConversationType.Channel && isTeamOwner;
        if (storedRole is not { } role)
        {
            return teamOwner && requirement.TeamOwnerWithoutMembership;
        }

        ConversationRole effective = teamOwner ? ConversationRole.Owner : role;
        return effective >= least;
    }
}
