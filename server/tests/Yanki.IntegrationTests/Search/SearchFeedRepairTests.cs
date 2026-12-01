using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.IntegrationTests.Data;
using Yanki.Search.Feed;
using Yanki.Search.Rebuild;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// The feed against a real database and an in-memory index (T9): a row committed after the settled cursor passed its id
/// is found by the gapless seq and indexed by the repair path, including a conversation's last message (tail audit).
/// Its own database: no other test's rows move the settled cursor.
/// </summary>
public sealed class SearchFeedRepairTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task A_message_committed_behind_the_cursor_is_found_and_indexed_by_the_repair_path()
    {
        (SearchFeed feed, FakeIndexHandle index, DateTimeOffset t) = await FeedTestKit.StartAsync(fixture);
        Guid c = await fixture.CreateConversationAsync(CancellationToken.None);
        Guid d = await fixture.CreateConversationAsync(CancellationToken.None);
        Guid e = await fixture.CreateConversationAsync(CancellationToken.None);

        Guid c1 = SearchSqlKit.IdAt(t.AddSeconds(1));
        Guid d1 = SearchSqlKit.IdAt(t.AddSeconds(10));
        Guid e1 = SearchSqlKit.IdAt(t.AddSeconds(12));
        await SearchSqlKit.InsertMessageAsync(fixture, c, 1, c1, "c one");
        await SearchSqlKit.InsertMessageAsync(fixture, d, 1, d1, "d one");
        await SearchSqlKit.InsertMessageAsync(fixture, e, 1, e1, "e one");
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        Assert.True(index.Live.ContainsKey(c1) && index.Live.ContainsKey(d1) && index.Live.ContainsKey(e1));

        // Committed now, with ids the settled cursor (at e1) already passed: the window cannot see them.
        Guid c2 = SearchSqlKit.IdAt(t.AddSeconds(5));
        Guid e2 = SearchSqlKit.IdAt(t.AddSeconds(11));
        await SearchSqlKit.InsertMessageAsync(fixture, c, 2, c2, "c two, late");
        await SearchSqlKit.InsertMessageAsync(fixture, e, 2, e2, "e two, late and last");

        // c3 reveals the hole at seq 2; e has no later message, the tail audit compares last_seq. f's seq 2 has no row at
        // all (as if it were gone): the repair writes a seq placeholder for it (P20 (es)).
        Guid c3 = SearchSqlKit.IdAt(t.AddSeconds(20));
        await SearchSqlKit.InsertMessageAsync(fixture, c, 3, c3, "c three");
        Guid f = await fixture.CreateConversationAsync(CancellationToken.None);
        await SearchSqlKit.InsertMessageAsync(fixture, f, 1, SearchSqlKit.IdAt(t.AddSeconds(21)), "f one");
        await SearchSqlKit.InsertMessageAsync(fixture, f, 3, SearchSqlKit.IdAt(t.AddSeconds(22)), "f three");
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        Assert.True(index.Live.ContainsKey(c3));
        Assert.False(index.Live.ContainsKey(c2));

        // A margin for commits and one for the id clock later, the gaps are due.
        await Task.Delay(3 * FeedTestKit.Margin);
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        await Task.Delay(3 * FeedTestKit.Margin);
        await FeedTestKit.PollUntilCaughtUpAsync(feed);

        Assert.True(index.Live.ContainsKey(c2));
        Assert.True(index.Live.ContainsKey(e2));
        Assert.Equal(2, feed.Repaired);
        Assert.Equal(1, feed.SeqPlaceholders);
        Assert.Equal(8, Assert.Single(index.DeletedOrder).Version); // the derived key, never a message id (a UUIDv7)
        Assert.Equal(0, feed.OpenGapCount);
    }
}

/// <summary>
/// The recheck read (P20 (et)): a row that commits after a later id was read eagerly is applied once its id is the recheck
/// margin behind SQL Server's clock, long before the settle read's margin, and the settle read does not apply it again.
/// Its own database.
/// </summary>
public sealed class SearchFeedRecheckTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task A_row_committed_behind_the_eager_cursor_is_applied_by_the_recheck_once()
    {
        DateTimeOffset now = await SearchSqlKit.SqlNowAsync(fixture);
        var index = (FakeIndexHandle)await new FakeIndexEngine().OpenAsync(Path.Combine(Path.GetTempPath(), "yanki-search-test-" + Guid.NewGuid().ToString("N")), CancellationToken.None);
        Directory.Delete(index.Directory);
        var settings = new SearchFeedSettings(TimeSpan.FromSeconds(3), 1_000) { RecheckMargin = TimeSpan.FromMilliseconds(300), StartReplay = TimeSpan.Zero };
        var feed = new SearchFeed(index, fixture.Resolve<ISearchFeedReader>(), fixture.Resolve<ISearchNodeSql>(), settings, new SearchFeedPosition(SearchRebuilder.LargestIdAt(now.UtcDateTime.AddSeconds(-1)), await SearchSqlKit.MaxChangeIdAsync(fixture)), TimeProvider.System);
        Guid c = await fixture.CreateConversationAsync(CancellationToken.None);
        Guid d = await fixture.CreateConversationAsync(CancellationToken.None);

        // d1 is read eagerly; c1's id is older but its row commits only afterwards (a send whose commit came late).
        now = await SearchSqlKit.SqlNowAsync(fixture);
        Guid c1 = SearchSqlKit.IdAt(now.AddMilliseconds(-100));
        Guid d1 = SearchSqlKit.IdAt(now);
        await SearchSqlKit.InsertMessageAsync(fixture, d, 1, d1, "d one");
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        Assert.True(index.Live.ContainsKey(d1));
        await SearchSqlKit.InsertMessageAsync(fixture, c, 1, c1, "c one, late");

        // The eager cursor has passed it: a recheck margin later the recheck read applies it; the settle read, a margin later still, passes it without applying it again.
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        Assert.True(index.Live.ContainsKey(c1));
        Assert.Equal(1, feed.RecheckFound);
        await Task.Delay(TimeSpan.FromSeconds(4));
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        Assert.Equal(0, feed.SettleFound);
        Assert.Equal(1, index.AppliedOrder.Count(id => id == c1));
        Assert.Equal(1, index.AppliedOrder.Count(id => id == d1));
    }
}

/// <summary>
/// A restart (T9: nothing lost across it): the new feed replays the window behind its committed cursor and so learns each
/// recently active conversation's highest seq; a message committed late around the restart is still found. Its own database.
/// </summary>
public sealed class SearchFeedRestartTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task After_a_restart_a_message_committed_behind_the_cursor_is_still_found()
    {
        (SearchFeed feed, FakeIndexHandle index, DateTimeOffset t) = await FeedTestKit.StartAsync(fixture);
        Guid c = await fixture.CreateConversationAsync(CancellationToken.None);
        Guid d = await fixture.CreateConversationAsync(CancellationToken.None);
        Guid c1 = SearchSqlKit.IdAt(t.AddSeconds(1));
        Guid d1 = SearchSqlKit.IdAt(t.AddSeconds(10));
        await SearchSqlKit.InsertMessageAsync(fixture, c, 1, c1, "c one");
        await SearchSqlKit.InsertMessageAsync(fixture, d, 1, d1, "d one");
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        await feed.CommitAsync(CancellationToken.None);

        // A new process starts from the commit; it replays the window behind the cursor, which teaches its tracker c's highest seq.
        var restarted = new SearchFeed(index, fixture.Resolve<ISearchFeedReader>(), fixture.Resolve<ISearchNodeSql>(), FeedTestKit.Settings, index.CommittedPosition!, TimeProvider.System);
        Guid c2 = SearchSqlKit.IdAt(t.AddSeconds(5)); // behind the cursor (at d1): committed late
        Guid c3 = SearchSqlKit.IdAt(t.AddSeconds(20));
        await SearchSqlKit.InsertMessageAsync(fixture, c, 2, c2, "c two, late");
        await SearchSqlKit.InsertMessageAsync(fixture, c, 3, c3, "c three");
        await FeedTestKit.PollUntilCaughtUpAsync(restarted);

        Assert.True(index.Live.ContainsKey(c3));
        Assert.True(index.Live.ContainsKey(c2));
        // The replay's rows (c1, d1, and c2, whose id is behind the cursor too) are not late rows; c3, an hour old, is
        // settled before any eager read sees it, so it is.
        Assert.Equal(1, restarted.SettleFound);
    }
}

/// <summary>
/// The feed's steady state: an eagerly indexed message is not read again by the settle read, edits and deletions follow,
/// and a restart from the commit loses and duplicates nothing.
/// </summary>
public sealed class SearchFeedEagerTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task Eager_messages_are_indexed_once_and_edits_and_deletions_follow()
    {
        (SearchFeed feed, FakeIndexHandle index, _) = await FeedTestKit.StartAsync(fixture);
        Guid c = await fixture.CreateConversationAsync(CancellationToken.None);
        DateTimeOffset now = await SearchSqlKit.SqlNowAsync(fixture);
        Guid m1 = SearchSqlKit.IdAt(now);
        Guid m2 = SearchSqlKit.IdAt(now.AddMilliseconds(1));
        await SearchSqlKit.InsertMessageAsync(fixture, c, 1, m1, "first");
        await SearchSqlKit.InsertMessageAsync(fixture, c, 2, m2, "second");

        // The eager read indexes them before the margin passes.
        await FeedTestKit.PollUntilCaughtUpAsync(feed);
        Assert.True(index.Live.ContainsKey(m1) && index.Live.ContainsKey(m2));

        await SearchSqlKit.EditAsync(fixture, c, 1, "first, edited");
        await SearchSqlKit.DeleteAsync(fixture, c, 2);
        await Task.Delay(2 * FeedTestKit.Margin);
        await FeedTestKit.PollUntilCaughtUpAsync(feed);

        Assert.Equal("first, edited", index.Live[m1].Body);
        Assert.False(index.Live.ContainsKey(m2));

        // The settle read passed both without reading them again.
        Assert.Equal(2, index.AppliedOrder.Count(id => id == m1)); // the send and the edit
        Assert.Equal(1, index.AppliedOrder.Count(id => id == m2));
        Assert.Equal(m2, feed.Position.MessageId);

        // A new feed from the commit (a restart) loses nothing and duplicates nothing.
        await feed.CommitAsync(CancellationToken.None);
        var restarted = new SearchFeed(index, fixture.Resolve<ISearchFeedReader>(), fixture.Resolve<ISearchNodeSql>(), FeedTestKit.Settings, index.CommittedPosition!, TimeProvider.System);
        await FeedTestKit.PollUntilCaughtUpAsync(restarted);
        Assert.Equal("first, edited", index.Live[m1].Body);
        Assert.False(index.Live.ContainsKey(m2));
    }
}

/// <summary>Shared setup of the feed tests.</summary>
internal static class FeedTestKit
{
    public static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(300);

    public static SearchFeedSettings Settings => new(Margin, 1_000) { AuditInterval = TimeSpan.Zero };

    public static async Task<(SearchFeed Feed, FakeIndexHandle Index, DateTimeOffset T)> StartAsync(YankiDatabaseFixture fixture)
    {
        // Each test reads its own past window: ids an hour old are settled at once.
        DateTimeOffset t = (await SearchSqlKit.SqlNowAsync(fixture)).AddHours(-1);
        var engine = new FakeIndexEngine();
        var index = (FakeIndexHandle)await engine.OpenAsync(Path.Combine(Path.GetTempPath(), "yanki-search-test-" + Guid.NewGuid().ToString("N")), CancellationToken.None);
        Directory.Delete(index.Directory);
        var start = new SearchFeedPosition(SearchRebuilder.LargestIdAt(t.UtcDateTime), await SearchSqlKit.MaxChangeIdAsync(fixture));
        var feed = new SearchFeed(index, fixture.Resolve<ISearchFeedReader>(), fixture.Resolve<ISearchNodeSql>(), Settings, start, TimeProvider.System);
        return (feed, index, t);
    }

    public static async Task PollUntilCaughtUpAsync(SearchFeed feed)
    {
        for (int i = 0; i < 100 && !(await feed.PollAsync(CancellationToken.None)).CaughtUp; i++)
        {
        }
    }
}