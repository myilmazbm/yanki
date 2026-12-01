using Yanki.Core.Conversations;
using Yanki.Core.Data;

namespace Yanki.Core.Teams;

/// <summary>
/// The organisation administrator's moderation of teams and channels (<see cref="ITeamModeration"/>; K10, K11 (a), P20):
/// what the admin endpoints call (m3-admin-api authorizes <c>AuthzAction.TeamsModerate</c> first). The SQL
/// (<see cref="ITeamModerationStore"/>) takes the locks in the order of <see cref="ITeamStore"/> and writes the audit row
/// in the write's transaction; this class publishes the same hints the member-facing writes publish. The administrator
/// sees names, owners, member counts and archive states, never content: no message, no member list and no topic of a
/// private channel (P20 b, e). Singleton, thread-safe.
/// </summary>
/// <remarks>
/// The audit rows carry the actor's id; the client address enters when the moderation seams receive the addressed actor
/// record (P20 d, <c>m3-admin-followups</c>): the store's audit insert has the column ready and writes NULL today.
/// </remarks>
public sealed class TeamModeration(ITeamModerationStore store, IConversationMembership memberships, IChatEventSink events) : ITeamModeration
{
    /// <inheritdoc />
    public Task<AdminTeamPage> ListTeamsAsync(AdminTeamCursor? after, int limit, CancellationToken cancellationToken) =>
        store.ListTeamsAsync(after, limit, cancellationToken);

    /// <inheritdoc />
    public Task<ChannelPage?> ListChannelsAsync(Guid teamId, ChannelListCursor? after, int limit, CancellationToken cancellationToken) =>
        store.ListChannelsAsync(teamId, after, limit, cancellationToken);

    /// <inheritdoc />
    public async Task<ModerationResult> SetChannelArchivedAsync(Guid actorId, Guid channelId, bool archived, CancellationToken cancellationToken)
    {
        ModerationChange change = await store.SetChannelArchivedAsync(actorId, channelId, archived, cancellationToken);
        if (change.Status == TeamOutcomeStatus.Changed)
        {
            await events.PublishAsync(new ConversationUpdatedEvent(channelId, ConversationUpdateScope.Members, change.ConversationMembersRev, null), CancellationToken.None);
        }

        return new ModerationResult(change.Status);
    }

    /// <inheritdoc />
    public async Task<ModerationResult> RemoveChannelMemberAsync(Guid actorId, Guid channelId, Guid userId, CancellationToken cancellationToken) =>
        await AnnounceAsync(await store.RemoveChannelMemberAsync(actorId, channelId, userId, cancellationToken));

    /// <inheritdoc />
    public async Task<ModerationResult> RemoveTeamMemberAsync(Guid actorId, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        await AnnounceAsync(await store.RemoveTeamMemberAsync(actorId, teamId, userId, cancellationToken));

    /// <inheritdoc />
    public async Task<ModerationResult> AssignTeamOwnerAsync(Guid actorId, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        await AnnounceAsync(await store.AssignTeamOwnerAsync(actorId, teamId, userId, cancellationToken));

    private async Task<ModerationResult> AnnounceAsync(ModerationChange change)
    {
        if (change.Status == TeamOutcomeStatus.Changed)
        {
            foreach (ChannelMembershipChange channel in change.ChannelChanges)
            {
                memberships.Invalidate(channel.ConversationId, channel.MembersRev);
                await events.PublishAsync(new MembershipChangedEvent(channel.ConversationId, channel.MembersRev, channel.AddedUserIds, channel.RemovedUserIds), CancellationToken.None);
            }

            if (change.TeamHintUserIds.Count > 0)
            {
                await events.PublishAsync(new TeamUpdatedEvent(change.GeneralChannelId, change.TeamId, TeamUpdateScope.Users, 0, change.TeamHintUserIds), CancellationToken.None);
            }
        }

        return new ModerationResult(change.Status);
    }
}
