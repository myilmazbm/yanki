using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Core.Identity;

namespace Yanki.Core.Data;

/// <summary>
/// M3 (T5, T6, K4, P3–P6, P13, P15): the team and channel reads and writes behind <c>/api/v1/teams/**</c>,
/// <c>/api/v1/channels/**</c>, <c>PUT /api/v1/conversations/{id}/settings</c> and the admin moderation. Implemented by
/// m3-teams in <c>Yanki.Data/Teams</c> (with <c>SqlConversationWriter</c>); called by the team use cases
/// (<c>Yanki.Core/Teams</c>, m3-teams) and, for moderation, through <see cref="ITeamModeration"/>. Singleton, thread-safe,
/// callable without a DI scope. Transient failures throw <see cref="DataUnavailableException"/>.
/// </summary>
/// <remarks>
/// <para><b>Rules every method keeps</b> (docs/protocol.md "Takımlar ve kanallar"):</para>
/// <list type="bullet">
/// <item>Lock order (T5, P3): an operation that checks or changes team membership or a team role locks the <c>teams</c>
/// row first (the mode is m3-teams' choice), then <c>conversations</c> rows (several: in id order), then
/// <c>conversation_members</c>. No method here is called from a message batch; message batches never lock
/// <c>teams</c>.</item>
/// <item>Channel methods are keyed by the channel id only. A channel's <c>team_id</c> never changes: read it without a
/// lock (and without <c>UPDLOCK</c> on <c>conversations</c>), then lock <c>teams</c>, then the conversation row, and
/// re-check under that lock that the row is still a channel of that team (otherwise "not found"). Never lock the
/// conversation row to find the team.</item>
/// <item>Rules come in as parameters (T5): the least role is the caller's answer from <c>IAuthz.RequiredTeamRole</c> or
/// <c>IAuthz.RequiredRoles</c>; SQL compares it with the committed role under the lock. In a channel the effective
/// role and the team owner's exemption from membership are exactly as <see cref="ConversationRoleRequirement"/> states
/// (its <c>TeamOwnerWithoutMembership</c>); no method hard-codes either.</item>
/// <item>"Not found" covers no such team or channel, a conversation that is not a team channel, and a caller the
/// protocol answers 404 (the same answer, no existence leak); the caller maps statuses to the protocol order.</item>
/// <item>Every write that changes a member set increments <c>members_rev</c> and keeps <c>member_count</c> (P9) in the
/// same statement; one that changes nothing changes no counter. Ownership passes to the oldest member (ties: smallest
/// canonical id string) when the last owner leaves (K9's group rule).</item>
/// <item>Returned <see cref="SyncConversationRecord"/>s are the caller's own row, as <c>/sync</c> would return it.</item>
/// </list>
/// <para>Every member has a default body that refuses loudly, so the M2 composition compiles before m3-teams.</para>
/// </remarks>
public interface ITeamStore
{
    /// <summary>The caller's teams with their role (<c>GET /api/v1/teams</c>).</summary>
    Task<IReadOnlyList<TeamRecord>> ListTeamsAsync(Guid userId, CancellationToken cancellationToken) => throw Pending();

    /// <summary>One team as the caller sees it; null when no such team or the caller is not a member.</summary>
    Task<TeamRecord?> GetTeamAsync(Guid teamId, Guid userId, CancellationToken cancellationToken) => throw Pending();

    /// <summary>
    /// The team a creator made with <paramref name="requestId"/>, if any (idempotency key <c>(creator, requestId)</c>,
    /// M2's group rule), answered before the creation bucket is spent.
    /// </summary>
    Task<TeamCreateResult> FindTeamCreationAsync(Guid creatorId, Guid requestId, CancellationToken cancellationToken) => throw Pending();

    /// <summary>
    /// Creates the team, its owner membership and its General channel (public, no stored title, the creator its owner
    /// with <c>last_read_seq</c> 0, <c>members_rev</c> 1), or returns what this key already created.
    /// </summary>
    Task<TeamCreateResult> CreateTeamAsync(TeamCreateRequest request, CancellationToken cancellationToken) => throw Pending();

    /// <summary>Name and description; <c>""</c> as the description clears it.</summary>
    Task<TeamWriteResult> UpdateTeamAsync(TeamUpdateRequest request, CancellationToken cancellationToken) => throw Pending();

    /// <summary>One page of a team's members, for a member; null when not a member or no such team.</summary>
    Task<TeamMembersPage?> ListTeamMembersAsync(Guid teamId, Guid userId, Guid? afterUserId, int limit, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>
    /// Adds users to the team (already-members ignored); each added user joins General
    /// (<c>last_read_seq</c> = its <c>last_seq</c>). Unknown or inactive users fail the whole request.
    /// </summary>
    Task<TeamMemberChangeResult> AddTeamMembersAsync(Guid teamId, Guid actorId, IReadOnlyCollection<Guid> userIds, TeamMemberRole requiredRole, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>
    /// Removes a member from the team, or leaves when the target is the caller (no role needed then): every channel
    /// membership of the target in the team is removed in the lock order, ownership passes where the target was the
    /// last owner. <paramref name="requiredRole"/> applies to removing someone else.
    /// </summary>
    Task<TeamMemberChangeResult> RemoveTeamMemberAsync(Guid teamId, Guid actorId, Guid targetUserId, TeamMemberRole requiredRole, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>Gives or takes the team owner role; the last owner cannot be made a member.</summary>
    Task<TeamMemberChangeResult> SetTeamRoleAsync(Guid teamId, Guid actorId, Guid targetUserId, TeamMemberRole role, TeamMemberRole requiredRole, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>
    /// One page of a team's channel list (P5): every public channel, the private channels the caller is a member of
    /// (the team owner: every private channel). Order: General first, then the folded title (<c>NameFolding</c>)
    /// ordinal, then the canonical id string. Null when the caller is not a team member.
    /// </summary>
    Task<ChannelPage?> ListChannelsAsync(Guid teamId, Guid userId, ChannelListCursor? after, int limit, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>The channel a creator made in a team with <paramref name="requestId"/>, if any.</summary>
    Task<ChannelCreateResult> FindChannelCreationAsync(Guid teamId, Guid creatorId, Guid requestId, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>
    /// Creates a channel (the creator its owner, <c>last_read_seq</c> 0, <c>members_rev</c> 1) within the team's channel cap.
    /// M4 (T16): after the cap and under the <c>teams</c> row lock, <see cref="TeamOutcomeStatus.Conflict"/> when a channel
    /// the creator sees in the team's channel list (archived ones included, General never) has the same folded title
    /// (<c>NameFolding</c>, ordinal); a channel the creator cannot see never conflicts.
    /// </summary>
    Task<ChannelCreateResult> CreateChannelAsync(ChannelCreateRequest request, CancellationToken cancellationToken) => throw Pending();

    /// <summary>
    /// Joins a public channel (<c>visible_from_seq</c> 1, <c>last_read_seq</c> = <c>last_seq</c>); for a private one the
    /// protocol's order: already a member → no change; team owner → forbidden; otherwise not found.
    /// </summary>
    Task<ChannelMemberChangeResult> JoinChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken) => throw Pending();

    /// <summary>Leaves a channel (not General); ownership passes when the last owner leaves.</summary>
    Task<ChannelMemberChangeResult> LeaveChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken) => throw Pending();

    /// <summary>Adds team members to a channel; the caller must be a channel member with <paramref name="required"/>.</summary>
    Task<ChannelMemberChangeResult> AddChannelMembersAsync(Guid channelId, Guid actorId, IReadOnlyCollection<Guid> userIds, ConversationRoleRequirement required, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>Removes another member from a channel (never its stored owner, never from General).</summary>
    Task<ChannelMemberChangeResult> RemoveChannelMemberAsync(Guid channelId, Guid actorId, Guid targetUserId, ConversationRoleRequirement required, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>Sets a channel member's role to admin or member (P13 b); never the owner's or the caller's own.</summary>
    Task<ChannelMemberChangeResult> SetChannelRoleAsync(Guid channelId, Guid actorId, Guid targetUserId, ConversationRole role, ConversationRoleRequirement required, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>
    /// Title, topic (<c>""</c> clears it) and archive state; whether the team owner may without membership comes from the
    /// request's requirement (<see cref="ConversationRoleRequirement.TeamOwnerWithoutMembership"/>).
    /// M4 (T16): a title that differs from the stored one is checked as on creation, after every other check and right
    /// before the write (<see cref="TeamOutcomeStatus.Conflict"/>); the channel never conflicts with itself.
    /// </summary>
    Task<ChannelWriteResult> UpdateChannelAsync(ChannelUpdateRequest request, CancellationToken cancellationToken) => throw Pending();

    /// <summary>The caller's own <c>muted</c> and <c>notify_level</c>, in any conversation type.</summary>
    Task<SettingsWriteResult> UpdateSettingsAsync(Guid conversationId, Guid userId, bool? muted, NotifyLevel? notifyLevel, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>The refusal of a member m3-teams has not written yet.</summary>
    private static NotSupportedException Pending() => new("Teams and channels are not implemented yet (m3-teams).");
}

/// <summary>
/// M3 (K10, K11 a): the org admin's moderation of teams and channels (admin panel). Implemented by m3-teams in
/// <c>Yanki.Core/Teams</c>; called by the admin endpoints (m3-admin-api). Every write runs in the lock order of
/// <see cref="ITeamStore"/>, writes its <c>audit_logs</c> row in the same transaction with the actor's id and client
/// address (P20 d, as M1's admin audit) and publishes the same hints as the member-facing writes. The admin never gains
/// read access to content.
/// </summary>
public interface ITeamModeration
{
    /// <summary>Every team, by name, paged.</summary>
    Task<AdminTeamPage> ListTeamsAsync(AdminTeamCursor? after, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Team moderation is not implemented yet (m3-teams).");

    /// <summary>Every channel of a team, private ones included (name, owner, member count, archive state; never content). Null when no such team.</summary>
    Task<ChannelPage?> ListChannelsAsync(Guid teamId, ChannelListCursor? after, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Team moderation is not implemented yet (m3-teams).");

    /// <summary>
    /// P20 (b): one page of a team's members (<paramref name="channelId"/> null, with their team roles), or of one public
    /// channel of the team (with their stored channel roles), ordered by the canonical user id string. A private channel's
    /// member list stays closed to the administrator (K11 a): <see cref="AdminMemberListStatus.Private"/>, nothing read.
    /// </summary>
    Task<AdminMemberPage> ListMembersAsync(Guid teamId, Guid? channelId, Guid? afterUserId, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The admin member list is not implemented yet (m3-admin-followups).");

    /// <summary>Archives or unarchives a channel (<c>conversation.archive</c>, <c>conversation.unarchive</c>); General cannot be archived.</summary>
    Task<ModerationResult> SetChannelArchivedAsync(ModerationActor actor, Guid channelId, bool archived, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Team moderation is not implemented yet (m3-teams).");

    /// <summary>
    /// Removes a member from a channel other than General (<c>conversation.member_remove</c>); the stored owner too
    /// (P20 av), after which ownership passes to the oldest member, who is told.
    /// </summary>
    Task<ModerationResult> RemoveChannelMemberAsync(ModerationActor actor, Guid channelId, Guid userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Team moderation is not implemented yet (m3-teams).");

    /// <summary>Removes a member from a team and every channel of it (<c>team.member_remove</c>).</summary>
    Task<ModerationResult> RemoveTeamMemberAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Team moderation is not implemented yet (m3-teams).");

    /// <summary>
    /// Makes a user (made a team member when not one) the owner of a team that has no owner (<c>team.owner_assign</c>,
    /// K10, P20 c); a team that has one is <see cref="TeamOutcomeStatus.Forbidden"/>.
    /// </summary>
    Task<ModerationResult> AssignTeamOwnerAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Team moderation is not implemented yet (m3-teams).");
}

/// <summary>
/// M3 (P20 d): who performs a moderation write, as M1's admin audit records it: the acting user and the client address
/// of the request. The address goes to <c>audit_logs.ip_address</c> only (at most 45 characters; a longer or empty one
/// is stored as NULL) and is never logged.
/// </summary>
/// <param name="UserId">The acting user (the session's).</param>
/// <param name="IpAddress">The request's client address after the forwarded headers; null when unknown.</param>
public sealed record ModerationActor(Guid UserId, string? IpAddress)
{
    /// <summary>The longest address <c>audit_logs.ip_address</c> holds.</summary>
    public const int MaxIpAddressLength = 45;

    /// <summary>The address as stored: null when absent, empty or longer than the column.</summary>
    public string? StoredIpAddress => IpAddress is { Length: > 0 and <= MaxIpAddressLength } ip ? ip : null;

    /// <summary>Never the address.</summary>
    public override string ToString() => $"ModerationActor {{ UserId = {UserId} }}";
}

/// <summary>How <see cref="ITeamModeration.ListMembersAsync"/> ended.</summary>
public enum AdminMemberListStatus
{
    /// <summary>The page was read.</summary>
    Ok = 0,

    /// <summary>No such team, or the channel is not a channel of it (<c>404</c>).</summary>
    NotFound = 1,

    /// <summary>The channel is private: its member list is closed to the administrator (K11 a; <c>403</c>).</summary>
    Private = 2,
}

/// <summary>One member in the administrator's member list: exactly one of the two roles is set.</summary>
/// <param name="UserId">The member.</param>
/// <param name="TeamRole">The team role, in a team's list.</param>
/// <param name="ChannelRole">The stored channel role, in a channel's list.</param>
public sealed record AdminMemberRecord(Guid UserId, TeamMemberRole? TeamRole, ConversationRole? ChannelRole);

/// <summary>A page of <see cref="ITeamModeration.ListMembersAsync"/>.</summary>
/// <param name="Status">Ok, NotFound or Private (the page is empty unless Ok).</param>
/// <param name="Members">The members, by the canonical user id string.</param>
/// <param name="NextAfterUserId">Where the next page starts; null on the last page.</param>
public sealed record AdminMemberPage(AdminMemberListStatus Status, IReadOnlyList<AdminMemberRecord> Members, Guid? NextAfterUserId)
{
    /// <summary>A refusal with no members.</summary>
    public static AdminMemberPage Of(AdminMemberListStatus status) => new(status, [], null);
}

/// <summary>M3: outcome of a team or channel operation; the caller maps it onto the protocol's order.</summary>
public enum TeamOutcomeStatus
{
    /// <summary>Done and something changed.</summary>
    Changed = 0,

    /// <summary>Done, nothing changed (no counter moved, no event).</summary>
    NoChange = 1,

    /// <summary>Created now (<c>201</c>).</summary>
    Created = 2,

    /// <summary>The idempotency key already created it (<c>200</c>, no event).</summary>
    Existing = 3,

    /// <summary><c>404</c>: no such team or channel, or the caller is answered as a non-member (also: an unknown target user where the protocol says 404).</summary>
    NotFound = 4,

    /// <summary><c>403</c>: a member without the role, the General channel's protected fields, a channel owner as target, the last owner.</summary>
    Forbidden = 5,

    /// <summary><c>404</c> for a listed user that is unknown, inactive or (channels) not a team member.</summary>
    UnknownUser = 6,

    /// <summary><c>422</c>: the team's channel cap.</summary>
    LimitExceeded = 7,

    /// <summary>The idempotency key exists but the caller is no longer a member of what it created (<c>404</c>).</summary>
    CreatorNotMember = 8,

    /// <summary>Lookup only: nothing exists for the key yet.</summary>
    Absent = 9,

    /// <summary>
    /// M4 (T16): <c>409 conflict</c>: another channel of the team that the caller sees in its channel list has the same
    /// folded title (docs/protocol.md "Kanal adı tekilliği (T16)"). Nothing was written.
    /// </summary>
    Conflict = 10,
}

/// <summary>A team as one member sees it (docs/protocol.md "Takım nesnesi").</summary>
/// <param name="Id">The team.</param>
/// <param name="Name">The name.</param>
/// <param name="Description">The description; null when none.</param>
/// <param name="Role">The caller's team role.</param>
/// <param name="GeneralChannelId">The General channel.</param>
public sealed record TeamRecord(Guid Id, string Name, string? Description, TeamMemberRole Role, Guid GeneralChannelId)
{
    /// <summary>Never the name or the description.</summary>
    public override string ToString() => $"TeamRecord {{ Id = {Id}, Role = {Role} }}";
}

/// <summary>A channel as the protocol's channel object shows it; nothing member-specific.</summary>
/// <param name="Id">The channel (a conversation).</param>
/// <param name="TeamId">Its team.</param>
/// <param name="Title">Null for General.</param>
/// <param name="Topic">Null when none.</param>
/// <param name="Visibility">Public or private.</param>
/// <param name="General">The team's General channel.</param>
/// <param name="Archived">Archived.</param>
/// <param name="OwnerId">The stored owner; null for a memberless channel.</param>
/// <param name="MemberCount"><c>conversations.member_count</c> (P9).</param>
/// <param name="IsMember">Whether the caller is a member (false for an admin listing).</param>
public sealed record ChannelRecord(
    Guid Id,
    Guid TeamId,
    string? Title,
    string? Topic,
    ChannelVisibility Visibility,
    bool General,
    bool Archived,
    Guid? OwnerId,
    int MemberCount,
    bool IsMember)
{
    /// <summary>Never the title or the topic.</summary>
    public override string ToString() => $"ChannelRecord {{ Id = {Id}, TeamId = {TeamId}, Visibility = {Visibility} }}";
}

/// <summary>Where the next channel page starts (the order of <see cref="ITeamStore.ListChannelsAsync"/>).</summary>
/// <param name="General">The last listed channel was General.</param>
/// <param name="FoldedTitle">The last listed channel's folded title.</param>
/// <param name="Id">The last listed channel.</param>
public sealed record ChannelListCursor(bool General, string FoldedTitle, Guid Id);

/// <summary>A page of channels.</summary>
public sealed record ChannelPage(IReadOnlyList<ChannelRecord> Channels, ChannelListCursor? Next);

/// <summary>One team member.</summary>
public sealed record TeamMemberRecord(Guid UserId, TeamMemberRole Role);

/// <summary>A page of team members (ordered by the canonical user id string).</summary>
public sealed record TeamMembersPage(IReadOnlyList<TeamMemberRecord> Members, Guid? NextAfterUserId);

/// <summary>What <see cref="ITeamStore.CreateTeamAsync"/> writes.</summary>
/// <param name="CreatorId">The creator: member and owner of the team and of General.</param>
/// <param name="RequestId">The idempotency key.</param>
/// <param name="Name">1 to 100 code points (checked by the caller).</param>
/// <param name="Description">Null or 1 to 1,000 code points.</param>
public sealed record TeamCreateRequest(Guid CreatorId, Guid RequestId, string Name, string? Description)
{
    /// <summary>Never the name or the description.</summary>
    public override string ToString() => $"TeamCreateRequest {{ RequestId = {RequestId} }}";
}

/// <summary>Result of a team creation or its lookup.</summary>
/// <param name="Status"><see cref="TeamOutcomeStatus.Created"/>, <see cref="TeamOutcomeStatus.Existing"/>, <see cref="TeamOutcomeStatus.CreatorNotMember"/> or (lookup) <see cref="TeamOutcomeStatus.Absent"/>.</param>
/// <param name="Team">The team, for Created and Existing.</param>
/// <param name="General">The creator's sync row of General, for Created and Existing.</param>
public sealed record TeamCreateResult(TeamOutcomeStatus Status, TeamRecord? Team, SyncConversationRecord? General);

/// <summary>What <see cref="ITeamStore.UpdateTeamAsync"/> writes.</summary>
/// <param name="TeamId">The team.</param>
/// <param name="ActorId">The caller.</param>
/// <param name="Name">New name, or null to keep it.</param>
/// <param name="Description">New description, <c>""</c> to clear it, or null to keep it.</param>
/// <param name="RequiredRole">From <c>IAuthz.RequiredTeamRole(TeamAction.Update)</c>.</param>
public sealed record TeamUpdateRequest(Guid TeamId, Guid ActorId, string? Name, string? Description, TeamMemberRole RequiredRole)
{
    /// <summary>Never the name or the description.</summary>
    public override string ToString() => $"TeamUpdateRequest {{ TeamId = {TeamId} }}";
}

/// <summary>Result of a team update.</summary>
/// <param name="Status">Changed, NoChange, NotFound, Forbidden.</param>
/// <param name="Team">The team after the request (Changed, NoChange).</param>
/// <param name="GeneralMembersRev">The General channel's <c>members_rev</c> for the <see cref="TeamUpdatedEvent"/> (Changed).</param>
public sealed record TeamWriteResult(TeamOutcomeStatus Status, TeamRecord? Team, long GeneralMembersRev);

/// <summary>One conversation membership change a team or channel operation made (each becomes a <c>MembershipChanged</c>).</summary>
/// <param name="ConversationId">The channel.</param>
/// <param name="MembersRev">Its version after the change.</param>
/// <param name="AddedUserIds">Users that joined it.</param>
/// <param name="RemovedUserIds">Users that left it.</param>
/// <param name="NewOwnerId">Set when the channel's ownership passed.</param>
public sealed record ChannelMembershipChange(
    Guid ConversationId,
    long MembersRev,
    IReadOnlyList<Guid> AddedUserIds,
    IReadOnlyList<Guid> RemovedUserIds,
    Guid? NewOwnerId = null);

/// <summary>Result of a team membership or role change.</summary>
/// <param name="Status">Changed, NoChange, NotFound, Forbidden, UnknownUser.</param>
/// <param name="AddedUserIds">Users that became team members.</param>
/// <param name="ChannelChanges">Every channel membership change it made (General on add; every channel on removal).</param>
/// <param name="RoleChangedUserIds">Users whose team role changed (a set role, an inherited ownership).</param>
public sealed record TeamMemberChangeResult(
    TeamOutcomeStatus Status,
    IReadOnlyList<Guid> AddedUserIds,
    IReadOnlyList<ChannelMembershipChange> ChannelChanges,
    IReadOnlyList<Guid> RoleChangedUserIds);

/// <summary>What <see cref="ITeamStore.CreateChannelAsync"/> writes.</summary>
/// <param name="TeamId">The team.</param>
/// <param name="CreatorId">The creator (a team member), the channel's owner.</param>
/// <param name="RequestId">The idempotency key.</param>
/// <param name="Title">Within <c>ChatOptions.MaxGroupTitleLength</c> code points.</param>
/// <param name="Visibility">Chosen at creation; never changes in v1.</param>
/// <param name="Topic">Null or within 1,000 code points.</param>
/// <param name="MaxChannelsPerTeam"><c>Yanki:Teams:MaxChannelsPerTeam</c> (archived ones and General included).</param>
public sealed record ChannelCreateRequest(Guid TeamId, Guid CreatorId, Guid RequestId, string Title, ChannelVisibility Visibility, string? Topic, int MaxChannelsPerTeam)
{
    /// <summary>Never the title or the topic.</summary>
    public override string ToString() => $"ChannelCreateRequest {{ TeamId = {TeamId}, RequestId = {RequestId} }}";
}

/// <summary>Result of a channel creation or its lookup.</summary>
/// <param name="Status">Created, Existing, CreatorNotMember, NotFound (not a team member), LimitExceeded, or (lookup) Absent.</param>
/// <param name="Conversation">The creator's sync row, for Created and Existing.</param>
public sealed record ChannelCreateResult(TeamOutcomeStatus Status, SyncConversationRecord? Conversation);

/// <summary>Result of a channel membership or role change.</summary>
/// <param name="Status">Changed, NoChange, NotFound, Forbidden, UnknownUser.</param>
/// <param name="MembersRev">The version after the request (unchanged on NoChange).</param>
/// <param name="AddedUserIds">Users that became members.</param>
/// <param name="RemovedUserIds">Users that stopped being members.</param>
/// <param name="Conversation">Join: the caller's sync row.</param>
/// <param name="NewOwnerId">Set when ownership passed (leave).</param>
public sealed record ChannelMemberChangeResult(
    TeamOutcomeStatus Status,
    long MembersRev,
    IReadOnlyList<Guid> AddedUserIds,
    IReadOnlyList<Guid> RemovedUserIds,
    SyncConversationRecord? Conversation = null,
    Guid? NewOwnerId = null);

/// <summary>What <see cref="ITeamStore.UpdateChannelAsync"/> writes.</summary>
/// <param name="ChannelId">The channel.</param>
/// <param name="ActorId">The caller.</param>
/// <param name="Title">New title, or null to keep it (General: forbidden).</param>
/// <param name="Topic">New topic, <c>""</c> to clear it, or null to keep it.</param>
/// <param name="Archived">New archive state, or null to keep it (General: forbidden).</param>
/// <param name="Required">From <c>IAuthz.RequiredRoles(ConversationAction.UpdateChannel)</c>.</param>
public sealed record ChannelUpdateRequest(Guid ChannelId, Guid ActorId, string? Title, string? Topic, bool? Archived, ConversationRoleRequirement Required)
{
    /// <summary>Never the title or the topic.</summary>
    public override string ToString() => $"ChannelUpdateRequest {{ ChannelId = {ChannelId}, Archived = {Archived} }}";
}

/// <summary>Result of a channel update.</summary>
/// <param name="Status">Changed, NoChange, NotFound, Forbidden.</param>
/// <param name="Channel">The channel after the request (Changed, NoChange).</param>
/// <param name="MembersRev">For the <see cref="ConversationUpdatedEvent"/> (Changed).</param>
public sealed record ChannelWriteResult(TeamOutcomeStatus Status, ChannelRecord? Channel, long MembersRev);

/// <summary>Result of a settings change.</summary>
/// <param name="Status">Changed, NoChange, NotFound.</param>
/// <param name="Conversation">The caller's sync row after the request.</param>
public sealed record SettingsWriteResult(TeamOutcomeStatus Status, SyncConversationRecord? Conversation);

/// <summary>A team as the admin panel lists it.</summary>
/// <param name="Id">The team.</param>
/// <param name="Name">The name.</param>
/// <param name="OwnerCount">Owners; 0 marks an ownerless team.</param>
/// <param name="MemberCount">Members.</param>
/// <param name="GeneralChannelId">The General channel.</param>
public sealed record AdminTeamRecord(Guid Id, string Name, int OwnerCount, int MemberCount, Guid GeneralChannelId)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"AdminTeamRecord {{ Id = {Id}, Owners = {OwnerCount} }}";
}

/// <summary>Where the next admin team page starts (folded name, then id).</summary>
public sealed record AdminTeamCursor(string FoldedName, Guid Id);

/// <summary>A page of teams for the admin panel.</summary>
public sealed record AdminTeamPage(IReadOnlyList<AdminTeamRecord> Teams, AdminTeamCursor? Next);

/// <summary>Result of an admin moderation write.</summary>
/// <param name="Status">Changed, NoChange, NotFound, Forbidden (General, last owner).</param>
public sealed record ModerationResult(TeamOutcomeStatus Status);
