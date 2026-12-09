using Xunit.Abstractions;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Search;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The pinned access paths of docs/data-model.md "Erişim yolları" (P20 (fu)): on a skewed population, each pinned read
/// runs first for the caller it is cheapest to compile for badly and then twice for the other one, with the database's
/// plan cache emptied before each order, and the logical reads of the other caller's second run of that plan (the
/// server's own counter for the statement, on this database; its first run is shown, not judged) stay under a bound a
/// scan cannot meet. A reading over the bound is taken again (SQL Server short of memory reads too much for a while on
/// any plan); an order fails as a bad plan only when it is over the bound in every measured take, and every take's
/// readings are in the output. A plan left to the optimizer fails here: a plan
/// compiled for the heavy member scans <c>conversations</c> (or <c>teams</c>) for the ordinary one, and the replay's rev
/// stream walks a large conversation along its clustered key.
/// </summary>
public sealed class PlanStabilityTests(SkewedPlanPopulation population, ITestOutputHelper output) : IClassFixture<SkewedPlanPopulation>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task Search_scope_read_follows_the_callers_memberships_whoever_compiled_it()
    {
        ISearchScopeReader reader = population.Fixture.Resolve<ISearchScopeReader>();
        const string Statement = "%SELECT TOP (@take) cm.conversation_id, cm.visible_from_seq, c.last_seq%";

        await population.AssertBothOrdersAsync(
            output,
            Statement,
            () => reader.ReadScopesAsync(population.Heavy, null, SearchOptions.MaxScopes, Ct),
            () => reader.ReadScopesAsync(population.Ordinary, null, SearchOptions.MaxScopes, Ct),
            SkewedPlanPopulation.HeavyMemberships,
            SkewedPlanPopulation.OrdinaryMemberships);
    }

    [RequiresSqlServerFact]
    public async Task Sync_read_follows_the_callers_memberships_whoever_compiled_it()
    {
        IConversationReader reader = population.Fixture.Resolve<IConversationReader>();
        const string Statement = "%cm.notify_level%WHERE cm.user_id = @user_id%";

        await population.AssertBothOrdersAsync(
            output,
            Statement,
            () => reader.ReadSyncAsync(population.Heavy, Ct),
            () => reader.ReadSyncAsync(population.Ordinary, Ct),
            SkewedPlanPopulation.HeavyMemberships,
            SkewedPlanPopulation.OrdinaryMemberships);
    }

    [RequiresSqlServerFact]
    public async Task Team_list_follows_the_callers_teams_whoever_compiled_it()
    {
        ITeamStore store = population.Fixture.Resolve<ITeamStore>();
        const string Statement = "%FROM dbo.team_members AS m%WHERE m.user_id = @user_id%";

        await population.AssertBothOrdersAsync(
            output,
            Statement,
            () => store.ListTeamsAsync(population.Heavy, Ct),
            () => store.ListTeamsAsync(population.Ordinary, Ct),
            SkewedPlanPopulation.HeavyTeams,
            SkewedPlanPopulation.OrdinaryTeams);
    }

    [RequiresSqlServerFact]
    public async Task Replay_rev_stream_seeks_the_rev_index_in_a_large_conversation()
    {
        IDeliveryReader reader = population.Fixture.Resolve<IDeliveryReader>();
        const string Statement = "%FROM OPENJSON(@reads)%";

        // One changed row above the client's rev in each conversation: the large one (BigMessages rows) and a small one.
        Task Read(Guid conversation, long lastSeq) =>
            reader.ReadReplayAsync(population.Ordinary, [new ReplayRead(conversation, lastSeq, null, 1, null, 500)], Ct);

        await population.AssertBothOrdersAsync(
            output,
            Statement,
            () => Read(population.Big, SkewedPlanPopulation.BigMessages),
            () => Read(population.Small, SkewedPlanPopulation.SmallMessages),
            heavyRows: 1,
            ordinaryRows: 1);

        IReadOnlyList<ReplayReadResult> big = await reader.ReadReplayAsync(
            population.Ordinary, [new ReplayRead(population.Big, SkewedPlanPopulation.BigMessages, null, 1, null, 500)], Ct);
        Assert.Equal(SkewedPlanPopulation.BigMessages, Assert.Single(Assert.Single(big).Changed).Seq);
    }

    [RequiresSqlServerFact]
    public async Task Changes_page_seeks_the_rev_index_in_a_large_conversation()
    {
        IConversationReader reader = population.Fixture.Resolve<IConversationReader>();
        const string Statement = "%SELECT s.last_rev, s.visible_from_seq%";

        // The same shape as the replay's rev stream: one changed row above since_rev in the large and in the small one.
        Task Read(Guid conversation) => reader.ReadChangesAsync(conversation, population.Ordinary, 1, 50, Ct);

        await population.AssertBothOrdersAsync(
            output,
            Statement,
            () => Read(population.Big),
            () => Read(population.Small),
            heavyRows: 1,
            ordinaryRows: 1);

        ChangesPage? big = await reader.ReadChangesAsync(population.Big, population.Ordinary, 1, 50, Ct);
        Assert.NotNull(big);
        Assert.Equal(SkewedPlanPopulation.BigMessages, Assert.Single(big.Changes).Seq);
    }

    [RequiresSqlServerFact]
    public async Task Reaction_users_find_the_message_by_its_id_whoever_compiled_it()
    {
        IConversationReader reader = population.Fixture.Resolve<IConversationReader>();
        const string Statement = "%FROM dbo.reactions AS r%";

        // Compiled for the small conversation, an unpinned plan finds the message by walking the large one's messages.
        await population.AssertBothOrdersAsync(
            output,
            Statement,
            () => reader.ReadReactionUsersAsync(population.Big, population.Ordinary, population.BigTopMessage, "x", null, 10, Ct),
            () => reader.ReadReactionUsersAsync(population.Small, population.Ordinary, population.SmallTopMessage, "x", null, 10, Ct),
            heavyRows: 11,
            ordinaryRows: 1);

        ReactionUsersPage? big = await reader.ReadReactionUsersAsync(population.Big, population.Ordinary, population.BigTopMessage, "x", null, 10, Ct);
        Assert.NotNull(big);
        Assert.Equal(10, big.UserIds.Count);
    }

    [RequiresSqlServerFact]
    public async Task Channel_list_seeks_the_team_index_whoever_compiled_it()
    {
        ITeamStore store = population.Fixture.Resolve<ITeamStore>();
        const string Statement = "%SELECT c.id, c.title, CONVERT(bit%";

        // Compiled for a team with many channels, an unpinned plan scans conversations for every team.
        await population.AssertBothOrdersAsync(
            output,
            Statement,
            () => store.ListChannelsAsync(population.BigTeam, population.Heavy, null, 50, Ct),
            () => store.ListChannelsAsync(population.SmallTeam, population.Heavy, null, 50, Ct),
            SkewedPlanPopulation.BigTeamChannels,
            1);

        ChannelPage? small = await store.ListChannelsAsync(population.SmallTeam, population.Heavy, null, 50, Ct);
        Assert.NotNull(small);
        Assert.Single(small.Channels);
    }
}
