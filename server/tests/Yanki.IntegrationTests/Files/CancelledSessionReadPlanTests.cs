using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Yanki.Files.Sweeping;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// The sweeper's read of cancelled sessions before their expiry (m4-share-outage-polish, the lead's decision 3) is one
/// range seek of the clustered key, on a table of realistic size: 200,000 sessions opened over the last 26 hours (one of
/// every 200 cancelled, one of five open, the rest completed). upload_sessions has no index on <c>state</c>; the read walks
/// the ids (UUIDv7, time-ordered) from the oldest that can still be before its expiry. The actual plan is pinned; its
/// reads and time are written to the output (diagnostic: LocalDB on a shared machine).
/// </summary>
public sealed class CancelledSessionReadPlanTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Sessions = 200_000;

    [RequiresSqlServerFact]
    public async Task The_cancelled_session_read_is_one_seek_of_the_clustered_key()
    {
        DateTime now = DateTime.UtcNow;
        await SeedAsync(now);
        DateTime cutoff = now - TimeSpan.FromHours(1);
        DateTime openedFrom = cutoff - TimeSpan.FromHours(24) - TimeSpan.FromHours(1);

        // With the cancelled sessions there (a page of 100 is found early), and without any (the whole range is read).
        foreach (bool anyCancelled in new[] { true, false })
        {
            if (!anyCancelled)
            {
                await ExecuteAsync("UPDATE upload_sessions SET state = 1 WHERE state = 2;");
            }

            (string plan, long reads, int rows) = await RunAsync(cutoff, openedFrom, statistics: true);
            Assert.Contains("PK_upload_sessions", plan, StringComparison.Ordinal);
            Assert.Contains("PhysicalOp=\"Clustered Index Seek\"", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("PhysicalOp=\"Clustered Index Scan\"", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("PhysicalOp=\"Index Scan\"", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("PhysicalOp=\"Sort\"", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("PhysicalOp=\"Key Lookup\"", plan, StringComparison.Ordinal);
            Assert.Equal(anyCancelled ? 100 : 0, rows);

            var ms = new double[21];
            for (int i = 0; i < ms.Length; i++)
            {
                long started = Stopwatch.GetTimestamp();
                _ = await RunAsync(cutoff, openedFrom, statistics: false);
                ms[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }

            Array.Sort(ms);
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"cancelled sessions {(anyCancelled ? "present (one in 200)" : "absent")}: {rows} rows, {reads} logical reads, median {ms[10]:F1} ms, max {ms[^1]:F1} ms (21 runs, warm, {Sessions} sessions over 26 h, LocalDB)"));
        }
    }

    private async Task SeedAsync(DateTime now)
    {
        // Ids made as UUIDv7 are: the 48-bit millisecond time, then random bytes (CONVERT of a bigint to binary(6) keeps its
        // low six bytes, big-endian). Sessions evenly over the last 26 hours, the oldest already past expiry plus the margin.
        long newest = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        long span = (long)TimeSpan.FromHours(26).TotalMilliseconds;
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
            new SqlParameter("@start", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = now - TimeSpan.FromHours(26) });
    }

    private async Task<(string Plan, long Reads, int Rows)> RunAsync(DateTime cutoff, DateTime openedFrom, bool statistics)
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

        // The statement as the sweeper sends it, with its parameters' types.
        await using var command = new SqlCommand(FileSweepStore.ReadCancelledSessionsStatement, connection);
        command.Parameters.Add("@limit", System.Data.SqlDbType.Int).Value = FileSweeper.BatchSize;
        command.Parameters.Add(new SqlParameter("@cutoff", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = cutoff });
        command.Parameters.Add("@floor", System.Data.SqlDbType.Binary, 16).Value = FileSweepStore.IdFloor(openedFrom);
        command.Parameters.Add("@afterId", System.Data.SqlDbType.Binary, 16).Value = new byte[16];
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
