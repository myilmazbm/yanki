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

        // Duyurular's stored owner left: the oldest remaining member (alice) inherits and alone is told (P20 as); the
        // member count followed.
        ConversationUpdatedEvent heirHint = Assert.Single(left.OfType<ConversationUpdatedEvent>());
        Assert.Equal((duyurular.Id, ConversationUpdateScope.OneMember, (Guid?)alice), (heirHint.ConversationId, heirHint.Scope, heirHint.UserId));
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

        // P13 (b): the owner makes carol admin (members_rev rises, an empty MembershipChanged to all, then the hint that asks
        // for a /sync to carol alone; the same when the role is taken back and given again); "owner" is a format error;
        // the admin cannot change roles nor remove the owner; the owner removes the admin.
        Assert.Equal(ConversationOutcomeStatus.BadRequest, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Owner, false, Ct)).Status);
        Assert.Equal(3L, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Admin, false, Ct)).Value!.MembersRev);
        AssertRoleHints(3L);
        Assert.Equal(3L, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Admin, false, Ct)).Value!.MembersRev);
        Assert.Empty(_events.Take());
        Assert.Equal(4L, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Member, false, Ct)).Value!.MembersRev);
        AssertRoleHints(4L);
        Assert.Equal(5L, (await commands.SetChannelRoleAsync(pc, bob, carol, ConversationRole.Admin, false, Ct)).Value!.MembersRev);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.SetChannelRoleAsync(pc, carol, bob, ConversationRole.Member, false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.RemoveChannelMemberAsync(pc, carol, bob, Ct)).Status);
        Assert.Equal(6L, (await commands.RemoveChannelMemberAsync(pc, bob, carol, Ct)).Value!.MembersRev);
        Assert.Equal(ConversationOutcomeStatus.Ok, (await commands.RemoveChannelMemberAsync(pc, bob, dave, Ct)).Status);

        // P15 (a) holds for the team owner too, even as a channel member.
        await commands.AddChannelMembersAsync(pc, bob, [alice], false, Ct);
        Assert.Equal(ConversationOutcomeStatus.Forbidden, (await commands.RemoveChannelMemberAsync(pc, alice, bob, Ct)).Status);

        void AssertRoleHints(long membersRev)
        {
            List<ChatEvent> events = _events.Take();
            Assert.Equal(2, events.Count);
            MembershipChangedEvent all = Assert.IsType<MembershipChangedEvent>(events[0]);
            Assert.Equal((pc, membersRev, 0, 0), (all.ConversationId, all.MembersRev, all.AddedUserIds.Count, all.RemovedUserIds.Count));
            ConversationUpdatedEvent own = Assert.IsType<ConversationUpdatedEvent>(events[1]);
            Assert.Equal((pc, ConversationUpdateScope.OneMember, (Guid?)carol), (own.ConversationId, own.Scope, own.UserId));
        }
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
        var actor = new ModerationActor(admin, "192.0.2.10");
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
        Assert.Equal(TeamOutcomeStatus.Forbidden, (await moderation.SetChannelArchivedAsync(actor, team.GeneralChannelId, true, Ct)).Status);
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.SetChannelArchivedAsync(actor, pc, true, Ct)).Status);
        Assert.Equal(TeamOutcomeStatus.NoChange, (await moderation.SetChannelArchivedAsync(actor, pc, true, Ct)).Status);
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.SetChannelArchivedAsync(actor, pc, false, Ct)).Status);
        Assert.Equal(2, _events.Take().OfType<ConversationUpdatedEvent>().Count());

        // P20 (c): an owner exists → 403; the team loses its owner (the only other member left first), then the admin assigns one.
        Assert.Equal(TeamOutcomeStatus.Forbidden, (await moderation.AssignTeamOwnerAsync(actor, team.Id, carol, Ct)).Status);
        await commands.RemoveTeamMemberAsync(team.Id, bob, bob, Ct);
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.RemoveTeamMemberAsync(actor, team.Id, alice, Ct)).Status);
        _events.Take();
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.AssignTeamOwnerAsync(actor, team.Id, carol, Ct)).Status);
        IReadOnlyList<ChatEvent> assigned = _events.Take();
        Assert.Equal((team.GeneralChannelId, carol), (assigned.OfType<MembershipChangedEvent>().Single().ConversationId, assigned.OfType<MembershipChangedEvent>().Single().AddedUserIds.Single()));
        Assert.Equal([carol], assigned.OfType<TeamUpdatedEvent>().Single().UserIds);
        Assert.Equal(TeamMemberRole.Owner, (await commands.GetTeamAsync(team.Id, carol, Ct)).Value!.Role);

        // The private channel lost its members with bob; removing a non-member changes nothing and audits nothing.
        Assert.Equal(TeamOutcomeStatus.NoChange, (await moderation.RemoveChannelMemberAsync(actor, pc, carol, Ct)).Status);

        Assert.Equal(
            ["conversation.archive", "conversation.unarchive", "team.member_remove", "team.owner_assign"],
            await AuditActionsAsync(admin));
        Assert.Equal(
            $$"""{"userId":"{{carol:D}}"}""",
            await fixture.ScalarAsync<string>(
                "SELECT data FROM audit_logs WHERE actor_id = @a AND action = 'team.owner_assign';", Ct, new SqlParameter("@a", admin)));

        // P20 (d): every row carries the client address, as M1's admin rows do.
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE actor_id = @a AND (ip_address IS NULL OR ip_address <> N'192.0.2.10');", Ct, new SqlParameter("@a", admin)));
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

    /// <summary>
    /// P20 (as, av, b, l): the administrator removes a channel's stored owner (the heir alone is told), lists the members of
    /// a team and of a public channel but not of a private one, and removes a message in an archived channel, which a
    /// member's delete may not; the audit rows carry the address.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task The_administrator_lists_public_members_removes_an_owner_and_a_message_in_an_archived_channel()
    {
        Guid[] users = await fixture.CreateUsersAsync(4, "adm2-", Ct);
        (Guid alice, Guid bob, Guid carol, Guid admin) = (users[0], users[1], users[2], users[3]);
        var actor = new ModerationActor(admin, "2001:db8::7");
        TeamCommands commands = Commands();
        ITeamModeration moderation = new TeamModeration(fixture.Resolve<ITeamModerationStore>(), new NoMembershipCache(), _events);
        TeamRecord team = (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(Guid.NewGuid(), "Uyeler", null), false, Ct)).Value!.Team!;
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await commands.AddTeamMembersAsync(team.Id, alice, [bob, carol], false, Ct);
        Guid open = (await commands.CreateChannelAsync(team.Id, bob, new CreateChannelInput(Guid.NewGuid(), "Acik", ChannelVisibility.Public, null), false, Ct)).Value!.Id;
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await commands.JoinChannelAsync(open, carol, Ct);
        Guid secret = (await commands.CreateChannelAsync(team.Id, bob, new CreateChannelInput(Guid.NewGuid(), "Gizli", ChannelVisibility.Private, null), false, Ct)).Value!.Id;

        // The team's list with team roles, paged by the canonical id string; a public channel's with stored roles.
        AdminMemberPage first = await moderation.ListMembersAsync(team.Id, null, null, 2, Ct);
        AdminMemberPage rest = await moderation.ListMembersAsync(team.Id, null, first.NextAfterUserId, 2, Ct);
        Assert.Null(rest.NextAfterUserId);
        Assert.Equal(
            new[] { alice, bob, carol }.Select(static u => u.ToString("D")).Order(StringComparer.Ordinal),
            first.Members.Concat(rest.Members).Select(static m => m.UserId.ToString("D")));
        Assert.Equal(TeamMemberRole.Owner, first.Members.Concat(rest.Members).Single(m => m.UserId == alice).TeamRole);
        AdminMemberPage channel = await moderation.ListMembersAsync(team.Id, open, null, 100, Ct);
        Assert.Equal([(bob, ConversationRole.Owner), (carol, ConversationRole.Member)], channel.Members.Select(static m => (m.UserId, m.ChannelRole!.Value)).OrderBy(static m => m.Item2 == ConversationRole.Owner ? 0 : 1));

        // K11 (a): a private channel's list stays closed; a channel of another team, or none, is not found.
        Assert.Equal((AdminMemberListStatus.Private, 0), Shape(await moderation.ListMembersAsync(team.Id, secret, null, 100, Ct)));
        Assert.Equal((AdminMemberListStatus.NotFound, 0), Shape(await moderation.ListMembersAsync(Guid.NewGuid(), null, null, 100, Ct)));
        Assert.Equal((AdminMemberListStatus.NotFound, 0), Shape(await moderation.ListMembersAsync(team.Id, Guid.NewGuid(), null, 100, Ct)));

        // P20 (av, as): the stored owner goes; carol, the oldest remaining member, inherits and alone gets the hint.
        _events.Take();
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.RemoveChannelMemberAsync(actor, open, bob, Ct)).Status);
        IReadOnlyList<ChatEvent> removed = _events.Take();
        Assert.Equal((open, bob), (Assert.Single(removed.OfType<MembershipChangedEvent>()).ConversationId, removed.OfType<MembershipChangedEvent>().Single().RemovedUserIds.Single()));
        ConversationUpdatedEvent heir = Assert.Single(removed.OfType<ConversationUpdatedEvent>());
        Assert.Equal((open, ConversationUpdateScope.OneMember, (Guid?)carol), (heir.ConversationId, heir.Scope, heir.UserId));
        Assert.Equal(carol, (await commands.ListChannelsAsync(team.Id, alice, true, 100, null, Ct)).Value!.Channels.Single(c => c.Id == open).OwnerId);

        // P20 (l): in an archived channel a member's delete is refused, the administrator's removal is not.
        IChatMessageWriter writer = fixture.Resolve<IChatMessageWriter>();
        ChatMessageRecord sent = (await writer.AppendAsync(new ChatAppendRequest(open, carol, Guid.NewGuid(), "kaldirilacak", null), Ct)).Message!;
        Assert.Equal(TeamOutcomeStatus.Changed, (await moderation.SetChannelArchivedAsync(actor, open, true, Ct)).Status);
        var memberDelete = new MessageDeleteRequest(open, sent.Id, carol, AllowOwn: true, ConversationRoleRequirement.Nobody);
        Assert.Equal(DeleteStatus.Archived, (await writer.DeleteAsync(memberDelete, Ct)).Status);
        DeleteResult removal = await writer.DeleteAsync(
            new MessageDeleteRequest(open, sent.Id, admin, AllowOwn: true, ConversationRoleRequirement.Nobody, ByOrgAdmin: true, ActorAddress: actor.IpAddress), Ct);
        Assert.Equal(DeleteStatus.Deleted, removal.Status);
        Assert.Equal(admin, await fixture.ScalarAsync<Guid>(
            "SELECT deleted_by FROM messages WHERE conversation_id = @c AND seq = @s;", Ct, new SqlParameter("@c", open), new SqlParameter("@s", sent.Seq)));

        // Every row of this administrator carries the address; the message row carries no text of the message.
        Assert.Equal(
            ["conversation.member_remove", "conversation.archive", "message.moderator_delete"],
            await AuditActionsAsync(admin));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE actor_id = @a AND (ip_address IS NULL OR ip_address <> N'2001:db8::7' OR data LIKE N'%kaldirilacak%');", Ct, new SqlParameter("@a", admin)));
    }

    /// <summary>
    /// P20 (au): the team's creation key lives on General's row, in the key space of groups and channels; a key the creator
    /// used for something else answers 404 for a team, a channel and a group alike; the slug carries the team's id only.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_creation_key_names_one_thing_and_the_slug_carries_nothing_of_the_creator()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "key-", Ct);
        (Guid alice, Guid bob) = (users[0], users[1]);
        TeamCommands commands = Commands();
        IConversationWriter conversations = fixture.Resolve<IConversationWriter>();
        Guid teamKey = Guid.NewGuid();

        TeamRecord team = (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(teamKey, "Anahtar", null), false, Ct)).Value!.Team!;
        Assert.Equal(team.Id.ToString("D"), await fixture.ScalarAsync<string>("SELECT slug FROM teams WHERE id = @t;", Ct, new SqlParameter("@t", team.Id)));
        Assert.Equal(teamKey, await fixture.ScalarAsync<Guid>("SELECT create_request_id FROM conversations WHERE id = @g;", Ct, new SqlParameter("@g", team.GeneralChannelId)));
        Assert.Equal((ConversationOutcomeStatus.Existing, team.Id), Created(await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(teamKey, "Baska", null), false, Ct)));

        // The team's key is not a channel's nor a group's; another creator's same key is its own.
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.CreateChannelAsync(team.Id, alice, new CreateChannelInput(teamKey, "Kanal", ChannelVisibility.Public, null), false, Ct)).Status);
        Assert.Equal(CreateStatus.CreatorNotMember, (await conversations.CreateGroupAsync(new GroupCreateRequest(alice, teamKey, [bob], "g"), Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.Created, (await commands.CreateTeamAsync(Principal(bob), new CreateTeamInput(teamKey, "Bobun", null), false, Ct)).Status);

        // A channel's key and a group's key are not a team's.
        Guid channelKey = Guid.NewGuid();
        Assert.Equal(ConversationOutcomeStatus.Created, (await commands.CreateChannelAsync(team.Id, alice, new CreateChannelInput(channelKey, "Kanal", ChannelVisibility.Public, null), false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(channelKey, "x", null), false, Ct)).Status);
        Guid groupKey = Guid.NewGuid();
        Assert.Equal(CreateStatus.Created, (await conversations.CreateGroupAsync(new GroupCreateRequest(alice, groupKey, [bob], "g"), Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(groupKey, "x", null), false, Ct)).Status);
        Assert.Equal(ConversationOutcomeStatus.NotFound, (await commands.CreateChannelAsync(team.Id, alice, new CreateChannelInput(groupKey, "x", ChannelVisibility.Public, null), false, Ct)).Status);
    }

    /// <summary>P20 (at): a description and a topic of 1,000 code points outside the BMP (2,000 UTF-16 units) are stored whole.</summary>
    [RequiresSqlServerFact]
    public async Task A_description_and_a_topic_hold_the_protocols_thousand_code_points()
    {
        Guid alice = (await fixture.CreateUsersAsync(1, "text-", Ct))[0];
        TeamCommands commands = Commands();
        string astral = string.Concat(Enumerable.Repeat("\U0001F600", 1_000));

        TeamOutcome<TeamCreateResult> created = await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(Guid.NewGuid(), "Uzun", astral), false, Ct);
        Assert.Equal((ConversationOutcomeStatus.Created, astral), (created.Status, created.Value!.Team!.Description));
        Guid channel = (await commands.CreateChannelAsync(created.Value.Team.Id, alice, new CreateChannelInput(Guid.NewGuid(), "Uzun", ChannelVisibility.Public, astral), false, Ct)).Value!.Id;
        Assert.Equal(astral, await fixture.ScalarAsync<string>("SELECT topic FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", channel)));
        Assert.Equal(ConversationOutcomeStatus.LimitExceeded, (await commands.UpdateChannelAsync(channel, alice, new ChannelPatch(null, astral + "x", null), false, Ct)).Status);
    }

    /// <summary>
    /// P20 (ak), K6: the member count kept by the team and group writes is the one the send's mention of everyone is judged
    /// by: members added and removed through both paths move a plain member across the threshold and back.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_mention_of_everyone_is_judged_by_the_member_count_the_membership_writes_keep()
    {
        Guid[] users = await fixture.CreateUsersAsync(4, "every-", Ct);
        (Guid alice, Guid bob, Guid carol, Guid dave) = (users[0], users[1], users[2], users[3]);
        TeamCommands commands = Commands();
        IConversationWriter conversations = fixture.Resolve<IConversationWriter>();
        IChatMessageWriter writer = fixture.Resolve<IChatMessageWriter>();
        var rule = new EveryoneMentionRule(2, Rules().RequiredRoles(ConversationAction.MentionEveryone));
        Task<AppendStatus> Everyone(Guid conversation, Guid sender) => writer
            .AppendAsync(new ChatAppendRequest(conversation, sender, Guid.NewGuid(), "<@everyone>", null, Mentions: new MessageMentions([], Everyone: true), Everyone: rule), Ct)
            .ContinueWith(static t => t.Result.Status, Ct, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // The team path: General follows the team (K4 b).
        TeamRecord team = (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(Guid.NewGuid(), "Herkes", null), false, Ct)).Value!.Team!;
        (Guid teamId, Guid general) = (team.Id, team.GeneralChannelId);
        await commands.AddTeamMembersAsync(teamId, alice, [bob, carol], false, Ct);
        Assert.Equal(AppendStatus.EveryoneNotAllowed, await Everyone(general, bob));
        await commands.RemoveTeamMemberAsync(teamId, alice, carol, Ct);
        Assert.Equal(AppendStatus.Appended, await Everyone(general, bob));
        await commands.AddTeamMembersAsync(teamId, alice, [dave], false, Ct);
        Assert.Equal(AppendStatus.EveryoneNotAllowed, await Everyone(general, bob));

        // The group path (M2's writes keep the same column).
        Guid group = (await conversations.CreateGroupAsync(new GroupCreateRequest(alice, Guid.NewGuid(), [bob], "g"), Ct)).Conversation!.Id;
        Assert.Equal(AppendStatus.Appended, await Everyone(group, bob));
        await conversations.AddMembersAsync(group, alice, [carol], false, 100, Ct);
        Assert.Equal(AppendStatus.EveryoneNotAllowed, await Everyone(group, bob));
        await conversations.RemoveMemberAsync(group, carol, carol, Ct);
        Assert.Equal(AppendStatus.Appended, await Everyone(group, bob));

        foreach (Guid conversation in new[] { general, group })
        {
            Assert.Equal(
                await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM conversation_members WHERE conversation_id = @c;", Ct, new SqlParameter("@c", conversation)),
                await fixture.ScalarAsync<int>("SELECT member_count FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversation)));
        }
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

    private static (AdminMemberListStatus, int) Shape(AdminMemberPage page) => (page.Status, page.Members.Count);

    private static (ConversationOutcomeStatus, Guid) Created(TeamOutcome<TeamCreateResult> outcome) => (outcome.Status, outcome.Value!.Team!.Id);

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
