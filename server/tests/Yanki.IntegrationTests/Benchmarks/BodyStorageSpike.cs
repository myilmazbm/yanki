using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// M2 spike, part 1: how the message body is stored. Same generated rows in four tables that differ
/// only in the body column; size, single-row write cost and history-page read cost of each.
/// </summary>
public sealed class BodyStorageSpike(ITestOutputHelper output)
{
    private static readonly (string Name, string Type)[] Variants =
    [
        ("nvmax", "nvarchar(max)"),
        ("u8max", "varchar(max) COLLATE " + SpikeSchema.Utf8Collation),
        ("nv4000", "nvarchar(4000)"),
        ("u8v8000", "varchar(8000) COLLATE " + SpikeSchema.Utf8Collation),
    ];

    private static readonly (string Name, int Min, int Max)[] Buckets =
    [
        ("short 1-60", 1, 60),
        ("medium 61-400", 61, 400),
        ("long 401-4000", 401, 4000),
    ];

    /// <summary>The generator's output against published Turkish letter frequencies (no database).</summary>
    [SpikeFact]
    public void Generator_statistics()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var report = new SpikeReport(output);
        var text = new TurkishText();
        var rng = new Random(4242);
        var stats = new TextStats();
        var lengths = new List<int>();
        for (var i = 0; i < 200_000; i++)
        {
            var body = text.Next(rng);
            stats.Add(body);
            lengths.Add(body.Length);
        }

        lengths.Sort();
        report.Line(FormattableString.Invariant(
            $"generator check, 200,000 messages: length p50={lengths[100_000]} p90={lengths[180_000]} p99={lengths[198_000]} max={lengths[^1]} mean={stats.Utf16Units / (double)stats.Messages:F1} UTF-16 units; UTF-8 {stats.Utf8Bytes / (double)stats.Utf16Units:F3} bytes/unit; non-ASCII {100.0 * stats.NonAsciiLetters / stats.Letters:F2}% of letters"));
        report.Line($"generator letter shares: {stats.LetterShares()} (reference Turkish text: ç 1.16, ğ 1.13, ı 5.11, ö 0.78, ş 1.78, ü 1.85; sum 11.8%)");
    }

    [SpikeFact]
    public async Task Body_storage_options()
    {
        var ct = CancellationToken.None;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var report = new SpikeReport(output);
        var rows = SpikeEnvironment.Long("BODY_ROWS", 5_000_000);
        var bucketRows = SpikeEnvironment.Long("BODY_BUCKET_ROWS", 200_000);
        const int Seed = 4242;

        await using var db = await SpikeDatabase.CreateAsync("body", 16_000, 4_000, ct);
        report.Line($"## Body storage: {rows} rows per table, seed {Seed}, database {db.Name}");

        var population = Population.Build(4_000, rows, Seed);
        await db.ExecAsync(SpikeSchema.ConversationsDdl, ct);
        await population.LoadConversationsAsync(db, DateTime.UtcNow.AddDays(-800), ct);
        await db.ExecAsync(SpikeSchema.ConversationIndexesDdl, ct);
        report.Line($"population: {population.Conversations.Length} conversations, {population.MemberRows} member rows, {population.TotalMessages} messages");

        // Same seed for every table: identical bodies, keys and senders; only ids are fresh.
        TextStats? stats = new();
        foreach (var (name, type) in Variants)
        {
            var table = "body_" + name;
            await db.ExecAsync(SpikeSchema.MessagesDdl(table, IdRepresentation.GuidAsIs, type), ct);
            var (loaded, elapsed) = await SpikeSchema.LoadMessagesAsync(db, table, population, IdRepresentation.GuidAsIs, Seed, stats, ct);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await db.ExecAsync(SpikeSchema.MessagesIndexesDdl(table, 70), ct);
            report.Line($"{table} ({type}): bulk load {loaded} rows in {elapsed.TotalSeconds:F0} s ({loaded / elapsed.TotalSeconds:F0} rows/s), indexes {watch.Elapsed.TotalSeconds:F0} s");
            if (stats is not null)
            {
                report.Line($"generator: {stats.Messages} messages, mean {stats.Utf16Units / (double)stats.Messages:F1} UTF-16 units, UTF-8 {stats.Utf8Bytes / (double)stats.Utf16Units:F3} bytes/unit, non-ASCII letters {100.0 * stats.NonAsciiLetters / stats.Letters:F2}% of letters, surrogate pairs {stats.SurrogatePairs}");
                report.Line($"generator letter shares: {stats.LetterShares()} (reference Turkish text: ç 1.16, ğ 1.13, ı 5.11, ö 0.78, ş 1.78, ü 1.85; sum 11.8%)");
                stats = null;
            }
        }

        await VerifyRoundTripAsync(db, population, report, ct);

        report.Line("sizes (full distribution, all indexes; NC indexes identical across tables):");
        foreach (var line in await SqlStats.SizesAsync(db, ct))
        {
            if (line.Contains("body_", StringComparison.Ordinal))
            {
                report.Line(line);
            }
        }

        await BucketSizesAsync(db, bucketRows, report, ct);
        await InsertCostAsync(db, population, report, ct);
        await ReadCostAsync(db, population, report, ct);
    }

    private static async Task VerifyRoundTripAsync(SpikeDatabase db, Population population, SpikeReport report, CancellationToken ct)
    {
        // Every variant must return exactly the text the reference column returns (UTF-8 is lossless,
        // and nothing was truncated).
        var mismatches = 0;
        var checkedRows = 0;
        await using var connection = await db.OpenAsync(ct);
        var rng = new Random(7);
        for (var i = 0; i < 300; i++)
        {
            var c = population.NextConversation(rng);
            if (population.Counts[c] == 0)
            {
                continue;
            }

            var seq = 1 + rng.NextInt64(population.Counts[c]);
            var texts = new List<string>();
            foreach (var (name, _) in Variants)
            {
                await using var command = new SqlCommand($"SELECT body FROM dbo.body_{name} WHERE conversation_id = @c AND seq = @s", connection);
                command.Parameters.Add("@c", SqlDbType.UniqueIdentifier).Value = population.Conversations[c];
                command.Parameters.Add("@s", SqlDbType.BigInt).Value = seq;
                texts.Add((string)(await command.ExecuteScalarAsync(ct))!);
            }

            checkedRows++;
            if (texts.Any(t => !string.Equals(t, texts[0], StringComparison.Ordinal)))
            {
                mismatches++;
            }
        }

        report.Line($"round trip: {checkedRows} rows compared across the four columns, {mismatches} mismatches");
        Assert.Equal(0, mismatches);
    }

    private static async Task BucketSizesAsync(SpikeDatabase db, long bucketRows, SpikeReport report, CancellationToken ct)
    {
        report.Line($"sizes per length bucket ({bucketRows} rows each, clustered index only, same text in every column type):");
        var population = Population.Build(2_000, bucketRows, 99);
        foreach (var (bucket, min, max) in Buckets)
        {
            var parts = new List<string>();
            foreach (var (name, type) in Variants)
            {
                var table = string.Create(CultureInfo.InvariantCulture, $"bucket_{min}_{name}");
                await db.ExecAsync(SpikeSchema.MessagesDdl(table, IdRepresentation.GuidAsIs, type), ct);
                var stats = new TextStats();
                await SpikeSchema.LoadMessagesAsync(db, table, population, IdRepresentation.GuidAsIs, 99, stats, ct, rng => rng.Next(min, max + 1));
                var size = await db.RowsAsync(
                    $"SELECT SUM(in_row_used_page_count), SUM(lob_used_page_count), SUM(row_overflow_used_page_count), SUM(row_count) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('dbo.{table}') AND index_id = 1",
                    ct);
                var inRow = Convert.ToInt64(size[0][0], CultureInfo.InvariantCulture);
                var lob = Convert.ToInt64(size[0][1], CultureInfo.InvariantCulture);
                var overflow = Convert.ToInt64(size[0][2], CultureInfo.InvariantCulture);
                var count = Convert.ToInt64(size[0][3], CultureInfo.InvariantCulture);
                parts.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name} {(inRow + lob + overflow) * 8192.0 / count:F0} B/row (inRow {inRow * 8192.0 / count:F0}, lob {lob * 8192.0 / count:F0}, overflow {overflow * 8192.0 / count:F0})"));
                if (name == Variants[0].Name)
                {
                    parts.Insert(0, string.Create(CultureInfo.InvariantCulture, $"mean {stats.Utf16Units / (double)stats.Messages:F0} units, raw UTF-16 {2.0 * stats.Utf16Units / stats.Messages:F0} B, raw UTF-8 {stats.Utf8Bytes / (double)stats.Messages:F0} B"));
                }

                await db.ExecAsync($"DROP TABLE dbo.{table};", ct);
            }

            report.Line($"  {bucket}: {string.Join(" | ", parts)}");
        }
    }

    private static async Task InsertCostAsync(SpikeDatabase db, Population population, SpikeReport report, CancellationToken ct)
    {
        report.Line("single-row write batch (today's appender batch, 1 writer, 1,000 warm-up + 5,000 measured per run, variants interleaved, 3 rounds; the database is several times the buffer pool, so NC index inserts still read from disk):");
        var text = new TurkishText();
        for (var round = 1; round <= 3; round++)
        {
            foreach (var (name, _) in Variants)
            {
                var table = "body_" + name;
                var sql = SpikeSchema.AppendSql(table, IdRepresentation.GuidAsIs, MembershipMode.None);
                await using var connection = await db.OpenAsync(ct);
                var rng = new Random(1000 + round);
                async Task Send(int _, CancellationToken token)
                {
                    var c = population.NextConversation(rng);
                    await SpikeSchema.AppendAsync(connection, sql, IdRepresentation.GuidAsIs, population.Conversations[c], population.NextSender(rng, c), text.Next(rng), token);
                }

                await LoadDriver.SequentialAsync(1_000, Send, ct);
                var before = await StatementCost.TakeAsync(db, "INSERT INTO dbo." + table, ct);
                var result = await LoadDriver.SequentialAsync(5_000, Send, ct);
                var after = await StatementCost.TakeAsync(db, "INSERT INTO dbo." + table, ct);
                report.Line($"  round {round} {name}: {result.Summary()}; INSERT {StatementCost.Delta(before, after)}");
            }
        }
    }

    private static async Task ReadCostAsync(SpikeDatabase db, Population population, SpikeReport report, CancellationToken ct)
    {
        report.Line("history page (TOP 50 by seq DESC below a random seq, all columns, body read with GetString), 400 distinct conversations with >= 50 messages:");
        report.Line("  cold = database OFFLINE/ONLINE immediately before the 400 requests (each request a different conversation); warm = the same 400 requests repeated, second repetition measured");
        var rng = new Random(31);
        var sample = new List<(Guid Conversation, long Before)>();
        var used = new HashSet<int>();
        while (sample.Count < 400)
        {
            var c = rng.Next(population.Conversations.Length);
            if (population.Counts[c] >= 50 && used.Add(c))
            {
                sample.Add((population.Conversations[c], 50 + rng.NextInt64(population.Counts[c] - 49)));
            }
        }

        var primerConversation = population.Conversations[Enumerable.Range(0, population.Conversations.Length).First(c => population.Counts[c] >= 50 && !used.Contains(c))];
        for (var round = 1; round <= 3; round++)
        {
            foreach (var (name, _) in Variants)
            {
                var table = "body_" + name;
                var sql = $"SELECT TOP (50) seq, id, sender_id, kind, parent_id, body, metadata, edited_at, deleted_at, created_at FROM dbo.{table} WHERE conversation_id = @c AND seq <= @before ORDER BY seq DESC";
                var cached = await db.EvictCacheAsync(ct);
                await using var connection = await db.OpenAsync(ct);
                long chars = 0;
                async Task Read(int i, CancellationToken token)
                {
                    await using var command = new SqlCommand(sql, connection);
                    command.Parameters.Add("@c", SqlDbType.UniqueIdentifier).Value = sample[i].Conversation;
                    command.Parameters.Add("@before", SqlDbType.BigInt).Value = sample[i].Before;
                    await using var reader = await command.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        chars += reader.GetString(5).Length;
                    }
                }

                // One request outside the sample first: it pays the database start-up and brings the
                // root and upper index levels in, which are always cached in production.
                await using (var primer = new SqlCommand(sql, connection))
                {
                    primer.Parameters.Add("@c", SqlDbType.UniqueIdentifier).Value = primerConversation;
                    primer.Parameters.Add("@before", SqlDbType.BigInt).Value = long.MaxValue;
                    await using var reader = await primer.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                    }
                }

                var prefix = "SELECT TOP (50) seq, id, sender_id, kind, parent_id, body, metadata, edited_at, deleted_at, created_at FROM dbo." + table;
                var s0 = await StatementCost.TakeAsync(db, prefix, ct);
                var cold = await LoadDriver.SequentialAsync(sample.Count, Read, ct);
                var s1 = await StatementCost.TakeAsync(db, prefix, ct);
                await LoadDriver.SequentialAsync(sample.Count, Read, ct);
                var s2 = await StatementCost.TakeAsync(db, prefix, ct);
                var warm = await LoadDriver.SequentialAsync(sample.Count, Read, ct);
                var s3 = await StatementCost.TakeAsync(db, prefix, ct);
                report.Line($"  round {round} {name} cold (cached pages after evict: {cached}): {cold.Summary()}; {StatementCost.Delta(s0, s1)}");
                report.Line($"  round {round} {name} warm: {warm.Summary()}; {StatementCost.Delta(s2, s3)}; mean chars/page {chars / (3.0 * sample.Count):F0}");
            }
        }
    }
}
