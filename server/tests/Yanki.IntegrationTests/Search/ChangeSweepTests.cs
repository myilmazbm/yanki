using Microsoft.Data.SqlClient;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// The <c>message_changes</c> sweep (T9): rows older than the retention go, never past what a counting search node has
/// read; a node whose status row is older than the retention no longer counts.
/// </summary>
public sealed class ChangeSweepTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    [RequiresSqlServerFact]
    public async Task The_sweep_deletes_expired_rows_but_never_past_a_counting_node()
    {
        var sql = fixture.Resolve<ISearchNodeSql>();
        var status = fixture.Resolve<ISearchNodeStatusStore>();
        Guid c = await fixture.CreateConversationAsync(CancellationToken.None);
        await SearchSqlKit.InsertMessageAsync(fixture, c, 1, Guid.CreateVersion7(), "x");

        long expired1 = await SearchSqlKit.InsertChangeAsync(fixture, c, 1, TimeSpan.FromHours(2));
        long expired2 = await SearchSqlKit.InsertChangeAsync(fixture, c, 1, TimeSpan.FromHours(2));
        long young = await SearchSqlKit.InsertChangeAsync(fixture, c, 1, TimeSpan.Zero);

        // Written after a young row but stamped old (changed_at is not strictly in id order).
        long expiredAfterYoung = await SearchSqlKit.InsertChangeAsync(fixture, c, 1, TimeSpan.FromHours(2));

        // A node that has read up to expired2 and whose next row (young) is within the retention counts.
        await status.WriteAsync(
            new SearchNodeStatus("sweep-node", true, 3, new SearchFeedPosition(null, expired2), 10, 1_000, null, null, null, default),
            CancellationToken.None);
        SearchNodeStatus row = Assert.Single(await status.ReadAllAsync(CancellationToken.None), r => r.NodeId == "sweep-node");
        Assert.Equal(expired2, row.Position.ChangeId);

        Assert.Equal(2, await sql.SweepChangesAsync(Retention, 1_000, CancellationToken.None));
        Assert.Equal([young, expiredAfterYoung], await RemainingAsync());

        // Its status row goes stale: it no longer holds the sweep (and rebuilds when it returns, RetentionRule).
        await fixture.ScalarAsync<int>(
            "UPDATE dbo.search_nodes SET updated_at = DATEADD(hour, -2, updated_at) WHERE node_id = 'sweep-node'; SELECT @@ROWCOUNT;",
            CancellationToken.None);
        Assert.Equal(1, await sql.SweepChangesAsync(Retention, 1_000, CancellationToken.None));
        Assert.Equal([young], await RemainingAsync());

        Assert.True(await sql.DeleteStatusAsync("sweep-node", CancellationToken.None));
        Assert.True(expired1 < expired2);
    }

    private async Task<long[]> RemainingAsync()
    {
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand("SELECT id FROM dbo.message_changes ORDER BY id;", connection);
        var ids = new List<long>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return [.. ids];
    }
}
