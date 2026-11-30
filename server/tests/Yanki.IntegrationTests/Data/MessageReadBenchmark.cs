using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Yanki.Core.Data;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The M3 reads at their largest (m3-message-data): the loss-audit rows of a 1,000-seq range (the one named aggregation
/// over <c>messages</c>, docs/data-model.md asks for its duration), a history page and a thread page whose messages all
/// carry a full, incomplete reaction summary. Runs only with <c>YANKI_BENCH=1</c>; prints its numbers. One conversation
/// of 3,000 messages, every third a root followed by two of its replies; the database is small, so this measures the
/// statement and the mapping, not I/O.
/// </summary>
public sealed class MessageReadBenchmark(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Messages = 3_000;
    private const int Warmup = 200;
    private const int Measured = 2_000;

    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    [RequiresSqlServerFact]
    public async Task Audit_history_and_thread_reads_at_their_largest()
    {
        if (!Enabled)
        {
            return;
        }

        CancellationToken ct = CancellationToken.None;
        Guid[] users = await fixture.CreateUsersAsync(20, "readbench-", ct);
        GroupCreateResult group = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), users[1..], "bench"), ct);
        Guid conversationId = group.Conversation!.Id;
        var writer = fixture.Resolve<IChatMessageWriter>();
        var reader = fixture.Resolve<IConversationReader>();

        Guid root = Guid.Empty;
        for (int i = 0; i < Messages; i++)
        {
            var request = new ChatAppendRequest(conversationId, users[i % users.Length], Guid.NewGuid(), "Merhaba, toplantı saat üçte; gündem ekte.", null);
            AppendResult result = await writer.AppendAsync(i % 3 == 0 ? request : request with { ParentId = root }, ct);
            if (i % 3 == 0)
            {
                root = result.Message!.Id;
            }
        }

        // Every message gets the worst stored summary (20 entries of the longest sequence, one id each, count 3: incomplete).
        await using (SqlConnection connection = await fixture.OpenAsync(ct))
        await using (var fill = new SqlCommand("UPDATE messages SET reaction_summary = @s WHERE conversation_id = @c;", connection))
        {
            fill.Parameters.Add("@s", SqlDbType.NVarChar, 4000).Value = WorstSummary(users);
            fill.Parameters.AddWithValue("@c", conversationId);
            await fill.ExecuteNonQueryAsync(ct);
        }

        await MeasureAsync("audit 1,000 seqs", () => reader.ReadAuditRangeAsync(conversationId, users[1], 1_001, 2_000, ct));
        await MeasureAsync("history 50, full summaries", () => reader.ReadHistoryAsync(conversationId, users[1], new HistoryQuery(HistoryDirection.Before, 1_500, 50), ct));
        await MeasureAsync("thread 2 replies", () => reader.ReadThreadAsync(conversationId, users[1], root, new HistoryQuery(HistoryDirection.Latest, 0, 50), ct));
    }

    private static string WorstSummary(Guid[] users)
    {
        string[] tones = ["\U0001F3FB", "\U0001F3FC", "\U0001F3FD", "\U0001F3FE", "\U0001F3FF"];
        var json = new StringBuilder("[");
        for (int i = 0; i < 20; i++)
        {
            string emoji = $"\U0001F469{tones[i / 5]}‍❤️‍\U0001F48B‍\U0001F468{tones[i % 5]}";
            json.Append(i == 0 ? string.Empty : ",").Append(CultureInfo.InvariantCulture, $"[\"{emoji}\",3,\"{users[i]:D}\"]");
        }

        return json.Append(']').ToString();
    }

    private async Task MeasureAsync<T>(string name, Func<Task<T>> read)
    {
        for (int i = 0; i < Warmup; i++)
        {
            await read();
        }

        var samples = new double[Measured];
        for (int i = 0; i < Measured; i++)
        {
            long started = Stopwatch.GetTimestamp();
            await read();
            samples[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        Array.Sort(samples);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{name}: p50 {samples[Measured / 2]:F2} ms p99 {samples[(int)(Measured * 0.99)]:F2} ms max {samples[^1]:F2} ms"));
    }
}
