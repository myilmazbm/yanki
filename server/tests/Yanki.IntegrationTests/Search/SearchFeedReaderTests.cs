using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.IntegrationTests.Data;
using Yanki.Search.Rebuild;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// The feed's SQL against a real database (T9, docs/data-model.md <c>message_changes</c>): the change cursor never passes
/// an in-flight change, passes a rolled-back id only once the row after it is older than the margin, and the new-message
/// window is bounded by SQL Server's clock.
/// </summary>
public sealed class SearchFeedReaderTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(5);

    [RequiresSqlServerFact]
    public async Task The_change_cursor_waits_for_an_in_flight_change_and_passes_a_rolled_back_id_after_the_margin()
    {
        var reader = fixture.Resolve<ISearchFeedReader>();
        Guid conversation = await fixture.CreateConversationAsync(CancellationToken.None);
        DateTimeOffset now = await SearchSqlKit.SqlNowAsync(fixture);
        for (int seq = 1; seq <= 3; seq++)
        {
            await SearchSqlKit.InsertMessageAsync(fixture, conversation, seq, SearchSqlKit.IdAt(now.AddSeconds(-60 + seq)), "body " + seq);
        }

        long start = await SearchSqlKit.MaxChangeIdAsync(fixture);

        // An edit still in its transaction holds the smaller id; a later one commits first.
        await using (var connection = await fixture.OpenAsync(CancellationToken.None))
        await using (var transaction = (Microsoft.Data.SqlClient.SqlTransaction)await connection.BeginTransactionAsync())
        {
            long inFlight = await SearchSqlKit.InsertChangeAsync(fixture, conversation, 1, TimeSpan.Zero, connection, transaction);
            long committed = await SearchSqlKit.InsertChangeAsync(fixture, conversation, 2, TimeSpan.Zero);
            Assert.True(committed > inFlight);

            // The cursor waits; the committed change past the gap is already returned (its state is applied at once).
            SearchChangePage blocked = await reader.ReadChangesAsync(start, Margin, 100, CancellationToken.None);
            Assert.Equal(start, blocked.LastChangeId);
            Assert.Equal([2L], blocked.Upserts.Where(document => document.ConversationId == conversation).Select(document => document.Seq));

            await transaction.CommitAsync();
            SearchChangePage both = await reader.ReadChangesAsync(start, Margin, 100, CancellationToken.None);
            Assert.Equal(committed, both.LastChangeId);
            Assert.Equal(2, both.Upserts.Count(document => document.ConversationId == conversation));
            start = both.LastChangeId;
        }

        // A rolled-back insert leaves a permanent hole in the identity.
        await using (var connection = await fixture.OpenAsync(CancellationToken.None))
        await using (var transaction = (Microsoft.Data.SqlClient.SqlTransaction)await connection.BeginTransactionAsync())
        {
            await SearchSqlKit.InsertChangeAsync(fixture, conversation, 3, TimeSpan.Zero, connection, transaction);
            await transaction.RollbackAsync();
        }

        long after = await SearchSqlKit.InsertChangeAsync(fixture, conversation, 3, TimeSpan.Zero);
        SearchChangePage waiting = await reader.ReadChangesAsync(start, Margin, 100, CancellationToken.None);
        Assert.Equal(start, waiting.LastChangeId);
        Assert.Contains(waiting.Upserts, document => document.ConversationId == conversation && document.Seq == 3);

        // Once the row after the hole is older than the margin, the hole counts as rolled back.
        await fixture.ScalarAsync<int>(
            "UPDATE dbo.message_changes SET changed_at = DATEADD(second, -10, changed_at) WHERE id = @id; SELECT @@ROWCOUNT;",
            CancellationToken.None,
            new Microsoft.Data.SqlClient.SqlParameter("@id", after));
        SearchChangePage passed = await reader.ReadChangesAsync(start, Margin, 100, CancellationToken.None);
        Assert.Equal(after, passed.LastChangeId);
        Assert.Contains(passed.Upserts, document => document.ConversationId == conversation && document.Seq == 3);
    }

    [RequiresSqlServerFact]
    public async Task The_new_message_window_is_bounded_by_the_sql_clock_and_reports_deleted_messages_as_deletions()
    {
        var reader = fixture.Resolve<ISearchFeedReader>();
        var sql = fixture.Resolve<ISearchNodeSql>();
        Guid conversation = await fixture.CreateConversationAsync(CancellationToken.None);
        DateTimeOffset now = await SearchSqlKit.SqlNowAsync(fixture);
        Guid old = SearchSqlKit.IdAt(now.AddSeconds(-60));
        Guid deleted = SearchSqlKit.IdAt(now.AddSeconds(-50));
        Guid fresh = SearchSqlKit.IdAt(now);
        await SearchSqlKit.InsertMessageAsync(fixture, conversation, 1, old, "old");
        await SearchSqlKit.InsertMessageAsync(fixture, conversation, 2, deleted, "deleted");
        await SearchSqlKit.InsertMessageAsync(fixture, conversation, 3, fresh, "fresh");
        await SearchSqlKit.DeleteAsync(fixture, conversation, 2);
        Guid after = SearchRebuilder.LargestIdAt(now.AddSeconds(-70).UtcDateTime);

        SettledKeysPage settled = await sql.ReadSettledKeysAsync(after, TimeSpan.FromSeconds(30), 1_000, CancellationToken.None);
        Assert.Equal([1L, 2L], settled.Keys.Where(key => key.ConversationId == conversation).Select(key => key.Seq));
        Assert.True(settled.ReadAt >= settled.BoundNow);

        SearchFeedPage eager = await reader.ReadNewMessagesAsync(after, TimeSpan.Zero, 1_000, CancellationToken.None);
        Assert.Equal([old, fresh], eager.Documents.Where(document => document.ConversationId == conversation).Select(document => document.MessageId));
        SearchDeletion deletion = Assert.Single(eager.Deletions, d => d.MessageId == deleted);
        Assert.Equal((conversation, 2L), (deletion.ConversationId, deletion.Seq));

        IReadOnlyList<SearchRow> rows = await sql.ReadMessagesAsync([new SeqRange(conversation, 1, 5)], CancellationToken.None);
        Assert.Equal([false, true, false], rows.Select(row => row.Deleted));
    }

    /// <summary>
    /// M4 (m4-search-files): every feed read carries a live file message's attachments (name, type, size, in position
    /// order) and nothing for a text message; an edit's change row brings them again; a deleted file message is a deletion.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Every_read_carries_a_file_messages_attachments_and_a_deletion_carries_none()
    {
        var reader = fixture.Resolve<ISearchFeedReader>();
        Guid[] users = await fixture.CreateUsersAsync(1, $"feedfiles-{Guid.NewGuid():N}-", CancellationToken.None);
        Guid conversation = await SearchSeed.GroupAsync(fixture, users[0]);
        DateTime now = fixture.Clock.GetUtcNow().UtcDateTime;
        Guid[] files = await FileMessageSeed.InsertAsync(
            fixture.ConnectionString,
            now,
            CancellationToken.None,
            new FileMessageSeed.Row(conversation, users[0]) { Name = "rapor_2024.final.xlsx", MediaType = "application/vnd.ms-excel", Size = 5_000_000_000 },
            new FileMessageSeed.Row(conversation, users[0]) { Name = "ek.pdf", Size = 7 });
        (Guid text, _) = await SearchSeed.SendAsync(fixture, conversation, users[0], "metin");
        AppendResult sent = await fixture.Resolve<IChatMessageWriter>().AppendAsync(
            new ChatAppendRequest(conversation, users[0], Guid.NewGuid(), string.Empty, null, AttachmentIds: files), CancellationToken.None);
        Guid file = sent.Message!.Id;
        Guid after = SearchRebuilder.LargestIdAt(UuidV7.TimeOf(text).UtcDateTime.AddMilliseconds(-1));
        SearchAttachment[] expected =
        [
            new("rapor_2024.final.xlsx", "application/vnd.ms-excel", 5_000_000_000),
            new("ek.pdf", "application/pdf", 7),
        ];

        SearchFeedPage rebuild = await reader.ReadForRebuildAsync(after, 1_000, CancellationToken.None);
        SearchFeedPage fresh = await reader.ReadNewMessagesAsync(after, TimeSpan.Zero, 1_000, CancellationToken.None);
        foreach (SearchFeedPage page in (SearchFeedPage[])[rebuild, fresh])
        {
            SearchDocument[] mine = [.. page.Documents.Where(d => d.ConversationId == conversation)];
            Assert.Equal([text, file], mine.Select(d => d.MessageId));
            Assert.Null(mine[0].Attachments);
            Assert.Equal(expected, mine[1].Attachments!);
            Assert.Equal(string.Empty, mine[1].Body);
        }

        long start = await SearchSqlKit.MaxChangeIdAsync(fixture);
        await SearchSqlKit.EditAsync(fixture, conversation, 2, "yeni aciklama");
        SearchChangePage edited = await reader.ReadChangesAsync(start, Margin, 100, CancellationToken.None);
        SearchDocument edit = Assert.Single(edited.Upserts, d => d.MessageId == file);
        Assert.Equal("yeni aciklama", edit.Body);
        Assert.Equal(expected, edit.Attachments!);

        await SearchSqlKit.DeleteAsync(fixture, conversation, 2);
        SearchChangePage deleted = await reader.ReadChangesAsync(edited.LastChangeId, Margin, 100, CancellationToken.None);
        Assert.Contains(deleted.Deletions, d => d.MessageId == file);
        Assert.DoesNotContain(deleted.Upserts, d => d.MessageId == file);
    }
}
