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

    /// <summary>
    /// Whether <paramref name="principal"/> may perform <paramref name="action"/> on
    /// <paramref name="conversationId"/> (M2, plan T4): resource-scoped roles <c>conv_member</c> and
    /// <c>conv_owner</c> from <c>Yanki.Core.Conversations.IConversationMembership</c>, the same cached source
    /// delivery uses. False for a conversation that does not exist and for a non-member alike, so callers
    /// answer both with the same <c>NOT_FOUND</c>. Implemented by m2-chat in
    /// <c>Yanki.Identity/Authorization</c>; the default refuses everything (default deny until then).
    /// </summary>
    /// <remarks>
    /// Role table (owner decision pending: K9): a member (role member or admin) has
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
}
