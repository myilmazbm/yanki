using Yanki.Core.Data;
using Yanki.Core.Domain;

namespace Yanki.Core.Teams;

/// <summary>
/// The lock-free reads the team use cases make before a write to answer in the protocol's order (docs/protocol.md
/// "HTTP API (M3)", the table: membership, format, role, length and the bucket come before the write). Implemented by
/// m3-teams' SQL in <c>Yanki.Data/Teams</c> next to <see cref="ITeamStore"/>; a seam inside the package (Core/Teams to
/// Data/Teams), not shared with other packages. The write that follows decides again under its locks, with the rule as
/// a parameter (T5); a read answer is only the order of the protocol for a request that does not race another.
/// Singleton, thread-safe; transient failures throw <see cref="DataUnavailableException"/>.
/// </summary>
public interface ITeamAccessReader
{
    /// <summary>
    /// The caller's and (optionally) a target's team role, and the team's owner count; null when no such team. One
    /// statement, no lock.
    /// </summary>
    Task<TeamAccess?> ReadTeamAccessAsync(Guid teamId, Guid userId, Guid? targetUserId, CancellationToken cancellationToken);

    /// <summary>
    /// A channel of a team as the caller and (optionally) a target relate to it; null when <paramref name="channelId"/>
    /// is not a channel of a team (no such conversation, a DM, a group, a team-less channel). One statement, no lock.
    /// </summary>
    Task<ChannelAccess?> ReadChannelAccessAsync(Guid channelId, Guid userId, Guid? targetUserId, CancellationToken cancellationToken);
}

/// <summary>A team as one caller and one target relate to it.</summary>
/// <param name="TeamId">The team.</param>
/// <param name="GeneralChannelId">Its General channel (the routing conversation of <c>TeamUpdated</c>).</param>
/// <param name="Role">The caller's team role; null when not a member.</param>
/// <param name="TargetRole">The target's team role; null when not a member or no target was asked.</param>
/// <param name="OwnerCount">How many owners the team has.</param>
public sealed record TeamAccess(Guid TeamId, Guid GeneralChannelId, TeamMemberRole? Role, TeamMemberRole? TargetRole, int OwnerCount);

/// <summary>A team channel as one caller and one target relate to it (nothing of its content).</summary>
/// <param name="ChannelId">The channel.</param>
/// <param name="TeamId">Its team.</param>
/// <param name="General">The team's General channel.</param>
/// <param name="Visibility">Public or private.</param>
/// <param name="Archived">Archived.</param>
/// <param name="TeamRole">The caller's team role; null when not a team member.</param>
/// <param name="Role">The caller's stored channel role; null when not a channel member.</param>
/// <param name="TargetRole">The target's stored channel role; null when not a channel member or no target was asked.</param>
public sealed record ChannelAccess(
    Guid ChannelId,
    Guid TeamId,
    bool General,
    ChannelVisibility Visibility,
    bool Archived,
    TeamMemberRole? TeamRole,
    ConversationRole? Role,
    ConversationRole? TargetRole)
{
    /// <summary>The caller owns the channel's team.</summary>
    public bool IsTeamOwner => TeamRole == TeamMemberRole.Owner;
}

/// <summary>
/// The SQL of the organisation administrator's moderation (<see cref="ITeamModeration"/>, K10, K11 (a), P20). Implemented
/// next to <see cref="ITeamStore"/> in <c>Yanki.Data/Teams</c>; called only by <see cref="TeamModeration"/>, which
/// publishes the hints. Every write runs in the lock order of <see cref="ITeamStore"/> and writes its <c>audit_logs</c>
/// row in its own transaction, only when it changed something. A seam inside the package.
/// </summary>
public interface ITeamModerationStore
{
    /// <summary>Every team, by folded name then id, paged.</summary>
    Task<AdminTeamPage> ListTeamsAsync(AdminTeamCursor? after, int limit, CancellationToken cancellationToken);

    /// <summary>Every channel of a team (private ones too, without their topic: P20 e); null when no such team.</summary>
    Task<ChannelPage?> ListChannelsAsync(Guid teamId, ChannelListCursor? after, int limit, CancellationToken cancellationToken);

    /// <summary>A page of a team's members or of one public channel's (P20 b; a private channel: nothing read).</summary>
    Task<AdminMemberPage> ListMembersAsync(Guid teamId, Guid? channelId, Guid? afterUserId, int limit, CancellationToken cancellationToken);

    /// <summary>Archives or unarchives a team channel (not General).</summary>
    Task<ModerationChange> SetChannelArchivedAsync(ModerationActor actor, Guid channelId, bool archived, CancellationToken cancellationToken);

    /// <summary>Removes a member from a team channel (not General); ownership passes when the stored owner goes.</summary>
    Task<ModerationChange> RemoveChannelMemberAsync(ModerationActor actor, Guid channelId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Removes a member from a team and every channel of it; ownerships pass as on leaving.</summary>
    Task<ModerationChange> RemoveTeamMemberAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Makes an active user the owner of a team that has none (P20 c), a member of it and of General first when not one.</summary>
    Task<ModerationChange> AssignTeamOwnerAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>What a moderation write did, for the hints.</summary>
/// <param name="Status">Changed, NoChange, NotFound (no such team or channel, unknown or inactive user), Forbidden (General; a team that has an owner).</param>
/// <param name="TeamId">The team (Changed).</param>
/// <param name="GeneralChannelId">Its General channel (Changed).</param>
/// <param name="ConversationMembersRev">An archive change: the channel's <c>members_rev</c> read with the write.</param>
/// <param name="ChannelChanges">Every channel membership change made.</param>
/// <param name="TeamHintUserIds">Users whose own team membership or role changed (<c>TeamUpdated</c> to them).</param>
public sealed record ModerationChange(
    TeamOutcomeStatus Status,
    Guid TeamId,
    Guid GeneralChannelId,
    long ConversationMembersRev,
    IReadOnlyList<ChannelMembershipChange> ChannelChanges,
    IReadOnlyList<Guid> TeamHintUserIds)
{
    /// <summary>A refusal or a no-op with nothing to announce.</summary>
    public static ModerationChange Of(TeamOutcomeStatus status) => new(status, Guid.Empty, Guid.Empty, 0, [], []);
}
