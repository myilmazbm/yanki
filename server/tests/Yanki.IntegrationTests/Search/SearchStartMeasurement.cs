using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using Yanki.Data.Modeling;
using Yanki.IntegrationTests.Data;
using Yanki.Search.Hosting;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// What a search node's start costs (the lead's question to m3-search-join): every start replays the fifteen minutes
/// behind the committed cursor (<c>SearchFeedSettings.StartReplay</c>), so at the measurement's live rate of 700 messages
/// a second (docs/m3-plan.md §6) a start re-reads and re-applies 630,000 messages before the node is ready again. A
/// measurement, not a check (<c>YANKI_SEARCH_MEASURE=1</c>); the machine is shared, the numbers are diagnostic.
/// </summary>
public sealed class SearchStartMeasurement(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Rate = 700;
    private const int Conversations = 1_000;

    [SearchMeasurementFact]
    public async Task A_start_replays_fifteen_minutes_at_the_live_rate()
    {
        int count = Rate * 15 * 60;
        var seed = Stopwatch.StartNew();
        await SeedAsync(count);
        output.WriteLine($"seeded {count} messages in {seed.Elapsed.TotalSeconds:F0} s");

        string data = Path.Combine(Path.GetTempPath(), "yanki-tests", "search-start-" + Guid.NewGuid().ToString("N"));
        try
        {
            TimeSpan first = await StartUntilReadyAsync(data);
            output.WriteLine($"first start (rebuild of {count} messages) until ready: {first.TotalSeconds:F1} s");
            TimeSpan second = await StartUntilReadyAsync(data);
            output.WriteLine($"restart (replay of the last 15 minutes) until ready: {second.TotalSeconds:F1} s");
        }
        finally
        {
            try
            {
                Directory.Delete(data, recursive: true);
            }
            catch (IOException)
            {
                // A memory-mapped file can outlive the node for a moment; the temporary folder is cleaned later.
            }
        }
    }

    private async Task<TimeSpan> StartUntilReadyAsync(string data)
    {
        Directory.CreateDirectory(data);
        var watch = Stopwatch.StartNew();
        await using var app = Host.RoleHost.Build("search", data, $"Yanki:Database:ConnectionString={fixture.ConnectionString}", "Yanki:Database:CommandTimeoutSeconds=60");
        await app.StartAsync();
        SearchIndexHost host = app.Services.GetRequiredService<SearchIndexHost>();
        while (!host.IsReady)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(20), $"not ready ({host.State})");
            await Task.Delay(100);
        }

        TimeSpan ready = watch.Elapsed;
        await app.StopAsync();
        return ready;
    }

    /// <summary>Messages over the last fifteen minutes at <see cref="Rate"/> a second, ids in time order, seq gapless per conversation.</summary>
    private async Task SeedAsync(int count)
    {
        var conversations = new Guid[Conversations];
        for (int i = 0; i < Conversations; i++)
        {
            conversations[i] = await fixture.CreateConversationAsync(CancellationToken.None);
        }

        DateTimeOffset now = await SearchSqlKit.SqlNowAsync(fixture);
        DateTimeOffset start = now.AddMinutes(-15).AddSeconds(-1);
        var lastSeq = new long[Conversations];
        var random = new Random(11);
        using var table = new DataTable();
        table.Columns.Add("conversation_id", typeof(Guid));
        table.Columns.Add("seq", typeof(long));
        table.Columns.Add("id", typeof(byte[]));
        table.Columns.Add("sender_id", typeof(Guid));
        table.Columns.Add("kind", typeof(byte));
        table.Columns.Add("client_msg_id", typeof(Guid));
        table.Columns.Add("body", typeof(string));
        table.Columns.Add("created_at", typeof(DateTime));
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        using var bulk = new SqlBulkCopy(connection) { DestinationTableName = "dbo.messages", BatchSize = 50_000, BulkCopyTimeout = 600 };
        foreach (DataColumn column in table.Columns)
        {
            bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }

        for (int i = 0; i < count; i++)
        {
            DateTimeOffset at = start.AddMilliseconds(i * 1_000.0 / Rate);
            int c = random.Next(Conversations);
            table.Rows.Add(conversations[c], ++lastSeq[c], MessageIdStorage.ToBytes(SearchSqlKit.IdAt(at)), Guid.NewGuid(), (byte)0, Guid.NewGuid(), $"mesaj {i} toplantı rapor proje", at.UtcDateTime);
            if (table.Rows.Count == 50_000 || i == count - 1)
            {
                await bulk.WriteToServerAsync(table);
                table.Clear();
            }
        }

        await using var update = new SqlCommand(
            "UPDATE c SET last_seq = m.last_seq FROM dbo.conversations AS c JOIN (SELECT conversation_id, MAX(seq) AS last_seq FROM dbo.messages GROUP BY conversation_id) AS m ON m.conversation_id = c.id;",
            connection) { CommandTimeout = 600 };
        await update.ExecuteNonQueryAsync();
    }
}
