using Yanki.Core.Domain;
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

    /// <summary>
    /// M3 (K4 a): create a team while <c>Yanki:Teams:CreateRestrictedToAdmins</c> is true (otherwise every user may and
    /// this action is not asked).
    /// </summary>
    TeamsCreateWhenRestricted = 5,

    /// <summary>M3 (K10): read the nodes and their versions.</summary>
    NodesRead = 6,

    /// <summary>M3 (K10, T11): read the minute metrics.</summary>
    MetricsRead = 7,

    /// <summary>M3 (K10, T11): read client error reports.</summary>
    ClientErrorsRead = 8,

    /// <summary>M3 (K10, T9): read the search index status of every search node.</summary>
    SearchStatusRead = 9,

    /// <summary>M3 (K10, T12): read the loss audit result.</summary>
    LossAuditRead = 10,

    /// <summary>M3 (K10): read the audit log.</summary>
    AuditLogRead = 11,

    /// <summary>M3 (K10): read the job queue.</summary>
    JobsRead = 12,

    /// <summary>
    /// M3 (K10, K11 a): moderate teams and channels: list every team and channel (private ones included, never their
    /// content), archive a channel, remove a member from a team or a channel, remove a message, assign an owner to an
    /// ownerless team. Every use writes an audit row in its own transaction.
    /// </summary>
    TeamsModerate = 13,

    /// <summary>
    /// M4 (K5, K7): read the file policy and the lists of harmful, unscannable and not scanned files (ids, sizes, types
    /// and states; never a file's name or content, K11 a).
    /// </summary>
    FilesRead = 14,

    /// <summary>M4 (K5, K7): change the file policy (file limit, blocked extensions, download of not scanned files). Audited.</summary>
    FilesPolicyWrite = 15,

    /// <summary>
    /// M5: read the media nodes with their health, the live calls with their participants and the state of push (never a
    /// key, a token, a subscription's address, a meeting's title or secret).
    /// </summary>
    MediaRead = 16,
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

    /// <summary>
    /// Whether <paramref name="principal"/> may perform <paramref name="action"/> on
    /// <paramref name="conversationId"/> (M2, plan T4): resource-scoped roles <c>conv_member</c> and
    /// <c>conv_owner</c> from <c>Yanki.Core.Conversations.IConversationMembership</c>, the same cached source
    /// delivery uses. False for a conversation that does not exist and for a non-member alike, so callers
    /// answer both with the same <c>NOT_FOUND</c>. Implemented by m2-chat in
    /// <c>Yanki.Identity/Authorization</c>; the default refuses everything (default deny until then).
    /// </summary>
    /// <remarks>
    /// Role table (K9): a member (role member or admin) has
    /// <see cref="ConversationAction.Read"/>, <see cref="ConversationAction.AddMembers"/> (groups) and
    /// <see cref="ConversationAction.Leave"/>; the owner has these and
    /// <see cref="ConversationAction.RemoveOthers"/>. Reads that SQL checks again in the same statement
    /// (history, changes, member list) still ask here first only when the caller wants the cached answer;
    /// the statement's answer is authoritative.
    /// </remarks>
    ValueTask<bool> IsAllowedAsync(
        SessionPrincipal principal,
        ConversationAction action,
        Guid conversationId,
        CancellationToken cancellationToken) => ValueTask.FromResult(false);

    /// <summary>
    /// M3 (T5): the conversation rule table. The least role a member needs for <paramref name="action"/>, per
    /// conversation type; <see langword="null"/> for a type where nobody may. The write batches take the answer as a
    /// parameter and compare it with the member's effective role under the conversation lock (in a channel the team
    /// owner counts as <c>owner</c>; docs/protocol.md "Takımlar ve kanallar"), so the rule is written once, here, and
    /// SQL decides with committed state. Roles are ordered <c>member &lt; admin &lt; owner</c>. Pure, no I/O.
    /// Implemented by m3-chat in <c>Yanki.Identity/Authorization</c>; the default denies every action on every type.
    /// </summary>
    ConversationRoleRequirement RequiredRoles(ConversationAction action) => ConversationRoleRequirement.Nobody;

    /// <summary>
    /// M3 (T5): the team rule table: the least team role <paramref name="action"/> needs, or <see langword="null"/>
    /// when no role may (docs/protocol.md "Takımlar ve kanallar", the table). The team writes take it as a parameter
    /// and decide under the <c>teams</c> row lock. Pure, no I/O. Implemented by m3-chat; the default denies.
    /// </summary>
    TeamMemberRole? RequiredTeamRole(TeamAction action) => null;
}

/// <summary>
/// M3 (T5): the least conversation role an action needs, per conversation type; <see langword="null"/> = nobody may on
/// that type. A batch reads the entry of the conversation's type under the lock. The whole rule of an action is this
/// record: the batches (m3-teams, m3-message-data) apply it as written here and hard-code no exemption of their own.
/// </summary>
/// <param name="Dm">In a DM.</param>
/// <param name="Group">In a group.</param>
/// <param name="Channel">
/// In a channel, compared with the caller's <b>effective role</b> (docs/protocol.md "Takımlar ve kanallar"): the stored
/// channel role of a member, raised to <c>owner</c> when the caller is the team's owner (the team role read under the
/// conversation lock without locking <c>teams</c> in a message batch, P3, or under the <c>teams</c> lock taken first in a
/// team or channel write). A caller who is not a channel member has no effective role, unless
/// <paramref name="TeamOwnerWithoutMembership"/> lets the team owner act as <c>owner</c> without membership.
/// </param>
/// <param name="TeamOwnerWithoutMembership">
/// Channels only: the team's owner may perform the action without being a member of the channel, with the effective
/// role <c>owner</c> (protocol table: "takım sahibi için üyelik gerekmez"; m3-chat sets it for
/// <see cref="ConversationAction.UpdateChannel"/> only). False: channel membership is required, and a non-member team
/// owner is refused as the protocol orders (<c>403</c> where it sees the channel, otherwise <c>404</c>).
/// </param>
public sealed record ConversationRoleRequirement(
    ConversationRole? Dm,
    ConversationRole? Group,
    ConversationRole? Channel,
    bool TeamOwnerWithoutMembership = false)
{
    /// <summary>Nobody may, on any type (default deny).</summary>
    public static ConversationRoleRequirement Nobody { get; } = new(null, null, null);

    /// <summary>The entry of <paramref name="type"/>.</summary>
    public ConversationRole? For(ConversationType type) => type switch
    {
        ConversationType.Dm => Dm,
        ConversationType.Group => Group,
        ConversationType.Channel => Channel,
        _ => null,
    };

    /// <summary>
    /// The one comparison of this requirement with a caller (docs/protocol.md "Takımlar ve kanallar", "Yetki"), its three
    /// rules: (1) a caller with no stored role is permitted only as the channel's team owner and only where
    /// <see cref="TeamOwnerWithoutMembership"/> says so; (2) the team owner is raised to <c>owner</c> only in a channel;
    /// (3) roles compare in the order <c>member &lt; admin &lt; owner</c>. <c>Authz</c> and the team use cases call this;
    /// the SQL batches restate it with the requirement as parameters (the oracle: <c>ConversationRuleTableTests</c>).
    /// </summary>
    /// <param name="type">The conversation's type.</param>
    /// <param name="storedRole">The caller's stored role; <see langword="null"/> when the caller is not a member.</param>
    /// <param name="isTeamOwner">The caller owns the channel's team (channels only).</param>
    public bool Permits(ConversationType type, ConversationRole? storedRole, bool isTeamOwner)
    {
        if (For(type) is not { } least)
        {
            return false;
        }

        bool teamOwner = type == ConversationType.Channel && isTeamOwner;
        if (storedRole is not { } role)
        {
            return teamOwner && TeamOwnerWithoutMembership;
        }

        ConversationRole effective = teamOwner ? ConversationRole.Owner : role;
        return effective >= least;
    }
}

/// <summary>M3 (T5): team-scoped actions (docs/protocol.md "Takımlar ve kanallar", the table). Values are only ever appended.</summary>
public enum TeamAction
{
    /// <summary>Read the team, its members and its channel list; leave the team; create a channel.</summary>
    Member = 0,

    /// <summary>Change the team's name and description.</summary>
    Update = 1,

    /// <summary>Add users to the team.</summary>
    AddMembers = 2,

    /// <summary>Remove another member from the team.</summary>
    RemoveOthers = 3,

    /// <summary>Give or take the team owner role.</summary>
    SetRole = 4,
}

/// <summary>Conversation-scoped actions (M2). Values are only ever appended.</summary>
public enum ConversationAction
{
    /// <summary>Read the conversation: history, changes, member list, resume replay, focus and typing.</summary>
    Read = 0,

    /// <summary>Add members to a group (K9: every member).</summary>
    AddMembers = 1,

    /// <summary>Leave the conversation.</summary>
    Leave = 2,

    /// <summary>Remove another member (K9: the owner only).</summary>
    RemoveOthers = 3,

    /// <summary>M3 (K5): delete another member's message (moderator delete; in a channel: owner or admin).</summary>
    DeleteOthersMessage = 4,

    /// <summary>
    /// M3 (K6): mention everyone in a conversation above <c>ChatOptions.EveryoneMaxMembers</c> members (at or below it
    /// every member may).
    /// </summary>
    MentionEveryone = 5,

    /// <summary>M3: change a channel's title, topic or archive state (the team owner without membership too: <see cref="ConversationRoleRequirement.TeamOwnerWithoutMembership"/>).</summary>
    UpdateChannel = 6,

    /// <summary>M3: add members to a channel, or remove another member (the caller must be a channel member).</summary>
    ManageChannelMembers = 7,

    /// <summary>M3 (P13 b): give or take the channel admin role.</summary>
    SetChannelAdmin = 8,
}
