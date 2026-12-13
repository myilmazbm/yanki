using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Yanki.Data.Modeling;
using Yanki.Files.Sweeping;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// The sweeper's read of cancelled sessions before their expiry (m4-share-outage-polish, the lead's decision 3) is one
/// range seek of the clustered key, bounded below, on a table of realistic size: 300,000 sessions opened over the last 39
/// hours (one of every 200 cancelled, one of five open, the rest completed), a third of them older than the read's floor.
/// upload_sessions has no index on <c>state</c>; the read walks the ids (UUIDv7, time-ordered) from the larger of the
/// floor and the page cursor. The actual plan is pinned, and so is the bound: the whole range read from the floor reads
/// clearly less than the table, and a page whose cursor is three quarters into the range reads clearly less than the
/// whole range (with the floor and the cursor as two lower bounds, it read again from the floor). The reads and times are
/// written to the output (diagnostic: LocalDB on a shared machine).
/// </summary>
public sealed class CancelledSessionReadPlanTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Sessions = 300_000;

    private static readonly TimeSpan Seeded = TimeSpan.FromHours(39);

    [RequiresSqlServerFact]
    public async Task The_cancelled_session_read_is_one_bounded_seek_of_the_clustered_key()
    {
        DateTime now = DateTime.UtcNow;
        await SeedAsync(now);
        long tablePages = await TablePagesAsync();
        DateTime cutoff = now - TimeSpan.FromHours(1);
        DateTime openedFrom = cutoff - TimeSpan.FromHours(24) - TimeSpan.FromHours(1);

        // The cursor of a later page: three quarters into the range from the floor to now.
        Guid middle = MessageIdStorage.FromBytes(FileSweepStore.IdFloor(now - ((now - openedFrom) / 4)));
        var reads = new Dictionary<(bool AnyCancelled, bool Later), long>();

        // With the cancelled sessions there (a page of 100 is found early), and without any (the whole range is read).
        foreach (bool anyCancelled in new[] { true, false })
        {
            if (!anyCancelled)
            {
                await ExecuteAsync("UPDATE upload_sessions SET state = 1 WHERE state = 2;");
            }

            foreach (bool later in new[] { false, true })
            {
                Guid after = later ? middle : Guid.Empty;
                (string plan, long logicalReads, int rows) = await RunAsync(cutoff, openedFrom, after, statistics: true);
                Assert.Contains("PK_upload_sessions", plan, StringComparison.Ordinal);
                Assert.Contains("PhysicalOp=\"Clustered Index Seek\"", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("PhysicalOp=\"Clustered Index Scan\"", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("PhysicalOp=\"Index Scan\"", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("PhysicalOp=\"Sort\"", plan, StringComparison.Ordinal);
                Assert.DoesNotContain("PhysicalOp=\"Key Lookup\"", plan, StringComparison.Ordinal);
                Assert.Equal(anyCancelled ? 100 : 0, rows);
                reads[(anyCancelled, later)] = logicalReads;

                var ms = new double[21];
                for (int i = 0; i < ms.Length; i++)
                {
                    long started = Stopwatch.GetTimestamp();
                    _ = await RunAsync(cutoff, openedFrom, after, statistics: false);
                    ms[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }

                Array.Sort(ms);
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"cancelled sessions {(anyCancelled ? "present (one in 200)" : "absent")}, {(later ? "page with its cursor 3/4 into the range" : "first page")}: {rows} rows, {logicalReads} logical reads, median {ms[10]:F1} ms, max {ms[^1]:F1} ms (21 runs, warm, {Sessions} sessions over 39 h, a third below the floor; table {tablePages} pages; LocalDB)"));
            }
        }

        // The floor bounds the seek: the whole range (two thirds of the table) reads clearly less than the table.
        Assert.True(reads[(false, false)] < tablePages * 4 / 5, $"first page read {reads[(false, false)]} of {tablePages} pages");

        // The cursor bounds the seek: a quarter of the range reads clearly less than the whole range.
        Assert.True(reads[(false, true)] * 2 < reads[(false, false)], $"later page read {reads[(false, true)]}, whole range {reads[(false, false)]}");
    }

    private async Task SeedAsync(DateTime now)
    {
        // Ids made as UUIDv7 are: the 48-bit millisecond time, then random bytes (CONVERT of a bigint to binary(6) keeps its
        // low six bytes, big-endian). Sessions evenly over the last 39 hours: the oldest 13 hours are below the read's floor.
        long newest = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        long span = (long)Seeded.TotalMilliseconds;
        await ExecuteAsync(
            """
            WITH n AS (
                SELECT TOP (@count) CONVERT(bigint, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1) AS i
                  FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
            INSERT INTO upload_sessions (id, kind, thumbnail_of, conversation_id, uploader_id, state, file_name, media_type,
                size_bytes, part_size, part_count, created_at, expires_at)
            SELECT CONVERT(binary(6), @oldest + i * @step) + CONVERT(binary(10), NEWID()), 0, NULL, NEWID(), NEWID(),
                   CASE WHEN i % 200 = 7 THEN 2 WHEN i % 5 = 0 THEN 0 ELSE 1 END,
                   N'rapor-2026-son-hali.pdf', 'application/pdf', 3000000, 8388608, 1,
                   DATEADD(millisecond, CONVERT(int, i * @step % 1000), DATEADD(second, CONVERT(int, i * @step / 1000), @start)),
                   DATEADD(hour, 24, DATEADD(millisecond, CONVERT(int, i * @step % 1000), DATEADD(second, CONVERT(int, i * @step / 1000), @start)))
              FROM n;
            UPDATE STATISTICS upload_sessions;
            """,
            new SqlParameter("@count", Sessions),
            new SqlParameter("@oldest", newest - span),
            new SqlParameter("@step", span / Sessions),
            new SqlParameter("@start", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = now - Seeded });
    }

    private async Task<long> TablePagesAsync()
    {
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(
            "SELECT SUM(in_row_data_page_count) FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID(N'dbo.upload_sessions') AND index_id = 1;",
            connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None), CultureInfo.InvariantCulture);
    }

    private async Task<(string Plan, long Reads, int Rows)> RunAsync(DateTime cutoff, DateTime openedFrom, Guid after, bool statistics)
    {
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        long reads = 0;
        if (statistics)
        {
            connection.InfoMessage += (_, e) =>
            {
                // "Table 'upload_sessions'. Scan count 1, logical reads N, ..."
                foreach (string part in e.Message.Split(','))
                {
                    string trimmed = part.Trim();
                    if (e.Message.Contains("'upload_sessions'", StringComparison.Ordinal) && trimmed.StartsWith("logical reads ", StringComparison.Ordinal))
                    {
                        reads += long.Parse(trimmed["logical reads ".Length..], CultureInfo.InvariantCulture);
                    }
                }
            };
            await using var on = new SqlCommand("SET STATISTICS XML ON; SET STATISTICS IO ON;", connection);
            await on.ExecuteNonQueryAsync(CancellationToken.None);
        }

        // The statement as the sweeper sends it, with its parameters' types and the bound it computes.
        await using var command = new SqlCommand(FileSweepStore.ReadCancelledSessionsStatement, connection);
        command.Parameters.Add("@limit", System.Data.SqlDbType.Int).Value = FileSweeper.BatchSize;
        command.Parameters.Add(new SqlParameter("@cutoff", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = cutoff });
        command.Parameters.Add("@from", System.Data.SqlDbType.Binary, 16).Value = FileSweepStore.SeekFrom(openedFrom, after);
        string plan = string.Empty;
        int rows = 0;
        await using (SqlDataReader reader = await command.ExecuteReaderAsync(CancellationToken.None))
        {
            do
            {
                while (await reader.ReadAsync(CancellationToken.None))
                {
                    if (reader.FieldCount == 1 && reader.GetName(0).StartsWith("Microsoft SQL Server", StringComparison.Ordinal))
                    {
                        plan = XDocument.Parse(reader.GetString(0)).ToString(SaveOptions.DisableFormatting);
                    }
                    else
                    {
                        rows++;
                    }
                }
            }
            while (await reader.NextResultAsync(CancellationToken.None));
        }

        return (plan, reads, rows);
    }

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
