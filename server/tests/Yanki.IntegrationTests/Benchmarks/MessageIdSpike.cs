using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// M2 spike, part 2 (T13): how <c>messages.id</c> is stored. One database per representation with
/// the same seeded population, larger than the buffer pool; insert cost, point lookup and the
/// time-window read of T3 (i).
/// </summary>
public sealed class MessageIdSpike(ITestOutputHelper output)
{
    private const int Seed = 1313;

    [SpikeFact]
    public async Task Message_id_representations()
    {
        var ct = CancellationToken.None;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var report = new SpikeReport(output);
        var rows = SpikeEnvironment.Long("ID_ROWS", 50_000_000);
        var users = (int)SpikeEnvironment.Long("USERS", 20_000);
        var rate = SpikeEnvironment.Long("ID_RATE", 1_000);
        var runSeconds = SpikeEnvironment.Long("ID_RUN_SECONDS", 60);
        var variants = SpikeEnvironment.Text("ID_VARIANTS", "GuidAsIs,GuidSqlOrdered,Binary16")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Enum.Parse<IdRepresentation>)
            .ToArray();

        report.Line($"## Message id (T13): {rows} seeded rows per variant, {users} users, open loop {rate}/s x {runSeconds} s x 3 runs after a {SpikeEnvironment.Long("WARMUP_SECONDS", 30)} s warm-up, then closed loop 32 writers");
        await VerifyOrderingAsync(report, ct);

        var population = Population.Build(users, rows, Seed);
        report.Line($"population: {population.Conversations.Length} conversations, {population.MemberRows} member rows, {population.TotalMessages} messages, largest conversation {population.Counts.Max()} messages");

        foreach (var variant in variants)
        {
            await RunVariantAsync(variant, population, rate, runSeconds, report, ct);
        }
    }

    /// <summary>Proves against the server that both ordered representations sort by time and the as-is one does not.</summary>
    private static async Task VerifyOrderingAsync(SpikeReport report, CancellationToken ct)
    {
        await using var db = await SpikeDatabase.CreateAsync("idorder", 64, 64, ct);
        await db.ExecAsync("CREATE TABLE dbo.o (rank_ int NOT NULL, g_asis uniqueidentifier NOT NULL, g_sql uniqueidentifier NOT NULL, b binary(16) NOT NULL);", ct);

        var rng = new Random(5);
        var origin = DateTimeOffset.UtcNow.AddDays(-700);
        var ids = new List<Guid>();
        for (var i = 0; i < 20_000; i++)
        {
            // Some ids share a millisecond, so the order inside one millisecond is exercised too.
            var at = origin.AddMilliseconds(i % 4 == 0 ? rng.NextInt64(60_000_000_000L) : 1_000_000 + (i % 50));
            ids.Add(Guid.CreateVersion7(at));
        }

        var rfcOrder = ids.OrderBy(g => g.ToByteArray(bigEndian: true), ByteComparer.Instance).ToList();
        var table = new DataTable();
        table.Columns.Add("rank_", typeof(int));
        table.Columns.Add("g_asis", typeof(Guid));
        table.Columns.Add("g_sql", typeof(Guid));
        table.Columns.Add("b", typeof(byte[]));
        for (var i = 0; i < rfcOrder.Count; i++)
        {
            table.Rows.Add(i, rfcOrder[i], MessageIds.ToSqlOrderedGuid(rfcOrder[i]), rfcOrder[i].ToByteArray(bigEndian: true));
            Assert.Equal(rfcOrder[i], MessageIds.FromSqlOrderedGuid(MessageIds.ToSqlOrderedGuid(rfcOrder[i])));
        }

        await using (var connection = await db.OpenAsync(ct))
        {
            using var bulk = new SqlBulkCopy(connection) { DestinationTableName = "dbo.o" };
            await bulk.WriteToServerAsync(table, ct);
        }

        async Task<int> Misplaced(string column) => await db.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM (SELECT rank_, ROW_NUMBER() OVER (ORDER BY {column}) - 1 AS pos FROM dbo.o) AS x WHERE rank_ <> pos;",
            ct);

        var asis = await Misplaced("g_asis");
        var sqlOrdered = await Misplaced("g_sql");
        var binary = await Misplaced("b");
        report.Line($"ordering check (20,000 UUIDv7, a quarter within shared milliseconds): rows out of time order: as-is guid {asis}, sql-ordered guid {sqlOrdered}, binary(16) {binary}");
        Assert.Equal(0, sqlOrdered);
        Assert.Equal(0, binary);
        Assert.True(asis > 10_000);
    }

    private static async Task RunVariantAsync(
        IdRepresentation variant,
        Population population,
        long rate,
        long runSeconds,
        SpikeReport report,
        CancellationToken ct)
    {
        report.Line($"### {variant} ({MessageIds.SqlType(variant)})");
        await using var db = await SpikeDatabase.CreateAsync("id_" + variant.ToString().ToLowerInvariant(), 20_000, 8_000, ct);
        await db.ExecAsync(SpikeSchema.ConversationsDdl, ct);
        await population.LoadConversationsAsync(db, DateTime.UtcNow.AddDays(-800), ct);
        await db.ExecAsync(SpikeSchema.ConversationIndexesDdl, ct);
        await db.ExecAsync(SpikeSchema.MessagesDdl("messages", variant, "nvarchar(max)"), ct);
        var (loaded, elapsed) = await SpikeSchema.LoadMessagesAsync(db, "messages", population, variant, Seed, null, ct);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var fill = variant == IdRepresentation.GuidAsIs ? 70 : 100;
        await db.ExecAsync(SpikeSchema.MessagesIndexesDdl("messages", fill), ct);
        report.Line($"load: {loaded} rows in {elapsed.TotalSeconds:F0} s ({loaded / elapsed.TotalSeconds:F0} rows/s); NC indexes (id fill {fill}%) {watch.Elapsed.TotalSeconds:F0} s");
        foreach (var line in await SqlStats.SizesAsync(db, ct))
        {
            report.Line(line);
        }

        report.Line(await SqlStats.DensityAsync(db, "messages", "PK_messages", ct));
        report.Line(await SqlStats.DensityAsync(db, "messages", "IX_messages_id", ct));
        report.Line(await SqlStats.DensityAsync(db, "messages", "IX_messages_sender_id_client_msg_id", ct));
        report.Line($"database data size {await db.ScalarAsync<long>("SELECT SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) * 8 / 1024 FROM sys.database_files WHERE type = 0;", ct)} MB used");

        await PointLookupsAsync(db, population, variant, report, ct);

        var sql = SpikeSchema.AppendSql("messages", variant, MembershipMode.None);
        var text = new TurkishText();
        async Task Send(long _, CancellationToken token)
        {
            int c;
            Guid sender;
            string body;
            lock (text)
            {
                c = population.NextConversation(Random.Shared);
                sender = population.NextSender(Random.Shared, c);
                body = text.Next(Random.Shared);
            }

            await using var connection = await db.OpenAsync(token);
            await SpikeSchema.AppendAsync(connection, sql, variant, population.Conversations[c], sender, body, token);
        }

        await db.EvictCacheAsync(ct);
        var warm = await LoadDriver.OpenLoopAsync(rate, TimeSpan.FromSeconds(SpikeEnvironment.Long("WARMUP_SECONDS", 30)), Send, ct);
        report.Line($"warm-up from cold cache (not a result): {warm.Summary()}");

        for (var run = 1; run <= 3; run++)
        {
            var before = await SqlStats.TakeAsync(db, ct);
            var result = await LoadDriver.OpenLoopAsync(rate, TimeSpan.FromSeconds(runSeconds), Send, ct);
            var after = await SqlStats.TakeAsync(db, ct);
            var (logWrites, logStall) = SqlStats.LogWrites(before, after);
            report.Line($"open loop run {run}: {result.Summary()}; data-file reads {SqlStats.DataReads(before, after) / (double)result.Operations:F2}/insert; log writes {logWrites} avg stall {logStall:F2} ms");
            report.Line(SqlStats.Delta(before, after, result.Operations));
        }

        {
            var before = await SqlStats.TakeAsync(db, ct);
            var closed = await LoadDriver.ClosedLoopAsync(32, TimeSpan.FromSeconds(SpikeEnvironment.Long("ID_CLOSED_SECONDS", 30)), (_, k, token) => Send(k, token), ct);
            var after = await SqlStats.TakeAsync(db, ct);
            report.Line($"closed loop 32 writers: {closed.Summary()}; data-file reads {SqlStats.DataReads(before, after) / (double)closed.Operations:F2}/insert");
            report.Line(SqlStats.Delta(before, after, closed.Operations));
        }

        await WindowReadAsync(db, variant, report, ct);

        report.Line("after the insert phase:");
        report.Line(await SqlStats.DensityAsync(db, "messages", "PK_messages", ct));
        report.Line(await SqlStats.DensityAsync(db, "messages", "IX_messages_id", ct));
        report.Line(await SqlStats.DensityAsync(db, "messages", "IX_messages_sender_id_client_msg_id", ct));
    }

    private static async Task PointLookupsAsync(SpikeDatabase db, Population population, IdRepresentation variant, SpikeReport report, CancellationToken ct)
    {
        // Random existing ids, found through random (conversation, seq) keys so they are spread over the whole table.
        var rng = new Random(77);
        var ids = new List<object>();
        await using (var connection = await db.OpenAsync(ct))
        {
            while (ids.Count < 2_000)
            {
                var c = rng.Next(population.Conversations.Length);
                if (population.Counts[c] == 0)
                {
                    continue;
                }

                await using var command = new SqlCommand("SELECT id FROM dbo.messages WHERE conversation_id = @c AND seq = @s", connection);
                command.Parameters.Add("@c", SqlDbType.UniqueIdentifier).Value = population.Conversations[c];
                command.Parameters.Add("@s", SqlDbType.BigInt).Value = 1 + rng.NextInt64(population.Counts[c]);
                ids.Add((await command.ExecuteScalarAsync(ct))!);
            }
        }

        const string Sql = "SELECT conversation_id, seq, sender_id, created_at FROM dbo.messages WHERE id = @id";
        for (var pass = 0; pass < 2; pass++)
        {
            if (pass == 0)
            {
                await db.EvictCacheAsync(ct);
            }

            await using var connection = await db.OpenAsync(ct);
            var before = await SqlStats.TakeAsync(db, ct);
            var s0 = await StatementCost.TakeAsync(db, Sql, ct);
            var result = await LoadDriver.SequentialAsync(ids.Count, async (i, token) =>
            {
                await using var command = new SqlCommand(Sql, connection);
                var p = command.Parameters.Add("@id", variant == IdRepresentation.Binary16 ? SqlDbType.Binary : SqlDbType.UniqueIdentifier);
                if (variant == IdRepresentation.Binary16)
                {
                    p.Size = 16;
                }

                p.Value = ids[i];
                await using var reader = await command.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
            }, ct);
            var s1 = await StatementCost.TakeAsync(db, Sql, ct);
            var after = await SqlStats.TakeAsync(db, ct);
            report.Line($"point lookup by id, {(pass == 0 ? "cold" : "warm")}: {result.Summary()}; data-file reads {SqlStats.DataReads(before, after) / (double)ids.Count:F2}/lookup; {StatementCost.Delta(s0, s1)}");
        }
    }

    private static async Task WindowReadAsync(SpikeDatabase db, IdRepresentation variant, SpikeReport report, CancellationToken ct)
    {
        // T3 (i): everything written in the last 10 s (the insert phase just ended), full rows.
        var hi = DateTimeOffset.UtcNow;
        var lo = hi.AddSeconds(-10);
        string sql;
        SqlParameter[] Parameters()
        {
            if (variant == IdRepresentation.GuidAsIs)
            {
                return
                [
                    new SqlParameter("@lo", SqlDbType.DateTime2) { Scale = 3, Value = lo.UtcDateTime },
                    new SqlParameter("@hi", SqlDbType.DateTime2) { Scale = 3, Value = hi.UtcDateTime },
                ];
            }

            var type = variant == IdRepresentation.Binary16 ? SqlDbType.Binary : SqlDbType.UniqueIdentifier;
            return
            [
                new SqlParameter("@lo", type) { Size = variant == IdRepresentation.Binary16 ? 16 : 0, Value = MessageIds.ToSql(MessageIds.Floor(lo), variant) },
                new SqlParameter("@hi", type) { Size = variant == IdRepresentation.Binary16 ? 16 : 0, Value = MessageIds.ToSql(MessageIds.Floor(hi), variant) },
            ];
        }

        sql = variant == IdRepresentation.GuidAsIs
            ? "SELECT conversation_id, seq, sender_id, body FROM dbo.messages WHERE created_at >= @lo AND created_at < @hi"
            : "SELECT conversation_id, seq, sender_id, body FROM dbo.messages WHERE id >= @lo AND id < @hi";
        var note = variant == IdRepresentation.GuidAsIs ? " (no time index in the spike schema: created_at predicate, clustered scan; an extra created_at index would serve it, not measured)" : " (range seek on IX_messages_id + key lookups)";

        for (var pass = 0; pass < 2; pass++)
        {
            if (pass == 1)
            {
                await db.EvictCacheAsync(ct);
            }

            var before = await SqlStats.TakeAsync(db, ct);
            var s0 = await StatementCost.TakeAsync(db, sql, ct);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            long count = 0;
            await using (var connection = await db.OpenAsync(ct))
            {
                await using var command = new SqlCommand(sql, connection) { CommandTimeout = 3600 };
                command.Parameters.AddRange(Parameters());
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    count++;
                }
            }

            var s1 = await StatementCost.TakeAsync(db, sql, ct);
            var after = await SqlStats.TakeAsync(db, ct);
            var plan = await db.RowsAsync(
                """
                SELECT TOP (1) qp.query_plan.exist('declare namespace p="http://schemas.microsoft.com/sqlserver/2004/07/showplan";
                       //p:Object[@Index="[IX_messages_id]"]')
                FROM sys.dm_exec_query_stats AS qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
                CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) AS qp
                WHERE (t.dbid = DB_ID() OR t.dbid IS NULL) AND t.text LIKE '%' + @text + '%' AND t.text NOT LIKE '%dm_exec_query_plan%'
                ORDER BY qs.last_execution_time DESC;
                """,
                ct,
                new SqlParameter("@text", sql));
            var usesIdIndex = plan.Count > 0 && Convert.ToInt32(plan[0][0], CultureInfo.InvariantCulture) == 1;
            report.Line(string.Create(
                CultureInfo.InvariantCulture,
                $"window read last 10 s{note}, {(pass == 0 ? "warm (right after the inserts)" : "cold")}: {count} rows in {watch.Elapsed.TotalMilliseconds:F1} ms; plan uses IX_messages_id: {usesIdIndex}; data-file reads {SqlStats.DataReads(before, after)}; {StatementCost.Delta(s0, s1)}"));
        }
    }

    private sealed class ByteComparer : IComparer<byte[]>
    {
        public static readonly ByteComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
