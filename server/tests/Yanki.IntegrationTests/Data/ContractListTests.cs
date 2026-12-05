using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.Core.Teams;
using Yanki.Core.Text;
using Yanki.Identity.Authorization;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// M4's carried contract items (docs/m4-plan.md T16) against a real SQL Server, where a flow cannot reach: two writers
/// claiming one folded channel name at the same moment, the group rename's own membership check under the row lock, and
/// <c>joinedAt</c> of a member removed and added again. The wire (409 body, the invisible private channel from both sides,
/// existing pairs, the rename's order and hint) is pinned by the flows <c>m4_channel_name_conflict</c> and
/// <c>m4_group_rename</c> on the SQL-backed host.
/// </summary>
public sealed class ContractListTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>
    /// "Kanal adı tekilliği (T16)": the check is serialized per team, so of two creations of one folded name at the same
    /// moment one is created and the other is 409, and the same holds for a rename racing a creation. At the end no two
    /// channels the team owner sees share a folded title.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Two_writers_claiming_one_folded_name_at_once_leave_it_to_one_channel()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "race-", Ct);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        TeamCommands commands = Commands();
        TeamRecord team = (await commands.CreateTeamAsync(Principal(alice), new CreateTeamInput(Guid.NewGuid(), "Yaris", null), false, Ct)).Value!.Team!;
        await commands.AddTeamMembersAsync(team.Id, alice, [bob, carol], false, Ct);

        const int Rounds = 6;
        for (int round = 0; round < Rounds; round++)
        {
            // Two creations: "Oda n" and "ODA N" fold alike.
            ConversationOutcomeStatus[] created = await Task.WhenAll(
                Task.Run(async () => (await commands.CreateChannelAsync(team.Id, bob, new CreateChannelInput(Guid.NewGuid(), $"Oda {round}", ChannelVisibility.Public, null), false, Ct)).Status),
                Task.Run(async () => (await commands.CreateChannelAsync(team.Id, carol, new CreateChannelInput(Guid.NewGuid(), $"ODA {round}", ChannelVisibility.Public, null), false, Ct)).Status));
            Assert.Equal([ConversationOutcomeStatus.Created, ConversationOutcomeStatus.Conflict], created.Order());

            // A rename and a creation: "Salon n" and "salon n".
            Guid renamed = (await commands.CreateChannelAsync(team.Id, bob, new CreateChannelInput(Guid.NewGuid(), $"Gecici {round}", ChannelVisibility.Public, null), false, Ct)).Value!.Id;
            ConversationOutcomeStatus[] raced = await Task.WhenAll(
                Task.Run(async () => (await commands.UpdateChannelAsync(renamed, bob, new ChannelPatch($"Salon {round}", null, null), false, Ct)).Status),
                Task.Run(async () => (await commands.CreateChannelAsync(team.Id, carol, new CreateChannelInput(Guid.NewGuid(), $"salon {round}", ChannelVisibility.Public, null), false, Ct)).Status));
            Assert.Single(raced, s => s == ConversationOutcomeStatus.Conflict);
            Assert.Single(raced, s => s is ConversationOutcomeStatus.Ok or ConversationOutcomeStatus.Created);
        }

        IReadOnlyList<ChannelRecord> channels = (await commands.ListChannelsAsync(team.Id, alice, true, 200, null, Ct)).Value!.Channels;
        List<string> folded = channels.Where(c => !c.General).Select(c => NameFolding.Fold(c.Title!)).ToList();
        Assert.InRange(folded.Count, Rounds * 2, Rounds * 3);
        Assert.Equal(folded.Count, folded.Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// "Grup adı (T16)": the writer checks membership again under the conversation row lock, so a caller who is not a
    /// member (here: never was; in the product: removed after the command's read) renames nothing; a member's rename moves
    /// no counter.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_group_rename_by_a_non_member_writes_nothing()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "gren-", Ct);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        IConversationWriter writer = fixture.Resolve<IConversationWriter>();
        SyncConversationRecord group = (await writer.CreateGroupAsync(new GroupCreateRequest(alice, Guid.NewGuid(), [bob], "Ekip"), Ct)).Conversation!;

        GroupRenameResult refused = await writer.RenameGroupAsync(group.Id, carol, "Benim", Ct);
        Assert.Equal((MemberChangeStatus.NotMember, (SyncConversationRecord?)null), (refused.Status, refused.Conversation));
        Assert.Equal("Ekip", await TitleAsync(group.Id));

        GroupRenameResult renamed = await writer.RenameGroupAsync(group.Id, bob, "Yeni", Ct);
        Assert.Equal((MemberChangeStatus.Changed, "Yeni", group.MembersRev, group.LastRev), (renamed.Status, renamed.Conversation!.Title, renamed.Conversation.MembersRev, renamed.Conversation.LastRev));
        Assert.Equal(MemberChangeStatus.NoChange, (await writer.RenameGroupAsync(group.Id, alice, "Yeni", Ct)).Status);
    }

    /// <summary>"<c>/sync</c> satırının M4 alanı (T16)": a member removed and added again has the time of the new membership.</summary>
    [RequiresSqlServerFact]
    public async Task Joined_at_is_the_start_of_the_current_membership()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "join-", Ct);
        (Guid alice, Guid bob) = (users[0], users[1]);
        IConversationWriter writer = fixture.Resolve<IConversationWriter>();
        IConversationReader reader = fixture.Resolve<IConversationReader>();

        Guid group = (await writer.CreateGroupAsync(new GroupCreateRequest(alice, Guid.NewGuid(), [bob], null), Ct)).Conversation!.Id;
        DateTime first = await JoinedAtAsync(reader, group, bob);

        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        await writer.RemoveMemberAsync(group, alice, bob, Ct);
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        DateTime readded = fixture.Clock.GetUtcNow().UtcDateTime;
        await writer.AddMembersAsync(group, alice, [bob], false, 100, Ct);

        DateTime second = await JoinedAtAsync(reader, group, bob);
        Assert.Equal(DateTimeKind.Utc, second.Kind);
        Assert.InRange(second - first, TimeSpan.FromMinutes(10) - TimeSpan.FromMilliseconds(2), TimeSpan.FromMinutes(10) + TimeSpan.FromMilliseconds(2));
        Assert.InRange(second, readded.AddMilliseconds(-2), readded.AddMilliseconds(2));
    }

    private static async Task<DateTime> JoinedAtAsync(IConversationReader reader, Guid conversation, Guid user) =>
        (await reader.ReadSyncAsync(user, Ct)).Single(r => r.Id == conversation).JoinedAt
        ?? throw new InvalidOperationException("The sync row carries no joinedAt.");

    private async Task<string?> TitleAsync(Guid conversation) =>
        await fixture.ScalarAsync<string>("SELECT title FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversation));

    private TeamCommands Commands()
    {
        var memberships = new NoMembershipCache();
        return new TeamCommands(
            fixture.Resolve<ITeamStore>(),
            fixture.Resolve<ITeamAccessReader>(),
            fixture.Resolve<IConversationReader>(),
            memberships,
            new NoEvents(),
            new Authz(new NoOrgAdmins(), memberships),
            new ChatBudgets(Options.Create(new ChatOptions { ConversationCreatesPerMinute = 100_000, ConversationCreateBurst = 100_000 }), TimeProvider.System),
            new TeamManagementBudget(Options.Create(new TeamsOptions { ManagementWritesPerMinute = 100_000, ManagementBurst = 100_000 }), TimeProvider.System),
            Options.Create(new TeamsOptions()),
            Options.Create(new ChatOptions()));
    }

    private static SessionPrincipal Principal(Guid userId) => new(Guid.NewGuid(), userId, "corp.example", null, "user", IsOrgAdmin: false);

    private sealed class NoEvents : IChatEventSink
    {
        public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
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
