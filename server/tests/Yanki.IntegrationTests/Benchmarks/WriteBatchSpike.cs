using System.Globalization;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// M2 spike, part 3 (T4): what the membership check and the sender's read cursor cost inside the
/// write batch, uncontended, on one hot conversation (lock-bound) and in an open-loop mix.
/// </summary>
public sealed class WriteBatchSpike(ITestOutputHelper output)
{
    private const int Seed = 4444;

    private static readonly MembershipMode[] Modes = [MembershipMode.None, MembershipMode.ExistsCheck, MembershipMode.CursorUpdate];

    [SpikeFact]
    public async Task Write_batch_membership_and_cursor()
    {
        var ct = CancellationToken.None;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var report = new SpikeReport(output);
        var rows = SpikeEnvironment.Long("T4_ROWS", 20_000_000);
        var users = (int)SpikeEnvironment.Long("USERS", 20_000);
        var id = Enum.Parse<IdRepresentation>(SpikeEnvironment.Text("T4_ID", nameof(IdRepresentation.GuidSqlOrdered)));
        var mixSeconds = SpikeEnvironment.Long("T4_MIX_SECONDS", 60);

        report.Line($"## Write batch (T4): {rows} seeded rows, {users} users, id {id}");
        var population = Population.Build(users, rows, Seed);
        var hot = population.HotChannel;
        report.Line($"population: {population.Conversations.Length} conversations, {population.MemberRows} member rows; hot channel has {population.Members[hot].Length} members and {population.Counts[hot]} seeded messages");

        await using var db = await SpikeDatabase.CreateAsync("t4", 12_000, 6_000, ct);
        await db.ExecAsync(SpikeSchema.ConversationsDdl, ct);
        await population.LoadConversationsAsync(db, DateTime.UtcNow.AddDays(-800), ct);
        await db.ExecAsync(SpikeSchema.ConversationIndexesDdl, ct);
        await db.ExecAsync(SpikeSchema.MessagesDdl("messages", id, "nvarchar(max)"), ct);
        var (loaded, elapsed) = await SpikeSchema.LoadMessagesAsync(db, "messages", population, id, Seed, null, ct);
        await db.ExecAsync(SpikeSchema.MessagesIndexesDdl("messages", id == IdRepresentation.GuidAsIs ? 70 : 100), ct);
        report.Line($"load: {loaded} rows in {elapsed.TotalSeconds:F0} s");
        foreach (var line in await SqlStats.SizesAsync(db, ct))
        {
            report.Line(line);
        }

        // Bulk-loaded in key order at 100%: the first send to each conversation splits its tail page.
        report.Line(await SqlStats.DensityAsync(db, "messages", "PK_messages", ct));

        var sql = Modes.ToDictionary(m => m, m => SpikeSchema.AppendSql("messages", id, m));
        var text = new TurkishText();

        async Task SendAsync(MembershipMode mode, int conversation, Guid sender, CancellationToken token)
        {
            string body;
            lock (text)
            {
                body = text.Next(Random.Shared);
            }

            await using var connection = await db.OpenAsync(token);
            await SpikeSchema.AppendAsync(connection, sql[mode], id, population.Conversations[conversation], sender, body, token);
        }

        Task SendWeighted(MembershipMode mode, CancellationToken token)
        {
            int c;
            Guid sender;
            lock (text)
            {
                c = population.NextConversation(Random.Shared);
                sender = population.NextSender(Random.Shared, c);
            }

            return SendAsync(mode, c, sender, token);
        }

        Task SendHot(MembershipMode mode, CancellationToken token)
        {
            Guid sender;
            lock (text)
            {
                sender = population.NextSender(Random.Shared, hot);
            }

            return SendAsync(mode, hot, sender, token);
        }

        // Rejection works: a non-member's send rolls back and does not spend a seq.
        await CheckRejectionAsync(db, population, sql, id, report, ct);

        await db.EvictCacheAsync(ct);
        var warm = await LoadDriver.OpenLoopAsync(1_000, TimeSpan.FromSeconds(SpikeEnvironment.Long("WARMUP_SECONDS", 30)), (_, token) => SendWeighted(MembershipMode.None, token), ct);
        report.Line($"warm-up (not a result): {warm.Summary()}");

        report.Line("S1 uncontended: 1 writer, sequential, weighted conversations, 1,000 warm-up + 10,000 measured per run; modes interleaved, 3 rounds");
        for (var round = 1; round <= 3; round++)
        {
            foreach (var mode in Modes)
            {
                await LoadDriver.SequentialAsync(1_000, (_, token) => SendWeighted(mode, token), ct);
                var result = await LoadDriver.SequentialAsync(10_000, (_, token) => SendWeighted(mode, token), ct);
                report.Line($"  round {round} {mode}: {result.Summary()}");
            }
        }

        report.Line("S2 hot conversation, closed loop: 16 writers (random hot-channel member per send) x 20 s; serialized section = 1 / throughput");
        for (var round = 1; round <= 3; round++)
        {
            foreach (var mode in Modes)
            {
                var before = await SqlStats.TakeAsync(db, ct);
                var result = await LoadDriver.ClosedLoopAsync(16, TimeSpan.FromSeconds(SpikeEnvironment.Long("T4_HOT_SECONDS", 20)), (_, _, token) => SendHot(mode, token), ct);
                var after = await SqlStats.TakeAsync(db, ct);
                var (logWrites, logStall) = SqlStats.LogWrites(before, after);
                report.Line(FormattableString.Invariant(
                    $"  round {round} {mode}: {result.Summary()}; serialized section {1000.0 / result.Throughput:F3} ms; log writes/send {logWrites / (double)result.Operations:F2}, avg log write stall {logStall:F3} ms"));
                report.Line(SqlStats.Delta(before, after, result.Operations));
            }
        }

        report.Line($"S3 open-loop mix: 200/s to the hot channel + 800/s weighted background, {mixSeconds} s per run; modes interleaved, 3 rounds");
        for (var round = 1; round <= 3; round++)
        {
            foreach (var mode in Modes)
            {
                var hotRun = LoadDriver.OpenLoopAsync(200, TimeSpan.FromSeconds(mixSeconds), (_, token) => SendHot(mode, token), ct);
                var background = LoadDriver.OpenLoopAsync(800, TimeSpan.FromSeconds(mixSeconds), (_, token) => SendWeighted(mode, token), ct);
                await Task.WhenAll(hotRun, background);
                report.Line($"  round {round} {mode} hot: {(await hotRun).Summary()}");
                report.Line($"  round {round} {mode} background: {(await background).Summary()}");
            }
        }

        report.Line("after the insert phase:");
        report.Line(await SqlStats.DensityAsync(db, "messages", "PK_messages", ct));
    }

    private static async Task CheckRejectionAsync(
        SpikeDatabase db,
        Population population,
        Dictionary<MembershipMode, string> sql,
        IdRepresentation id,
        SpikeReport report,
        CancellationToken ct)
    {
        var hot = population.HotChannel;
        var members = population.Members[hot].ToHashSet();
        var outsider = population.Users[Enumerable.Range(0, population.Users.Length).First(u => !members.Contains(u))];
        var conversation = population.Conversations[hot];
        var seqBefore = await db.ScalarAsync<long>(
            "SELECT last_seq FROM dbo.conversations WHERE id = @id",
            ct,
            new Microsoft.Data.SqlClient.SqlParameter("@id", conversation));

        foreach (var mode in new[] { MembershipMode.ExistsCheck, MembershipMode.CursorUpdate })
        {
            await using var connection = await db.OpenAsync(ct);
            var error = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(
                () => SpikeSchema.AppendAsync(connection, sql[mode], id, conversation, outsider, "x", ct));
            Assert.Equal(50403, error.Number);
        }

        var seqAfter = await db.ScalarAsync<long>(
            "SELECT last_seq FROM dbo.conversations WHERE id = @id",
            ct,
            new Microsoft.Data.SqlClient.SqlParameter("@id", conversation));
        Assert.Equal(seqBefore, seqAfter);
        report.Line($"rejection check: a non-member's send fails with 50403 in both checked modes and last_seq stays {seqAfter}");
    }
}
