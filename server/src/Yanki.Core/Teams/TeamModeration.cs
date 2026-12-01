using Yanki.Core.Conversations;
using Yanki.Core.Data;

namespace Yanki.Core.Teams;

/// <summary>
/// The organisation administrator's moderation of teams and channels (<see cref="ITeamModeration"/>; K10, K11 (a), P20):
/// what the admin endpoints call (m3-admin-api authorizes <c>AuthzAction.TeamsModerate</c> first). The SQL
/// (<see cref="ITeamModerationStore"/>) takes the locks in the order of <see cref="ITeamStore"/> and writes the audit row,
/// with the actor's id and client address (P20 d), in the write's transaction; this class publishes the same hints the
/// member-facing writes publish, the heir's included (P20 as). The administrator sees names, owners, member counts and
/// archive states, never content: no message, no member list of a private channel and no topic of a private channel
/// (P20 b, e). Singleton, thread-safe.
/// </summary>
public sealed class TeamModeration(ITeamModerationStore store, IConversationMembership memberships, IChatEventSink events) : ITeamModeration
{
    /// <inheritdoc />
    public Task<AdminTeamPage> ListTeamsAsync(AdminTeamCursor? after, int limit, CancellationToken cancellationToken) =>
        store.ListTeamsAsync(after, limit, cancellationToken);

    /// <inheritdoc />
    public Task<ChannelPage?> ListChannelsAsync(Guid teamId, ChannelListCursor? after, int limit, CancellationToken cancellationToken) =>
        store.ListChannelsAsync(teamId, after, limit, cancellationToken);

    /// <inheritdoc />
    public Task<AdminMemberPage> ListMembersAsync(Guid teamId, Guid? channelId, Guid? afterUserId, int limit, CancellationToken cancellationToken) =>
        store.ListMembersAsync(teamId, channelId, afterUserId, limit, cancellationToken);

    /// <inheritdoc />
    public async Task<ModerationResult> SetChannelArchivedAsync(ModerationActor actor, Guid channelId, bool archived, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ModerationChange change = await store.SetChannelArchivedAsync(actor, channelId, archived, cancellationToken);
        if (change.Status == TeamOutcomeStatus.Changed)
        {
            await events.PublishAsync(new ConversationUpdatedEvent(channelId, ConversationUpdateScope.Members, change.ConversationMembersRev, null), CancellationToken.None);
        }

        return new ModerationResult(change.Status);
    }

    /// <inheritdoc />
    public async Task<ModerationResult> RemoveChannelMemberAsync(ModerationActor actor, Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return await AnnounceAsync(await store.RemoveChannelMemberAsync(actor, channelId, userId, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<ModerationResult> RemoveTeamMemberAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return await AnnounceAsync(await store.RemoveTeamMemberAsync(actor, teamId, userId, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<ModerationResult> AssignTeamOwnerAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return await AnnounceAsync(await store.AssignTeamOwnerAsync(actor, teamId, userId, cancellationToken));
    }

    private async Task<ModerationResult> AnnounceAsync(ModerationChange change)
    {
        if (change.Status == TeamOutcomeStatus.Changed)
        {
            foreach (ChannelMembershipChange channel in change.ChannelChanges)
            {
                await TeamCommands.AnnounceMembershipAsync(memberships, events, channel);
            }

            if (change.TeamHintUserIds.Count > 0)
            {
                await events.PublishAsync(new TeamUpdatedEvent(change.GeneralChannelId, change.TeamId, TeamUpdateScope.Users, 0, change.TeamHintUserIds), CancellationToken.None);
            }
        }

        return new ModerationResult(change.Status);
    }
}
