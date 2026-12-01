using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Core.Teams;
using Yanki.Data.Teams;
using Yanki.Identity.Authorization;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// Teams and channels against a real SQL Server (docs/protocol.md "Takımlar ve kanallar", "HTTP API (M3)"; T5, K4, P3,
/// P4, P9, P13, P15, P20): the use cases with their SQL, the real rule table and a recording event sink. The flows under
/// <c>api/fixtures/chat</c> pin the wire once m3-integration runs them on the SQL host; these tests pin what a flow does not
/// single out: the rule's restatement in SQL, the races (two owners leaving at once, team writes beside sends), the hints
/// and who does not get them, the moderation's audit rows and the member count.
/// </summary>
public sealed class TeamStoreTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly RecordingSink _events = new();

    /// <summary>T5: the SQL restatement of the comparison answers like <see cref="ConversationRoleRequirement.Permits"/> for every action and caller.</summary>
    [RequiresSqlServerFact]
    public async Task The_rule_comparison_in_sql_is_the_core_comparison()
    {
        IAuthz rules = Rules();
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        int checkedRows = 0;
        foreach (ConversationAction action in Enum.GetValues<ConversationAction>())
        {
            ConversationRoleRequirement requirement = rules.RequiredRoles(action);
            foreach (ConversationRole? stored in new ConversationRole?[] { null, ConversationRole.Member, ConversationRole.Admin, ConversationRole.Owner })
            {
                foreach (bool teamOwner in new[] { false, true })
                {
                    await using var command = new SqlCommand(
                        $"""
                        DECLARE @permitted bit, @role tinyint = @stored, @team_role tinyint = @trole;
                        {TeamSql.Permits}
                        SELECT @permitted;
                        """,
                        connection);
                    command.Parameters.Add("@req_role", System.Data.SqlDbType.TinyInt).Value = requirement.Channel is { } least ? (byte)least : DBNull.Value;
                    command.Parameters.Add("@req_owner_wo", System.Data.SqlDbType.Bit).Value = requirement.TeamOwnerWithoutMembership;
                    command.Parameters.Add("@stored", System.Data.SqlDbType.TinyInt).Value = stored is { } role ? (byte)role : DBNull.Value;
                    command.Parameters.Add("@trole", System.Data.SqlDbType.TinyInt).Value = teamOwner ? (byte)1 : (byte)0;
                    bool sql = (bool)(await command.ExecuteScalarAsync(Ct))!;
                    Assert.True(
                        requirement.Permits(ConversationType.Channel, stored, teamOwner) == sql,
                        $"{action}, stored {stored?.ToString() ?? "none"}, team owner {teamOwner}");
                    checkedRows++;
                }
            }
        }

        Assert.Equal(Enum.GetValues<ConversationAction>().Length * 8, checkedRows);
    }

    /// <summary>
    /// K4, P5, P15 (e): creation (idempotent), adding to the team (General, read cursor at lastSeq), a public channel and
    /// the folded order of the list, join, leave, the General refusals; each hint goes to whom the table says, and a
    /// channel never produces a team-wide hint.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_team_and_its_channels_answer_as_the_table_says_and_hint_only_whom_it_names()
    {
        (Guid alice, Guid bob, Guid carol) = await ThreeUsersAsync("life-");
        TeamCommands commands = Commands();

        Guid requestId = Guid.NewGuid();
        TeamOutcome<TeamCreateResult> created = await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(requestId, "Takim", "aciklama"), false, Ct);
        Assert.Equal(ConversationOutcomeStatus.Created, created.Status);
        TeamRecord team = created.Value!.Team!;
        Guid general = team.GeneralChannelId;
        Assert.Equal((general, ConversationRole.Owner, 1L, 0L), (created.Value.General!.Id, created.Value.General.Role, created.Value.General.MembersRev, created.Value.General.LastReadSeq));
        Assert.Collection(
            _events.Take(),
            e =>
            {
                ConversationCreatedEvent generalCreated = Assert.IsType<ConversationCreatedEvent>(e);
                Assert.Equal((general, ConversationType.Channel, 1L), (generalCreated.ConversationId, generalCreated.Type, generalCreated.MembersRev));
                Assert.Equal([alice], generalCreated.MemberUserIds);
            },
            e => AssertTeamHint(e, team.Id, alice));

        TeamOutcome<TeamCreateResult> again = await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(requestId, "Baska ad", null), false, Ct);
        Assert.Equal((ConversationOutcomeStatus.Existing, team.Id, "Takim"), (again.Status, again.Value!.Team!.Id, again.Value.Team.Name));
        Assert.Empty(_events.Take());

        // A message in General first: an added member starts reading at lastSeq (P15 e), with the whole history visible.
        await fixture.Resolve<IChatMessageWriter>().AppendAsync(new ChatAppendRequest(general, alice, Guid.NewGuid(), "merhaba", null), Ct);
        TeamOutcome<IReadOnlyList<Guid>> added = await commands.AddTeamMembersAsync(team.Id, alice, [bob, bob], false, Ct);
        Assert.Equal([bob], added.Value!);
        Assert.Collection(
            _events.Take(),
            e => Assert.Equal((general, 2L, bob), (e.ConversationId, ((MembershipChangedEvent)e).MembersRev, Assert.Single(((MembershipChangedEvent)e).AddedUserIds))),
            e => AssertTeamHint(e, team.Id, bob));
        Assert.Equal((1L, 1L), await CursorAsync(general, bob));

        // Not the owner: 403, and the bucket was not reached.
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.UpdateTeamAsync(team.Id, bob, new TeamPatch("Bobun", null), false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.UpdateTeamAsync(team.Id, carol, new TeamPatch("x", null), false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.UpdateTeamAsync(team.Id, carol, null, false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.BadRequest, (await commands.UpdateTeamAsync(team.Id, bob, null, false, Ct)).Status);

        // A rename reaches the team through General's members; the same name again changes nothing and says nothing.
        Assert.Equal("Takim 2", (await commands.UpdateTeamAsync(team.Id, alice, new TeamPatch("Takim 2", null), false, Ct)).Value!.Name);
        TeamUpdatedEvent renamed = Assert.IsType<TeamUpdatedEvent>(Assert.Single(_events.Take()));
        Assert.Equal((general, TeamUpdateScope.Team, 2L), (renamed.ConversationId, renamed.Scope, renamed.MembersRev));
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.UpdateTeamAsync(team.Id, alice, new TeamPatch("Takim 2", null), false, Ct)).Status);
        Assert.Empty(_events.Take());

        // Channels: only their creator hears of them; the list is General first, then the folded title (Çay before Duyurular).
        SyncConversationRecord duyurular = (await commands.CreateChannelAsync(team.Id, bob, new CreateChannelInput(Guid.NewGuid(), "Duyurular", ChannelVisibility.Public, null), false, Ct)).Value!;
        SyncConversationRecord cay = (await commands.CreateChannelAsync(team.Id, alice, new CreateChannelInput(Guid.NewGuid(), "Çay", ChannelVisibility.Public, "konu"), false, Ct)).Value!;
        Assert.Equal([duyurular.Id, cay.Id], _events.Take().Select(e => Assert.IsType<ConversationCreatedEvent>(e).ConversationId));
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.CreateChannelAsync(team.Id, carol, new CreateChannelInput(Guid.NewGuid(), "x", ChannelVisibility.Public, null), false, Ct)).Status);

        ChannelPage all = (await commands.ListChannelsAsync(team.Id, alice, true, 100, null, Ct)).Value!;
        Assert.Equal([general, cay.Id, duyurular.Id], all.Channels.Select(c => c.Id));
        Assert.Equal((true, (string?)null, 2, alice), (all.Channels[0].General, all.Channels[0].Title, all.Channels[0].MemberCount, all.Channels[0].OwnerId));
        Assert.Equal((false, bob, 1), (all.Channels[2].IsMember, all.Channels[2].OwnerId, all.Channels[2].MemberCount));
        ChannelPage first = (await commands.ListChannelsAsync(team.Id, alice, true, 2, null, Ct)).Value!;
        ChannelPage second = (await commands.ListChannelsAsync(team.Id, alice, true, 2, first.Next, Ct)).Value!;
        Assert.Equal([general, cay.Id, duyurular.Id], first.Channels.Concat(second.Channels).Select(c => c.Id));
        Assert.Null(second.Next);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.ListChannelsAsync(team.Id, carol, false, 0, null, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.BadRequest, (await commands.ListChannelsAsync(team.Id, bob, false, 0, null, Ct)).Status);

        // Join a public channel (members get MembershipChanged), again (no event), leave; General refuses leaving.
        Assert.Equal(2L, (await commands.JoinChannelAsync(duyurular.Id, alice, Ct)).Value!.MembersRev);
        Assert.Equal((duyurular.Id, 2L), Membership(Assert.Single(_events.Take())));
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.JoinChannelAsync(duyurular.Id, alice, Ct)).Status);
        Assert.Empty(_events.Take());
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.LeaveChannelAsync(general, alice, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.RemoveChannelMemberAsync(general, alice, bob, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.JoinChannelAsync(duyurular.Id, carol, Ct)).Status);

        // Leaving the team removes every channel membership (one MembershipChanged each) and tells only the leaver.
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.RemoveTeamMemberAsync(team.Id, bob, bob, Ct)).Status);
        IReadOnlyList<ChatEvent> left = _events.Take();
        Assert.Equal(
            new[] { general, duyurular.Id }.Order(),
            left.OfType<MembershipChangedEvent>().Select(e => e.ConversationId).Order());
        Assert.Equal([bob], Assert.Single(left.OfType<TeamUpdatedEvent>()).UserIds);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.GetTeamAsync(team.Id, bob, Ct)).Status);

        // Duyurular's stored owner left: the oldest remaining member (alice) inherits; the member count followed.
        ChannelRecord inherited = (await commands.ListChannelsAsync(team.Id, alice, true, 100, null, Ct)).Value!.Channels.Single(c => c.Id == duyurular.Id);
        Assert.Equal((alice, 1), (inherited.OwnerId, inherited.MemberCount));
    }

    /// <summary>
    /// P4, P13, P15 (a, b), K11 (a): the private channel against a non-member team owner, a plain member, an admin and an
    /// outsider; the role endpoint; nobody removes the stored owner; nobody outside learns of it from a hint or an answer.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_private_channel_is_managed_only_by_its_members_and_never_leaks()
    {
        Guid[] users = await fixture.CreateUsersAsync(4, "priv-", Ct);
        (Guid alice, Guid bob, Guid carol, Guid dave) = (users[0], users[1], users[2], users[3]);
        TeamCommands commands = Commands();
        TeamRecord team = (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(Guid.NewGuid(), "Gizli takim", null), false, Ct)).Value!.Team!;
        await commands.AddTeamMembersAsync(team.Id, alice, [bob, carol], false, Ct);
        Guid pc = (await commands.CreateChannelAsync(team.Id, bob, new CreateChannelInput(Guid.NewGuid(), "Gizli", ChannelVisibility.Private, "sir"), false, Ct)).Value!.Id;
        _events.Take();

        // Invisible to a member outside it, visible (without content) to the team owner.
        Assert.DoesNotContain(pc, (await commands.ListChannelsAsync(team.Id, carol, true, 100, null, Ct)).Value!.Channels.Select(c => c.Id));
        Assert.Contains(pc, (await commands.ListChannelsAsync(team.Id, alice, true, 100, null, Ct)).Value!.Channels.Select(c => c.Id));
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.JoinChannelAsync(pc, carol, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.UpdateChannelAsync(pc, carol, new ChannelPatch("x", null, null), false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.AddChannelMembersAsync(pc, carol, [carol], false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.AddChannelMembersAsync(pc, dave, [dave], false, Ct)).Status);

        // The channel owner adds a team member (full history, cursor at lastSeq); a user outside the team is 404.
        await fixture.Resolve<IChatMessageWriter>().AppendAsync(new ChatAppendRequest(pc, bob, Guid.NewGuid(), "x", null), Ct);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.AddChannelMembersAsync(pc, bob, [dave], false, Ct)).Status);
        Assert.Equal([carol], (await commands.AddChannelMembersAsync(pc, bob, [carol], false, Ct)).Value!.AddedUserIds);
        Assert.Equal((1L, 1L), await CursorAsync(pc, carol));
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.JoinChannelAsync(pc, carol, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.AddChannelMembersAsync(pc, carol, [alice], false, Ct)).Status);

        // The team owner outside the channel: every member write and the join are 403; renaming it works and only its members hear.
        _events.Take();
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.AddChannelMembersAsync(pc, alice, [alice], false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.JoinChannelAsync(pc, alice, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.RemoveChannelMemberAsync(pc, alice, carol, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.SetChannelRoleAsync(pc, alice, carol, ConversationRole.Admin, false, Ct)).Status);
        ChannelRecord renamed = (await commands.UpdateChannelAsync(pc, alice, new ChannelPatch("Gizli proje", null, null), false, Ct)).Value!;
        Assert.Equal(("Gizli proje", false, 2, bob), (renamed.Title, renamed.IsMember, renamed.MemberCount, renamed.OwnerId));
        ConversationUpdatedEvent updated = Assert.IsType<ConversationUpdatedEvent>(Assert.Single(_events.Take()));
        Assert.Equal((pc, ConversationUpdateScope.Members), (updated.ConversationId, updated.Scope));

        // P13 (b): the owner makes carol admin (members_rev rises, an empty MembershipChanged); "owner" is a format error;
        // the admin cannot change roles nor remove the owner; the owner removes the admin.
        Assert.Equal(ConversationOutcomeStatus.BadRequest, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Owner, false, Ct)).Status);
        Assert.Equal(3L, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Admin, false, Ct)).Value!.MembersRev);
        Assert.Equal((pc, 3L), Membership(Assert.Single(_events.Take())));
        Assert.Equal(3L, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Admin, false, Ct)).Value!.MembersRev);
        Assert.Empty(_events.Take());
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.SetChannelRoleAsync(pc, carol, bob, ConversationRole.Member, false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.RemoveChannelMemberAsync(pc, carol, bob, Ct)).Status);
        Assert.Equal(4L, (await commands.RemoveChannelMemberAsync(pc, bob, carol, Ct)).Value!.MembersRev);
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.RemoveChannelMemberAsync(pc, bob, dave, Ct)).Status);

        // P15 (a) holds for the team owner too, even as a channel member.
        await commands.AddChannelMembersAsync(pc, bob, [alice], false, Ct);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.RemoveChannelMemberAsync(pc, alice, bob, Ct)).Status);
    }

    /// <summary>
    /// "Sahiplik devri": the last owner leaving passes the team (and each channel it owned) to the oldest member, who is
    /// told; two owners leaving at once still leave exactly one heir, and the last owner cannot be made a member.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task When_the_owners_leave_together_exactly_one_heir_owns_the_team()
    {
        Guid[] users = await fixture.CreateUsersAsync(4, "heir-", Ct);
        (Guid alice, Guid bob, Guid carol, Guid dave) = (users[0], users[1], users[2], users[3]);
        TeamCommands commands = Commands();
        TeamRecord team = (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(Guid.NewGuid(), "Miras", null), false, Ct)).Value!.Team!;
        foreach (Guid next in new[] { bob, carol, dave })
        {
            // "The oldest member" is by joined_at; the tests' clock stands still unless moved.
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            await commands.AddTeamMembersAsync(team.Id, alice, [next], false, Ct);
        }

        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.SetTeamRoleAsync(team.Id, alice, alice, TeamMemberRole.Member, false, Ct)).Status);
        await commands.SetTeamRoleAsync(team.Id, alice, bob, TeamMemberRole.Owner, false, Ct);
        _events.Take();

        await Task.WhenAll(
            Task.Run(() => commands.RemoveTeamMemberAsync(team.Id, alice, alice, Ct)),
            Task.Run(() => commands.RemoveTeamMemberAsync(team.Id, bob, bob, Ct)));

        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM team_members WHERE team_id = @t AND role = 1;", Ct, new SqlParameter("@t", team.Id)));
        Assert.Equal(TeamMemberRole.Owner, (await commands.GetTeamAsync(team.Id, carol, Ct)).Value!.Role);
        Assert.Equal(carol, (await commands.ListChannelsAsync(team.Id, carol, true, 100, null, Ct)).Value!.Channels.Single().OwnerId);
        Assert.Contains(_events.Take().OfType<TeamUpdatedEvent>(), e => e.UserIds.Contains(carol));
    }

    /// <summary>
    /// T5, P3: team writes (each locking the team, then the channel rows) beside sends to the same channels never deadlock
    /// and never lose a seq.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Team_writes_beside_sends_on_its_channels_never_deadlock()
    {
        Guid[] users = await fixture.CreateUsersAsync(6, "lock-", Ct);
        Guid owner = users[0];
        TeamCommands commands = Commands();
        TeamRecord team = (await commands.CreateTeamAsync(Principal(owner), new CreateTeamInput(Guid.NewGuid(), "Kilit", null), false, Ct)).Value!.Team!;
        await commands.AddTeamMembersAsync(team.Id, owner, users[1..], false, Ct);
        Guid channel = (await commands.CreateChannelAsync(team.Id, owner, new CreateChannelInput(Guid.NewGuid(), "Sicak", ChannelVisibility.Public, null), false, Ct)).Value!.Id;
        await commands.AddChannelMembersAsync(channel, owner, users[1..3], false, Ct);
        IChatMessageWriter writer = fixture.Resolve<IChatMessageWriter>();

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        int sent = 0;
        Task Sender(Guid sender, Guid conversation) => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if ((await writer.AppendAsync(new ChatAppendRequest(conversation, sender, Guid.NewGuid(), "x", null), Ct)).Status == AppendStatus.Appended)
                {
                    Interlocked.Increment(ref sent);
                }
            }
        });

        Task Churn(Guid user) => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await commands.JoinChannelAsync(channel, user, Ct);
                await commands.LeaveChannelAsync(channel, user, Ct);
                await commands.RemoveTeamMemberAsync(team.Id, user, user, Ct);
                await commands.AddTeamMembersAsync(team.Id, owner, [user], false, Ct);
            }
        });

        await Task.WhenAll(
            Sender(owner, channel),
            Sender(users[1], channel),
            Sender(owner, team.GeneralChannelId),
            Churn(users[3]),
            Churn(users[4]),
            Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await commands.UpdateChannelAsync(channel, owner, new ChannelPatch(null, Guid.NewGuid().ToString("N"), null), false, Ct);
                    await commands.SetChannelRoleAsync(channel, owner, users[2], ConversationRole.Admin, false, Ct);
                    await commands.SetChannelRoleAsync(channel, owner, users[2], ConversationRole.Member, false, Ct);
                }
            }));

        long lastSeqs = await fixture.ScalarAsync<long>(
            "SELECT SUM(last_seq) FROM conversations WHERE id IN (@a, @b);", Ct, new SqlParameter("@a", channel), new SqlParameter("@b", team.GeneralChannelId));
        Assert.True(sent > 0);
        Assert.Equal(sent, lastSeqs);
        Assert.Equal(
            await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM conversation_members WHERE conversation_id = @c;", Ct, new SqlParameter("@c", channel)),
            await fixture.ScalarAsync<int>("SELECT member_count FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", channel)));
    }

    /// <summary>K11 (a), P20 (c, d, e): what the administrator may do and see, and the audit row of each write.</summary>
    [RequiresSqlServerFact]
    public async Task The_administrator_moderates_without_reading_and_every_write_is_audited()
    {
        Guid[] users = await fixture.CreateUsersAsync(4, "mod-", Ct);
        (Guid alice, Guid bob, Guid carol, Guid admin) = (users[0], users[1], users[2], users[3]);
        TeamCommands commands = Commands();
        ITeamModeration moderation = new TeamModeration(fixture.Resolve<ITeamModerationStore>(), new NoMembershipCache(), _events);
        TeamRecord team = (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(Guid.NewGuid(), "Moderasyon", null), false, Ct)).Value!.Team!;
        await commands.AddTeamMembersAsync(team.Id, alice, [bob], false, Ct);
        Guid pc = (await commands.CreateChannelAsync(team.Id, bob, new CreateChannelInput(Guid.NewGuid(), "Gizli", ChannelVisibility.Private, "gizli konu"), false, Ct)).Value!.Id;
        _events.Take();

        // The listing shows the private channel with its owner and count, never its topic.
        ChannelRecord listed = (await moderation.ListChannelsAsync(team.Id, null, 100, Ct))!.Channels.Single(c => c.Id == pc);
        Assert.Equal(("Gizli", (string?)null, bob, 1, false), (listed.Title, listed.Topic, listed.OwnerId, listed.MemberCount, listed.IsMember));
        Assert.Contains((await moderation.ListTeamsAsync(null, 100, Ct)).Teams, t => t.Id == team.Id && t.OwnerCount == 1 && t.MemberCount == 2);

        // Archive and unarchive (General is refused), each with its own action; a repeat writes nothing.
        Assert.Equal(TeamOutcomeStatus.Forbidden, (await moderation.SetChannelArchivedAsync(admin, team.GeneralChannelId, true, Ct)).Status);
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.SetChannelArchivedAsync(admin, pc, true, Ct)).Status);
        Assert.Equal(TeamOutcomeStatus.NoChange, (await moderation.SetChannelArchivedAsync(admin, pc, true, Ct)).Status);
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.SetChannelArchivedAsync(admin, pc, false, Ct)).Status);
        Assert.Equal(2, _events.Take().OfType<ConversationUpdatedEvent>().Count());

        // P20 (c): an owner exists → 403; the team loses its owner (the only other member left first), then the admin assigns one.
        Assert.Equal(TeamOutcomeStatus.Forbidden, (await moderation.AssignTeamOwnerAsync(admin, team.Id, carol, Ct)).Status);
        await commands.RemoveTeamMemberAsync(team.Id, bob, bob, Ct);
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.RemoveTeamMemberAsync(admin, team.Id, alice, Ct)).Status);
        _events.Take();
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.AssignTeamOwnerAsync(admin, team.Id, carol, Ct)).Status);
        IReadOnlyList<ChatEvent> assigned = _events.Take();
        Assert.Equal((team.GeneralChannelId, carol), (assigned.OfType<MembershipChangedEvent>().Single().ConversationId, assigned.OfType<MembershipChangedEvent>().Single().AddedUserIds.Single()));
        Assert.Equal([carol], assigned.OfType<TeamUpdatedEvent>().Single().UserIds);
        Assert.Equal(TeamMemberRole.Owner, (await commands.GetTeamAsync(team.Id, carol, Ct)).Value!.Role);

        // The private channel lost its members with bob; removing a non-member changes nothing and audits nothing.
        Assert.Equal(TeamOutcomeStatus.NoChange, (await moderation.RemoveChannelMemberAsync(admin, pc, carol, Ct)).Status);

        Assert.Equal(
            ["conversation.archive", "conversation.unarchive", "team.member_remove", "team.owner_assign"],
            await AuditActionsAsync(admin));
        Assert.Equal(
            $$"""{"userId":"{{carol:D}}"}""",
            await fixture.ScalarAsync<string>(
                "SELECT data FROM audit_logs WHERE actor_id = @a AND action = 'team.owner_assign';", Ct, new SqlParameter("@a", admin)));
    }

    /// <summary>T6: settings change the member's own row only and hint only that member; a repeat says nothing.</summary>
    [RequiresSqlServerFact]
    public async Task Settings_change_only_the_callers_row_and_hint_only_the_caller()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "set-", Ct);
        TeamCommands commands = Commands();
        Guid group = (await fixture.Resolve<IConversationWriter>().CreateGroupAsync(new GroupCreateRequest(users[0], Guid.NewGuid(), [users[1]], "g"), Ct)).Conversation!.Id;

        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.UpdateSettingsAsync(group, users[2], new SettingsInput(true, null), false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.UpdateSettingsAsync(group, users[2], null, false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.BadRequest, (await commands.UpdateSettingsAsync(group, users[0], null, false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.UpdateSettingsAsync(group, users[0], new SettingsInput(true, NotifyLevel.Mentions), false, Ct)).Status);
        ConversationUpdatedEvent hint = Assert.IsType<ConversationUpdatedEvent>(Assert.Single(_events.Take()));
        Assert.Equal((ConversationUpdateScope.OneMember, (Guid?)users[0]), (hint.Scope, hint.UserId));
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.UpdateSettingsAsync(group, users[0], new SettingsInput(true, null), false, Ct)).Status);
        Assert.Empty(_events.Take());

        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM conversation_members WHERE conversation_id = @c AND (muted = 1 OR notify_level <> 0);", Ct, new SqlParameter("@c", group)));

        // P9: M2's group writes keep the member count once it is counted.
        await fixture.Resolve<IConversationWriter>().AddMembersAsync(group, users[0], [users[2]], false, 100, Ct);
        await fixture.Resolve<IConversationWriter>().RemoveMemberAsync(group, users[0], users[1], Ct);
        Assert.Equal(2, await fixture.ScalarAsync<int>("SELECT member_count FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", group)));
    }

    private TeamCommands Commands()
    {
        var memberships = new NoMembershipCache();
        return new TeamCommands(
            fixture.Resolve<ITeamStore>(),
            fixture.Resolve<ITeamAccessReader>(),
            fixture.Resolve<IConversationReader>(),
            memberships,
            _events,
            Rules(),
            new ChatBudgets(Options.Create(new ChatOptions { ConversationCreatesPerMinute = 100_000, ConversationCreateBurst = 100_000 }), TimeProvider.System),
            new TeamManagementBudget(Options.Create(new TeamsOptions { ManagementWritesPerMinute = 100_000, ManagementBurst = 100_000 }), TimeProvider.System),
            Options.Create(new TeamsOptions()),
            Options.Create(new ChatOptions()));
    }

    private static Authz Rules() => new(new NoOrgAdmins(), new NoMembershipCache());

    private static SessionPrincipal Principal(Guid userId) => new(Guid.NewGuid(), userId, "corp.example", null, "user", IsOrgAdmin: false);

    private async Task<(Guid, Guid, Guid)> ThreeUsersAsync(string prefix)
    {
        Guid[] users = await fixture.CreateUsersAsync(3, prefix, Ct);
        return (users[0], users[1], users[2]);
    }

    private async Task<(long LastReadSeq, long VisibleFromSeq)> CursorAsync(Guid conversation, Guid user) =>
        (await fixture.ScalarAsync<long>(
             "SELECT last_read_seq FROM conversation_members WHERE conversation_id = @c AND user_id = @u;", Ct, new SqlParameter("@c", conversation), new SqlParameter("@u", user)),
         await fixture.ScalarAsync<long>(
             "SELECT visible_from_seq FROM conversation_members WHERE conversation_id = @c AND user_id = @u;", Ct, new SqlParameter("@c", conversation), new SqlParameter("@u", user)));

    private async Task<List<string>> AuditActionsAsync(Guid actor)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand("SELECT action FROM audit_logs WHERE actor_id = @a ORDER BY at, id;", connection);
        command.Parameters.AddWithValue("@a", actor);
        var actions = new List<string>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            actions.Add(reader.GetString(0));
        }

        return actions;
    }

    private static (Guid, long) Membership(ChatEvent e) =>
        e is MembershipChangedEvent m ? (m.ConversationId, m.MembersRev) : throw new InvalidOperationException($"Not a membership hint: {e}");

    private static void AssertTeamHint(ChatEvent e, Guid teamId, Guid userId)
    {
        TeamUpdatedEvent hint = Assert.IsType<TeamUpdatedEvent>(e);
        Assert.Equal((teamId, TeamUpdateScope.Users), (hint.TeamId, hint.Scope));
        Assert.Equal([userId], hint.UserIds);
    }

    private sealed class RecordingSink : IChatEventSink
    {
        private readonly ConcurrentQueue<ChatEvent> _events = new();

        public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken)
        {
            _events.Enqueue(chatEvent);
            return ValueTask.CompletedTask;
        }

        /// <summary>Every event since the last call, in publish order.</summary>
        public List<ChatEvent> Take()
        {
            var taken = new List<ChatEvent>();
            while (_events.TryDequeue(out ChatEvent? e))
            {
                taken.Add(e);
            }

            return taken;
        }
    }

    private sealed class NoOrgAdmins : IOrgAdminLookup
    {
        public ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }

    private sealed class NoMembershipCache : IConversationMembership
    {
        public ValueTask<ConversationMembership?> GetAsync(Guid conversationId, CancellationToken cancellationToken) => ValueTask.FromResult<ConversationMembership?>(null);

        public ValueTask<ConversationMembership?> GetAtLeastAsync(Guid conversationId, long minMembersRev, CancellationToken cancellationToken) => ValueTask.FromResult<ConversationMembership?>(null);

        public ConversationMembership? TryGetCached(Guid conversationId) => null;

        public void Invalidate(Guid conversationId, long membersRev)
        {
        }
    }
}
