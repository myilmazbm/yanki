using System.Text;
using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;

namespace Yanki.Core.Teams;

/// <summary>
/// The team and channel use cases behind <c>/api/v1/teams/**</c>, <c>/api/v1/channels/**</c> and
/// <c>PUT /api/v1/conversations/{id}/settings</c> (docs/protocol.md "Takımlar ve kanallar", "HTTP API (M3)", the table;
/// T5, T6, K4, P3–P6, P13, P15). Each method runs the protocol's checks in the table's order and stops at the first that
/// fails; the HTTP layer only parses and maps the outcome. Singleton, thread-safe; transient backend failures surface as
/// <see cref="DataUnavailableException"/>.
/// </summary>
/// <remarks>
/// <para><b>Order and authority.</b> The steps before the bucket (membership, format, role, target, length) are answered
/// from one lock-free read (<see cref="ITeamAccessReader"/>), so that a request the protocol refuses before the bucket
/// spends nothing; the write then decides again under its locks with the rule passed in (T5), and when it finds a refusal
/// the protocol orders before the bucket (another write raced this one) the token goes back. The role comparison is
/// <see cref="ConversationRoleRequirement.Permits"/> on the entry of <see cref="IAuthz.RequiredRoles"/> and
/// <see cref="IAuthz.RequiredTeamRole"/>; nothing here restates the table.</para>
/// <para><b>Hints</b> (docs/protocol.md "İpuçları (M3)", P5) are published after the commit with
/// <see cref="CancellationToken.None"/>, and the node's member cache is told every new <c>members_rev</c> at once:
/// <c>TeamUpdated</c> for the team itself (routed through General's members) and to the users whose own team membership
/// or role changed; <c>MembershipChanged</c> per channel whose member set changed (creation included); a channel's own
/// change (title, topic, archive) as <c>ConversationUpdated</c> to its members only; settings, and a
/// channel role that changed, to the member concerned only. A change
/// to the channel list is never sent to the team. The per-team coalescing window is the delivery side's.</para>
/// </remarks>
public sealed class TeamCommands
{
    /// <summary>The team role no member holds, passed to SQL when the table lets nobody (default deny).</summary>
    public const TeamMemberRole NobodyRole = (TeamMemberRole)byte.MaxValue;

    private readonly ITeamStore _store;
    private readonly ITeamAccessReader _access;
    private readonly IConversationReader _reader;
    private readonly IConversationMembership _memberships;
    private readonly IChatEventSink _events;
    private readonly IAuthz _authz;
    private readonly ChatBudgets _budgets;
    private readonly TeamManagementBudget _management;
    private readonly TeamsOptions _options;
    private readonly ChatOptions _chatOptions;

    public TeamCommands(
        ITeamStore store,
        ITeamAccessReader access,
        IConversationReader reader,
        IConversationMembership memberships,
        IChatEventSink events,
        IAuthz authz,
        ChatBudgets budgets,
        TeamManagementBudget management,
        IOptions<TeamsOptions> options,
        IOptions<ChatOptions> chatOptions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(chatOptions);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _memberships = memberships ?? throw new ArgumentNullException(nameof(memberships));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _authz = authz ?? throw new ArgumentNullException(nameof(authz));
        _budgets = budgets ?? throw new ArgumentNullException(nameof(budgets));
        _management = management ?? throw new ArgumentNullException(nameof(management));
        _options = options.Value;
        _chatOptions = chatOptions.Value;
    }

    /// <summary><c>GET /api/v1/teams</c>.</summary>
    public Task<IReadOnlyList<TeamRecord>> ListTeamsAsync(Guid userId, CancellationToken cancellationToken) =>
        _store.ListTeamsAsync(userId, cancellationToken);

    /// <summary><c>GET /api/v1/teams/{teamId}</c>: not a member (or no such team) → NotFound.</summary>
    public async Task<TeamOutcome<TeamRecord>> GetTeamAsync(Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        await _store.GetTeamAsync(teamId, userId, cancellationToken) is { } team
            ? TeamOutcome<TeamRecord>.Ok(team)
            : TeamOutcome<TeamRecord>.Fail(ConversationOutcomeStatus.NotFound);

    /// <summary>
    /// <c>POST /api/v1/teams</c>: format → BadRequest; the key exists → Existing (NotFound when the creator left the team);
    /// name over 100 or description over 1,000 code points → LimitExceeded; restricted to administrators → Forbidden;
    /// creation bucket → RateLimited; create → Created.
    /// </summary>
    public async Task<TeamOutcome<TeamCreateResult>> CreateTeamAsync(SessionPrincipal principal, CreateTeamInput? input, bool tooLarge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (BodyRefusal<TeamCreateResult>(input, tooLarge) is { } refused)
        {
            return refused;
        }

        Guid userId = principal.UserId;
        TeamCreateResult found = await _store.FindTeamCreationAsync(userId, input!.RequestId, cancellationToken);
        switch (found.Status)
        {
            case TeamOutcomeStatus.Existing:
                return new TeamOutcome<TeamCreateResult>(ConversationOutcomeStatus.Existing, found);
            case TeamOutcomeStatus.CreatorNotMember:
                return TeamOutcome<TeamCreateResult>.Fail(ConversationOutcomeStatus.NotFound);
        }

        string? description = string.IsNullOrEmpty(input.Description) ? null : input.Description;
        if (CodePoints(input.Name) > TeamsOptions.MaxNameLength || !FitsText(description))
        {
            return TeamOutcome<TeamCreateResult>.Fail(ConversationOutcomeStatus.LimitExceeded);
        }

        if (_options.CreateRestrictedToAdmins && !await _authz.IsAllowedAsync(principal, AuthzAction.TeamsCreateWhenRestricted, cancellationToken))
        {
            return TeamOutcome<TeamCreateResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (!_budgets.TryTakeCreate(userId, out TimeSpan retryAfter))
        {
            return TeamOutcome<TeamCreateResult>.Limited(retryAfter);
        }

        TeamCreateResult result = await _store.CreateTeamAsync(new TeamCreateRequest(userId, input.RequestId, input.Name, description), cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Created:
                TeamRecord team = Required(result.Team);
                SyncConversationRecord general = Required(result.General);
                _memberships.Invalidate(general.Id, general.MembersRev);
                await _events.PublishAsync(new ConversationCreatedEvent(general.Id, ConversationType.Channel, general.MembersRev, [userId]), CancellationToken.None);
                await _events.PublishAsync(new TeamUpdatedEvent(general.Id, team.Id, TeamUpdateScope.Users, 0, [userId]), CancellationToken.None);
                return new TeamOutcome<TeamCreateResult>(ConversationOutcomeStatus.Created, result);

            case TeamOutcomeStatus.Existing:
                // A concurrent request with the same key created it: the repeat spends nothing.
                _budgets.RefundCreate(userId);
                return new TeamOutcome<TeamCreateResult>(ConversationOutcomeStatus.Existing, result);

            case TeamOutcomeStatus.CreatorNotMember:
                _budgets.RefundCreate(userId);
                return TeamOutcome<TeamCreateResult>.Fail(ConversationOutcomeStatus.NotFound);

            default:
                throw Unexpected("team creation", result.Status);
        }
    }

    /// <summary>
    /// <c>PATCH /api/v1/teams/{teamId}</c>: not a member → NotFound; format → BadRequest; not owner → Forbidden; length →
    /// LimitExceeded; management bucket → RateLimited; write (<c>TeamUpdated</c> to the team when something changed).
    /// </summary>
    public async Task<TeamOutcome<TeamRecord>> UpdateTeamAsync(Guid teamId, Guid actorId, TeamPatch? patch, bool tooLarge, CancellationToken cancellationToken)
    {
        TeamAccess? access = await _access.ReadTeamAccessAsync(teamId, actorId, null, cancellationToken);
        if (access?.Role is not { } role)
        {
            return TeamOutcome<TeamRecord>.Fail(ConversationOutcomeStatus.NotFound);
        }

        if (BodyRefusal<TeamRecord>(patch, tooLarge) is { } refused)
        {
            return refused;
        }

        TeamMemberRole required = RequiredTeamRole(TeamAction.Update);
        if (role < required)
        {
            return TeamOutcome<TeamRecord>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if ((patch!.Name is { } name && CodePoints(name) > TeamsOptions.MaxNameLength) || !FitsText(patch.Description))
        {
            return TeamOutcome<TeamRecord>.Fail(ConversationOutcomeStatus.LimitExceeded);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<TeamRecord>.Limited(retryAfter);
        }

        TeamWriteResult result = await _store.UpdateTeamAsync(new TeamUpdateRequest(teamId, actorId, patch.Name, patch.Description, required), cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                TeamRecord team = Required(result.Team);
                await _events.PublishAsync(new TeamUpdatedEvent(team.GeneralChannelId, team.Id, TeamUpdateScope.Team, result.GeneralMembersRev, []), CancellationToken.None);
                return TeamOutcome<TeamRecord>.Ok(team);

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<TeamRecord>.Ok(Required(result.Team));

            default:
                return RefundedFailure<TeamRecord>(actorId, result.Status);
        }
    }

    /// <summary><c>GET /api/v1/teams/{teamId}/members</c>: not a member → NotFound; malformed query → BadRequest; page.</summary>
    public async Task<TeamOutcome<TeamMembersPage>> ListTeamMembersAsync(Guid teamId, Guid userId, bool queryValid, int limit, Guid? after, CancellationToken cancellationToken)
    {
        if (!queryValid)
        {
            return await IsTeamMemberAsync(teamId, userId, cancellationToken)
                ? TeamOutcome<TeamMembersPage>.Fail(ConversationOutcomeStatus.BadRequest)
                : TeamOutcome<TeamMembersPage>.Fail(ConversationOutcomeStatus.NotFound);
        }

        return await _store.ListTeamMembersAsync(teamId, userId, after, limit, cancellationToken) is { } page
            ? TeamOutcome<TeamMembersPage>.Ok(page)
            : TeamOutcome<TeamMembersPage>.Fail(ConversationOutcomeStatus.NotFound);
    }

    /// <summary>
    /// <c>POST /api/v1/teams/{teamId}/members</c>: not a member → NotFound; format → BadRequest; not owner → Forbidden;
    /// more than 250 distinct ids → LimitExceeded; management bucket → RateLimited; an unknown or inactive user →
    /// NotFound (nobody added); add (each added user joins General: <c>MembershipChanged</c>; <c>TeamUpdated</c> to them).
    /// </summary>
    public async Task<TeamOutcome<IReadOnlyList<Guid>>> AddTeamMembersAsync(Guid teamId, Guid actorId, IReadOnlyCollection<Guid>? userIds, bool tooLarge, CancellationToken cancellationToken)
    {
        TeamAccess? access = await _access.ReadTeamAccessAsync(teamId, actorId, null, cancellationToken);
        if (access?.Role is not { } role)
        {
            return TeamOutcome<IReadOnlyList<Guid>>.Fail(ConversationOutcomeStatus.NotFound);
        }

        if (BodyRefusal<IReadOnlyList<Guid>>(userIds, tooLarge) is { } refused)
        {
            return refused;
        }

        TeamMemberRole required = RequiredTeamRole(TeamAction.AddMembers);
        if (role < required)
        {
            return TeamOutcome<IReadOnlyList<Guid>>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        List<Guid> distinct = Distinct(userIds!);
        if (distinct.Count > TeamsOptions.MaxMembersPerRequest)
        {
            return TeamOutcome<IReadOnlyList<Guid>>.Fail(ConversationOutcomeStatus.LimitExceeded);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<IReadOnlyList<Guid>>.Limited(retryAfter);
        }

        TeamMemberChangeResult result = await _store.AddTeamMembersAsync(teamId, actorId, distinct, required, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceAsync(result.ChannelChanges);
                await AnnounceTeamUsersAsync(access, result.AddedUserIds);
                return TeamOutcome<IReadOnlyList<Guid>>.Ok(result.AddedUserIds);

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<IReadOnlyList<Guid>>.Ok([]);

            case TeamOutcomeStatus.UnknownUser:
                return TeamOutcome<IReadOnlyList<Guid>>.Fail(ConversationOutcomeStatus.NotFound);

            default:
                return RefundedFailure<IReadOnlyList<Guid>>(actorId, result.Status);
        }
    }

    /// <summary>
    /// <c>DELETE /api/v1/teams/{teamId}/members/{userId}</c>: not a member → NotFound; another target without being owner
    /// → Forbidden; management bucket → RateLimited; target not a member → Ok without change; remove or leave (every
    /// channel membership in the lock order, <c>MembershipChanged</c> each; <c>TeamUpdated</c> to the one who went and to
    /// an heir of the ownership).
    /// </summary>
    public async Task<TeamOutcome<TeamMemberChangeResult>> RemoveTeamMemberAsync(Guid teamId, Guid actorId, Guid targetUserId, CancellationToken cancellationToken)
    {
        TeamAccess? access = await _access.ReadTeamAccessAsync(teamId, actorId, null, cancellationToken);
        if (access?.Role is not { } role)
        {
            return TeamOutcome<TeamMemberChangeResult>.Fail(ConversationOutcomeStatus.NotFound);
        }

        TeamMemberRole required = RequiredTeamRole(TeamAction.RemoveOthers);
        if (targetUserId != actorId && role < required)
        {
            return TeamOutcome<TeamMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<TeamMemberChangeResult>.Limited(retryAfter);
        }

        TeamMemberChangeResult result = await _store.RemoveTeamMemberAsync(teamId, actorId, targetUserId, required, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceAsync(result.ChannelChanges);
                await AnnounceTeamUsersAsync(access, [targetUserId, .. result.RoleChangedUserIds]);
                return TeamOutcome<TeamMemberChangeResult>.Ok(result);

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<TeamMemberChangeResult>.Ok(result);

            default:
                return RefundedFailure<TeamMemberChangeResult>(actorId, result.Status);
        }
    }

    /// <summary>
    /// <c>PUT /api/v1/teams/{teamId}/members/{userId}/role</c>: not a member → NotFound; format → BadRequest; not owner →
    /// Forbidden; target not a member → NotFound; the last owner made a member → Forbidden; management bucket →
    /// RateLimited; write (<c>TeamUpdated</c> to the target when its role changed).
    /// </summary>
    public async Task<TeamOutcome<TeamMemberChangeResult>> SetTeamRoleAsync(Guid teamId, Guid actorId, Guid targetUserId, TeamMemberRole? newRole, bool tooLarge, CancellationToken cancellationToken)
    {
        TeamAccess? access = await _access.ReadTeamAccessAsync(teamId, actorId, targetUserId, cancellationToken);
        if (access?.Role is not { } role)
        {
            return TeamOutcome<TeamMemberChangeResult>.Fail(ConversationOutcomeStatus.NotFound);
        }

        if (BodyRefusal<TeamMemberChangeResult>(newRole, tooLarge) is { } refused)
        {
            return refused;
        }

        TeamMemberRole required = RequiredTeamRole(TeamAction.SetRole);
        if (role < required)
        {
            return TeamOutcome<TeamMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (access.TargetRole is not { } targetRole)
        {
            return TeamOutcome<TeamMemberChangeResult>.Fail(ConversationOutcomeStatus.NotFound);
        }

        if (targetRole == TeamMemberRole.Owner && newRole == TeamMemberRole.Member && access.OwnerCount <= 1)
        {
            return TeamOutcome<TeamMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<TeamMemberChangeResult>.Limited(retryAfter);
        }

        TeamMemberChangeResult result = await _store.SetTeamRoleAsync(teamId, actorId, targetUserId, newRole!.Value, required, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceTeamUsersAsync(access, result.RoleChangedUserIds);
                return TeamOutcome<TeamMemberChangeResult>.Ok(result);

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<TeamMemberChangeResult>.Ok(result);

            default:
                return RefundedFailure<TeamMemberChangeResult>(actorId, result.Status);
        }
    }

    /// <summary><c>GET /api/v1/teams/{teamId}/channels</c>: not a member → NotFound; malformed query → BadRequest; page.</summary>
    public async Task<TeamOutcome<ChannelPage>> ListChannelsAsync(Guid teamId, Guid userId, bool queryValid, int limit, ChannelListCursor? after, CancellationToken cancellationToken)
    {
        if (!queryValid)
        {
            return await IsTeamMemberAsync(teamId, userId, cancellationToken)
                ? TeamOutcome<ChannelPage>.Fail(ConversationOutcomeStatus.BadRequest)
                : TeamOutcome<ChannelPage>.Fail(ConversationOutcomeStatus.NotFound);
        }

        return await _store.ListChannelsAsync(teamId, userId, after, limit, cancellationToken) is { } page
            ? TeamOutcome<ChannelPage>.Ok(page)
            : TeamOutcome<ChannelPage>.Fail(ConversationOutcomeStatus.NotFound);
    }

    /// <summary>
    /// <c>POST /api/v1/teams/{teamId}/channels</c>: not a member → NotFound; format → BadRequest; the key exists →
    /// Existing (NotFound when the creator left the channel); title or topic too long → LimitExceeded; creation bucket →
    /// RateLimited; the team's channel cap → LimitExceeded; M4 (T16): the folded title of a channel the creator sees →
    /// Conflict; create (<c>MembershipChanged{membersRev: 1}</c> to the creator).
    /// </summary>
    public async Task<TeamOutcome<SyncConversationRecord>> CreateChannelAsync(Guid teamId, Guid creatorId, CreateChannelInput? input, bool tooLarge, CancellationToken cancellationToken)
    {
        TeamAccess? access = await _access.ReadTeamAccessAsync(teamId, creatorId, null, cancellationToken);
        if (access?.Role is not { } role || role < RequiredTeamRole(TeamAction.Member))
        {
            return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.NotFound);
        }

        if (BodyRefusal<SyncConversationRecord>(input, tooLarge) is { } refused)
        {
            return refused;
        }

        ChannelCreateResult found = await _store.FindChannelCreationAsync(teamId, creatorId, input!.RequestId, cancellationToken);
        switch (found.Status)
        {
            case TeamOutcomeStatus.Existing:
                return new TeamOutcome<SyncConversationRecord>(ConversationOutcomeStatus.Existing, Required(found.Conversation));
            case TeamOutcomeStatus.CreatorNotMember:
                return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.NotFound);
        }

        string? topic = string.IsNullOrEmpty(input.Topic) ? null : input.Topic;
        if (CodePoints(input.Title) > _chatOptions.MaxGroupTitleLength || !FitsText(topic))
        {
            return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.LimitExceeded);
        }

        if (!_budgets.TryTakeCreate(creatorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<SyncConversationRecord>.Limited(retryAfter);
        }

        ChannelCreateResult result = await _store.CreateChannelAsync(
            new ChannelCreateRequest(teamId, creatorId, input.RequestId, input.Title, input.Visibility, topic, _options.MaxChannelsPerTeam),
            cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Created:
                SyncConversationRecord created = Required(result.Conversation);
                _memberships.Invalidate(created.Id, created.MembersRev);
                await _events.PublishAsync(new ConversationCreatedEvent(created.Id, ConversationType.Channel, created.MembersRev, [creatorId]), CancellationToken.None);
                return new TeamOutcome<SyncConversationRecord>(ConversationOutcomeStatus.Created, created);

            case TeamOutcomeStatus.Existing:
                _budgets.RefundCreate(creatorId);
                return new TeamOutcome<SyncConversationRecord>(ConversationOutcomeStatus.Existing, Required(result.Conversation));

            case TeamOutcomeStatus.LimitExceeded:
                // "Konuşma oluşturma … yalnız 201": only a creation spends the creation bucket.
                _budgets.RefundCreate(creatorId);
                return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.LimitExceeded);

            case TeamOutcomeStatus.Conflict:
                // M4 (T16): the name clashes with a channel the creator sees; nothing was created, so nothing is spent.
                _budgets.RefundCreate(creatorId);
                return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.Conflict);

            case TeamOutcomeStatus.NotFound:
            case TeamOutcomeStatus.CreatorNotMember:
                _budgets.RefundCreate(creatorId);
                return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.NotFound);

            default:
                throw Unexpected("channel creation", result.Status);
        }
    }

    /// <summary>
    /// <c>POST /api/v1/channels/{id}/join</c>: no such channel or not a team member → NotFound; already a member → Ok
    /// (no event, no bucket); private and the caller owns the team → Forbidden (P4); private → NotFound; management
    /// bucket → RateLimited; join (<c>lastReadSeq</c> = <c>lastSeq</c>, full history, <c>MembershipChanged</c>).
    /// </summary>
    public async Task<TeamOutcome<SyncConversationRecord>> JoinChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        ChannelAccess? access = await _access.ReadChannelAccessAsync(channelId, userId, null, cancellationToken);
        if (access?.TeamRole is null)
        {
            return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.NotFound);
        }

        bool spent = false;
        if (access.Role is null)
        {
            if (access.Visibility == ChannelVisibility.Private)
            {
                return TeamOutcome<SyncConversationRecord>.Fail(access.IsTeamOwner ? ConversationOutcomeStatus.Forbidden : ConversationOutcomeStatus.NotFound);
            }

            if (!_management.TryTake(userId, out TimeSpan retryAfter))
            {
                return TeamOutcome<SyncConversationRecord>.Limited(retryAfter);
            }

            spent = true;
        }

        ChannelMemberChangeResult result = await _store.JoinChannelAsync(channelId, userId, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceAsync(new ChannelMembershipChange(channelId, result.MembersRev, [userId], []));
                return TeamOutcome<SyncConversationRecord>.Ok(Required(result.Conversation));

            case TeamOutcomeStatus.NoChange:
                // Already a member (P15 b): no event, and the bucket is not spent.
                RefundIf(spent, userId);
                return TeamOutcome<SyncConversationRecord>.Ok(Required(result.Conversation));

            default:
                RefundIf(spent, userId);
                return TeamOutcome<SyncConversationRecord>.Fail(Map(result.Status));
        }
    }

    /// <summary>
    /// <c>POST /api/v1/channels/{id}/leave</c>: not a member (or no such channel) → NotFound; General → Forbidden;
    /// management bucket → RateLimited; leave (<c>MembershipChanged</c>; the oldest member inherits a stored ownership).
    /// </summary>
    public async Task<TeamOutcome<ChannelMemberChangeResult>> LeaveChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        ChannelAccess? access = await _access.ReadChannelAccessAsync(channelId, userId, null, cancellationToken);
        if (access?.Role is null)
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.NotFound);
        }

        return await LeaveAsync(access, userId, cancellationToken);
    }

    /// <summary>
    /// <c>POST /api/v1/channels/{id}/members</c>: no such channel, or neither a member nor the team owner → NotFound;
    /// format → BadRequest; a non-member team owner → Forbidden; effective role short → Forbidden; more than 250 ids →
    /// LimitExceeded; management bucket → RateLimited; a user unknown, inactive or outside the team → NotFound; add.
    /// </summary>
    public async Task<TeamOutcome<ChannelMemberChangeResult>> AddChannelMembersAsync(Guid channelId, Guid actorId, IReadOnlyCollection<Guid>? userIds, bool tooLarge, CancellationToken cancellationToken)
    {
        ChannelAccess? access = await _access.ReadChannelAccessAsync(channelId, actorId, null, cancellationToken);
        if (ChannelWriteRefusal<ChannelMemberChangeResult>(access) is { } hidden)
        {
            return hidden;
        }

        if (BodyRefusal<ChannelMemberChangeResult>(userIds, tooLarge) is { } refused)
        {
            return refused;
        }

        ConversationRoleRequirement required = _authz.RequiredRoles(ConversationAction.ManageChannelMembers);
        if (access!.Role is null || !required.Permits(ConversationType.Channel, access.Role, access.IsTeamOwner))
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        List<Guid> distinct = Distinct(userIds!);
        if (distinct.Count > TeamsOptions.MaxMembersPerRequest)
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.LimitExceeded);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<ChannelMemberChangeResult>.Limited(retryAfter);
        }

        ChannelMemberChangeResult result = await _store.AddChannelMembersAsync(channelId, actorId, distinct, required, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceAsync(new ChannelMembershipChange(channelId, result.MembersRev, result.AddedUserIds, []));
                return TeamOutcome<ChannelMemberChangeResult>.Ok(result);

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<ChannelMemberChangeResult>.Ok(result);

            case TeamOutcomeStatus.UnknownUser:
                return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.NotFound);

            default:
                return RefundedFailure<ChannelMemberChangeResult>(actorId, result.Status);
        }
    }

    /// <summary>
    /// <c>DELETE /api/v1/channels/{id}/members/{userId}</c>: no such channel, or neither a member nor the team owner →
    /// NotFound; a non-member team owner → Forbidden; the caller itself → as <c>…/leave</c>; General → Forbidden;
    /// effective role short → Forbidden; the target is the stored owner → Forbidden (P15 a); management bucket →
    /// RateLimited; target not a member → Ok without change; remove.
    /// </summary>
    public async Task<TeamOutcome<ChannelMemberChangeResult>> RemoveChannelMemberAsync(Guid channelId, Guid actorId, Guid targetUserId, CancellationToken cancellationToken)
    {
        ChannelAccess? access = await _access.ReadChannelAccessAsync(channelId, actorId, targetUserId, cancellationToken);
        if (ChannelWriteRefusal<ChannelMemberChangeResult>(access) is { } hidden)
        {
            return hidden;
        }

        if (access!.Role is null)
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (targetUserId == actorId)
        {
            return await LeaveAsync(access, actorId, cancellationToken);
        }

        ConversationRoleRequirement required = _authz.RequiredRoles(ConversationAction.ManageChannelMembers);
        if (access.General
            || !required.Permits(ConversationType.Channel, access.Role, access.IsTeamOwner)
            || access.TargetRole == ConversationRole.Owner)
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<ChannelMemberChangeResult>.Limited(retryAfter);
        }

        ChannelMemberChangeResult result = await _store.RemoveChannelMemberAsync(channelId, actorId, targetUserId, required, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceAsync(new ChannelMembershipChange(channelId, result.MembersRev, [], [targetUserId]));
                return TeamOutcome<ChannelMemberChangeResult>.Ok(result);

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<ChannelMemberChangeResult>.Ok(result);

            default:
                return RefundedFailure<ChannelMemberChangeResult>(actorId, result.Status);
        }
    }

    /// <summary>
    /// <c>PUT /api/v1/channels/{id}/members/{userId}/role</c>: no such channel, or neither a member nor the team owner →
    /// NotFound; format (<c>admin</c> or <c>member</c> only) → BadRequest; a non-member team owner → Forbidden; effective
    /// role not owner → Forbidden; target not a member → NotFound; the target is the stored owner or the caller →
    /// Forbidden; management bucket → RateLimited; write (when it changed: <c>members_rev</c> + 1, an empty
    /// <c>MembershipChanged</c> to every member and, as that frame names nobody, <c>ConversationUpdated</c> to the target
    /// alone: only the person whose role changed reads <c>/sync</c>).
    /// </summary>
    public async Task<TeamOutcome<ChannelMemberChangeResult>> SetChannelRoleAsync(Guid channelId, Guid actorId, Guid targetUserId, ConversationRole? newRole, bool tooLarge, CancellationToken cancellationToken)
    {
        ChannelAccess? access = await _access.ReadChannelAccessAsync(channelId, actorId, targetUserId, cancellationToken);
        if (ChannelWriteRefusal<ChannelMemberChangeResult>(access) is { } hidden)
        {
            return hidden;
        }

        if (newRole is ConversationRole.Owner)
        {
            newRole = null;
        }

        if (BodyRefusal<ChannelMemberChangeResult>(newRole, tooLarge) is { } refused)
        {
            return refused;
        }

        ConversationRoleRequirement required = _authz.RequiredRoles(ConversationAction.SetChannelAdmin);
        if (access!.Role is null || !required.Permits(ConversationType.Channel, access.Role, access.IsTeamOwner))
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (access.TargetRole is not { } targetRole)
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.NotFound);
        }

        if (targetRole == ConversationRole.Owner || targetUserId == actorId)
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<ChannelMemberChangeResult>.Limited(retryAfter);
        }

        ChannelMemberChangeResult result = await _store.SetChannelRoleAsync(channelId, actorId, targetUserId, newRole!.Value, required, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceAsync(new ChannelMembershipChange(channelId, result.MembersRev, [], []));
                await _events.PublishAsync(new ConversationUpdatedEvent(channelId, ConversationUpdateScope.OneMember, 0, targetUserId), CancellationToken.None);
                return TeamOutcome<ChannelMemberChangeResult>.Ok(result);

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<ChannelMemberChangeResult>.Ok(result);

            default:
                return RefundedFailure<ChannelMemberChangeResult>(actorId, result.Status);
        }
    }

    /// <summary>
    /// <c>PATCH /api/v1/channels/{id}</c>: no such channel, or neither a member nor the team owner → NotFound; format →
    /// BadRequest; effective role short → Forbidden; General's title or archive state → Forbidden; length →
    /// LimitExceeded; management bucket → RateLimited; M4 (T16): a new title whose folded form a channel the caller sees
    /// already has → Conflict; write (<c>ConversationUpdated</c> to the members when it changed).
    /// </summary>
    public async Task<TeamOutcome<ChannelRecord>> UpdateChannelAsync(Guid channelId, Guid actorId, ChannelPatch? patch, bool tooLarge, CancellationToken cancellationToken)
    {
        ChannelAccess? access = await _access.ReadChannelAccessAsync(channelId, actorId, null, cancellationToken);
        if (ChannelWriteRefusal<ChannelRecord>(access) is { } hidden)
        {
            return hidden;
        }

        if (BodyRefusal<ChannelRecord>(patch, tooLarge) is { } refused)
        {
            return refused;
        }

        ConversationRoleRequirement required = _authz.RequiredRoles(ConversationAction.UpdateChannel);
        if (!required.Permits(ConversationType.Channel, access!.Role, access.IsTeamOwner)
            || (access.General && (patch!.Title is not null || patch.Archived is not null)))
        {
            return TeamOutcome<ChannelRecord>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if ((patch!.Title is { } title && CodePoints(title) > _chatOptions.MaxGroupTitleLength) || !FitsText(patch.Topic))
        {
            return TeamOutcome<ChannelRecord>.Fail(ConversationOutcomeStatus.LimitExceeded);
        }

        if (!_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return TeamOutcome<ChannelRecord>.Limited(retryAfter);
        }

        ChannelWriteResult result = await _store.UpdateChannelAsync(new ChannelUpdateRequest(channelId, actorId, patch.Title, patch.Topic, patch.Archived, required), cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await _events.PublishAsync(new ConversationUpdatedEvent(channelId, ConversationUpdateScope.Members, result.MembersRev, null), CancellationToken.None);
                return TeamOutcome<ChannelRecord>.Ok(Required(result.Channel));

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<ChannelRecord>.Ok(Required(result.Channel));

            case TeamOutcomeStatus.Conflict:
                // M4 (T16): the check stands after the bucket in the protocol's order, so the request spent it.
                return TeamOutcome<ChannelRecord>.Fail(ConversationOutcomeStatus.Conflict);

            default:
                return RefundedFailure<ChannelRecord>(actorId, result.Status);
        }
    }

    /// <summary>
    /// <c>PUT /api/v1/conversations/{id}/settings</c>, any conversation type (T6): not a member → NotFound; format →
    /// BadRequest; management bucket → RateLimited; write (<c>ConversationUpdated</c> to the member's own connections
    /// when it changed; nobody else's row is touched).
    /// </summary>
    public async Task<TeamOutcome<SyncConversationRecord>> UpdateSettingsAsync(Guid conversationId, Guid userId, SettingsInput? input, bool tooLarge, CancellationToken cancellationToken)
    {
        if (!await _reader.IsMemberAsync(conversationId, userId, cancellationToken))
        {
            return TeamOutcome<SyncConversationRecord>.Fail(ConversationOutcomeStatus.NotFound);
        }

        if (BodyRefusal<SyncConversationRecord>(input, tooLarge) is { } refused)
        {
            return refused;
        }

        if (!_management.TryTake(userId, out TimeSpan retryAfter))
        {
            return TeamOutcome<SyncConversationRecord>.Limited(retryAfter);
        }

        SettingsWriteResult result = await _store.UpdateSettingsAsync(conversationId, userId, input!.Muted, input.NotifyLevel, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await _events.PublishAsync(new ConversationUpdatedEvent(conversationId, ConversationUpdateScope.OneMember, 0, userId), CancellationToken.None);
                return TeamOutcome<SyncConversationRecord>.Ok(Required(result.Conversation));

            case TeamOutcomeStatus.NoChange:
                return TeamOutcome<SyncConversationRecord>.Ok(Required(result.Conversation));

            default:
                return RefundedFailure<SyncConversationRecord>(userId, result.Status);
        }
    }

    /// <summary>Length of <paramref name="text"/> in Unicode code points (an unpaired surrogate counts as one).</summary>
    internal static int CodePoints(string text)
    {
        int count = 0;
        foreach (Rune _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// A description or topic within 1,000 code points, the protocol's limit (P20 at): the columns hold 2,000 UTF-16
    /// units, so every text the protocol allows fits.
    /// </summary>
    internal static bool FitsText(string? text) =>
        text is null || CodePoints(text) <= TeamsOptions.MaxDescriptionLength;

    private async Task<TeamOutcome<ChannelMemberChangeResult>> LeaveAsync(ChannelAccess access, Guid userId, CancellationToken cancellationToken)
    {
        if (access.General)
        {
            return TeamOutcome<ChannelMemberChangeResult>.Fail(ConversationOutcomeStatus.Forbidden);
        }

        if (!_management.TryTake(userId, out TimeSpan retryAfter))
        {
            return TeamOutcome<ChannelMemberChangeResult>.Limited(retryAfter);
        }

        ChannelMemberChangeResult result = await _store.LeaveChannelAsync(access.ChannelId, userId, cancellationToken);
        switch (result.Status)
        {
            case TeamOutcomeStatus.Changed:
                await AnnounceAsync(new ChannelMembershipChange(access.ChannelId, result.MembersRev, [], [userId], result.NewOwnerId));
                return TeamOutcome<ChannelMemberChangeResult>.Ok(result);

            default:
                return RefundedFailure<ChannelMemberChangeResult>(userId, result.Status);
        }
    }

    private async Task<bool> IsTeamMemberAsync(Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        (await _access.ReadTeamAccessAsync(teamId, userId, null, cancellationToken))?.Role is not null;

    /// <summary>The least team role of <paramref name="action"/>; a role nobody holds when the table lets nobody.</summary>
    private TeamMemberRole RequiredTeamRole(TeamAction action) => _authz.RequiredTeamRole(action) ?? NobodyRole;

    /// <summary>
    /// The channel endpoints' first step: no such team channel, or the caller is neither a channel member nor the team's
    /// owner → NotFound (the same answer whatever the channel's visibility, so nothing leaks).
    /// </summary>
    private static TeamOutcome<T>? ChannelWriteRefusal<T>(ChannelAccess? access)
        where T : class =>
        access is null || (access.Role is null && !access.IsTeamOwner) ? TeamOutcome<T>.Fail(ConversationOutcomeStatus.NotFound) : null;

    private static TeamOutcome<T>? BodyRefusal<T>(object? input, bool tooLarge)
        where T : class
    {
        if (tooLarge)
        {
            return TeamOutcome<T>.Fail(ConversationOutcomeStatus.BodyTooLarge);
        }

        return input is null ? TeamOutcome<T>.Fail(ConversationOutcomeStatus.BadRequest) : null;
    }

    private TeamOutcome<T> RefundedFailure<T>(Guid userId, TeamOutcomeStatus status)
        where T : class
    {
        // Every refusal a write reports is one the protocol orders before the bucket (the read before it passed: another
        // write raced this one), so the token goes back. UnknownUser is handled by the callers (it comes after the bucket).
        _management.Refund(userId);
        return TeamOutcome<T>.Fail(Map(status));
    }

    private void RefundIf(bool spent, Guid userId)
    {
        if (spent)
        {
            _management.Refund(userId);
        }
    }

    private static ConversationOutcomeStatus Map(TeamOutcomeStatus status) => status switch
    {
        TeamOutcomeStatus.NotFound or TeamOutcomeStatus.UnknownUser or TeamOutcomeStatus.CreatorNotMember => ConversationOutcomeStatus.NotFound,
        TeamOutcomeStatus.Forbidden => ConversationOutcomeStatus.Forbidden,
        TeamOutcomeStatus.LimitExceeded => ConversationOutcomeStatus.LimitExceeded,
        _ => throw Unexpected("a team write", status),
    };

    private async Task AnnounceAsync(IReadOnlyList<ChannelMembershipChange> changes)
    {
        foreach (ChannelMembershipChange change in changes)
        {
            await AnnounceAsync(change);
        }
    }

    private Task AnnounceAsync(ChannelMembershipChange change) => AnnounceMembershipAsync(_memberships, _events, change);

    /// <summary>
    /// One channel membership change: the member cache moves past it, <c>MembershipChanged</c> goes to the members, and
    /// when ownership passed (P20 as; docs/protocol.md "Sahiplik devri") the heir alone gets <c>ConversationUpdated</c>
    /// on its own connections (the user-scoped route of a settings change), next to the removal's
    /// <c>MembershipChanged</c>. The other members learn the new owner when they read the member list again.
    /// </summary>
    internal static async Task AnnounceMembershipAsync(IConversationMembership memberships, IChatEventSink events, ChannelMembershipChange change)
    {
        memberships.Invalidate(change.ConversationId, change.MembersRev);
        await events.PublishAsync(new MembershipChangedEvent(change.ConversationId, change.MembersRev, change.AddedUserIds, change.RemovedUserIds), CancellationToken.None);
        if (change.NewOwnerId is { } heir)
        {
            await events.PublishAsync(new ConversationUpdatedEvent(change.ConversationId, ConversationUpdateScope.OneMember, 0, heir), CancellationToken.None);
        }
    }

    private async Task AnnounceTeamUsersAsync(TeamAccess access, IReadOnlyList<Guid> userIds)
    {
        if (userIds.Count > 0)
        {
            await _events.PublishAsync(new TeamUpdatedEvent(access.GeneralChannelId, access.TeamId, TeamUpdateScope.Users, 0, userIds.Distinct().ToArray()), CancellationToken.None);
        }
    }

    private static List<Guid> Distinct(IEnumerable<Guid> ids)
    {
        var seen = new HashSet<Guid>();
        var result = new List<Guid>();
        foreach (Guid id in ids)
        {
            if (seen.Add(id))
            {
                result.Add(id);
            }
        }

        return result;
    }

    private static T Required<T>(T? value)
        where T : class =>
        value ?? throw new InvalidOperationException("The team store reported a success without its record.");

    private static InvalidOperationException Unexpected(string what, TeamOutcomeStatus status) =>
        new($"The team store answered {what} with {status}.");
}

/// <summary>How a team use case ended, with its value for Ok, Created and Existing.</summary>
/// <param name="Status">Maps one to one onto the HTTP answer.</param>
/// <param name="Value">The answer's record.</param>
/// <param name="RetryAfter">For RateLimited.</param>
public sealed record TeamOutcome<T>(ConversationOutcomeStatus Status, T? Value, TimeSpan RetryAfter = default)
    where T : class
{
    internal static TeamOutcome<T> Ok(T value) => new(ConversationOutcomeStatus.Ok, value);

    internal static TeamOutcome<T> Fail(ConversationOutcomeStatus status) => new(status, null);

    internal static TeamOutcome<T> Limited(TimeSpan retryAfter) => new(ConversationOutcomeStatus.RateLimited, null, retryAfter);
}

/// <summary>A well-formed <c>POST /api/v1/teams</c> body.</summary>
public sealed record CreateTeamInput(Guid RequestId, string Name, string? Description)
{
    /// <summary>Never the name or the description.</summary>
    public override string ToString() => $"CreateTeamInput {{ RequestId = {RequestId} }}";
}

/// <summary>A well-formed <c>PATCH /api/v1/teams/{teamId}</c> body: null keeps a field, <c>""</c> clears the description.</summary>
public sealed record TeamPatch(string? Name, string? Description)
{
    /// <summary>Never the name or the description.</summary>
    public override string ToString() => "TeamPatch";
}

/// <summary>A well-formed <c>POST /api/v1/teams/{teamId}/channels</c> body.</summary>
public sealed record CreateChannelInput(Guid RequestId, string Title, ChannelVisibility Visibility, string? Topic)
{
    /// <summary>Never the title or the topic.</summary>
    public override string ToString() => $"CreateChannelInput {{ RequestId = {RequestId}, Visibility = {Visibility} }}";
}

/// <summary>A well-formed <c>PATCH /api/v1/channels/{id}</c> body: null keeps a field, <c>""</c> clears the topic.</summary>
public sealed record ChannelPatch(string? Title, string? Topic, bool? Archived)
{
    /// <summary>Never the title or the topic.</summary>
    public override string ToString() => $"ChannelPatch {{ Archived = {Archived} }}";
}

/// <summary>A well-formed <c>PUT /api/v1/conversations/{id}/settings</c> body: null keeps a field.</summary>
public sealed record SettingsInput(bool? Muted, NotifyLevel? NotifyLevel);
