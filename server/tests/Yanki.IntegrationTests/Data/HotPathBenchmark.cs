using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// M4 (m4-files-message, plan §1.3 line 8): the four reads the file message changes and the send, before and after, on
/// a database large enough to show a regression: one hot conversation of 1,000,000 messages (100 file messages with
/// one attachment each in a range of their own), 2,000 other groups of 500 messages each, 200,000 attachments bound to
/// file messages among those, every user in about fifty conversations. Runs only with <c>YANKI_BENCH=1</c> and
/// <c>YANKI_BENCH_DB</c> (a database name on the test server that this benchmark creates, fills once and keeps, so that
/// the same rows serve the build before the change and the build after it); prints its numbers. The same file runs on
/// both builds; file sends are measured by <c>FileSendBenchmark</c> (after only). The catch-up read is also measured over
/// 500 file messages of ten attachments each, beside the 500 text rows, both with their logical reads (after only: the
/// build before has no file message; on the build before, that part fails at its first send).
/// </summary>
public sealed class HotPathBenchmark(ITestOutputHelper output)
{
    internal const int HotMessages = 1_000_000;
    internal const int OtherGroups = 2_000;
    internal const int OtherMessages = 500;
    internal const int Users = 200;
    internal const long FileRangeFrom = 500_001;
    internal const int FileRange = 100;

    private const int Warmup = 300;
    private const int Measured = 3_000;

    internal static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal)
        && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("YANKI_BENCH_DB"));

    [Fact]
    public async Task Send_sync_row_history_page_and_catch_up_read()
    {
        if (!Enabled)
        {
            return;
        }

        CancellationToken ct = CancellationToken.None;
        await using ServiceProvider services = await BenchDatabase.OpenAsync(ct);
        BenchDatabase.Population population = await BenchDatabase.PopulateAsync(services, output, ct);
        var writer = services.GetRequiredService<IChatMessageWriter>();
        var reader = services.GetRequiredService<IConversationReader>();
        var delivery = services.GetRequiredService<IDeliveryReader>();
        Guid hot = population.Hot;
        Guid[] members = population.HotMembers;

        for (int round = 1; round <= 2; round++)
        {
            int next = 0;
            DateTime sendStart = DateTime.UtcNow.AddMilliseconds(-5);
            await MeasureAsync($"r{round} send, text, hot conversation", async () =>
            {
                AppendResult result = await writer.AppendAsync(
                    new ChatAppendRequest(hot, members[next++ % members.Length], Guid.NewGuid(), "Merhaba, toplantı saat üçte; gündem ekte.", null), ct);
                return result.Status == AppendStatus.Appended ? result : throw new InvalidOperationException(result.Status.ToString());
            });

            await MeasureAsync($"r{round} /sync rows of a user in {population.SyncRows} conversations", () => reader.ReadSyncAsync(population.SyncUser, ct));
            await MeasureAsync($"r{round} history page, latest 50, text", () => reader.ReadHistoryAsync(hot, members[1], new HistoryQuery(HistoryDirection.Latest, 0, 50), ct));
            await MeasureAsync($"r{round} history page, 50 of 1M, file messages", () => reader.ReadHistoryAsync(hot, members[1], new HistoryQuery(HistoryDirection.Before, FileRangeFrom + 50, 50), ct));
            (long Reads, long Executions) before = await CatchUpReadsAsync(ct);
            await MeasureAsync($"r{round} catch-up read, 500 recent", () => delivery.ReadRecentAsync(sendStart, null, 500, ct));
            WriteReads($"r{round} catch-up read, 500 recent", before, await CatchUpReadsAsync(ct));

            // The same read over 500 file messages of ten attachments each (the most a message carries): the last 500
            // messages after fileStart are exactly these sends (after only: the build before has no file message).
            Guid[] pool = await FileMessageSeed.InsertAsync(
                BenchDatabase.ConnectionString,
                DateTime.UtcNow,
                ct,
                [.. Enumerable.Range(0, CatchUpFiles * FilesPerMessage).Select(i => new FileMessageSeed.Row(hot, members[i / FilesPerMessage % members.Length]))]);
            DateTime fileStart = DateTime.UtcNow.AddMilliseconds(-5);
            for (int i = 0; i < CatchUpFiles; i++)
            {
                AppendResult sent = await writer.AppendAsync(
                    new ChatAppendRequest(hot, members[i % members.Length], Guid.NewGuid(), "Çalışma planı ekte.", null, AttachmentIds: pool[(i * FilesPerMessage)..((i + 1) * FilesPerMessage)]),
                    ct);
                if (sent.Status != AppendStatus.Appended)
                {
                    throw new InvalidOperationException(sent.Status.ToString());
                }
            }

            before = await CatchUpReadsAsync(ct);
            await MeasureAsync($"r{round} catch-up read, 500 recent file messages x {FilesPerMessage} attachments", async () =>
            {
                RecentPage page = await delivery.ReadRecentAsync(fileStart, null, CatchUpFiles, ct);
                return page.Messages.Count == CatchUpFiles && page.Messages[^1].Message.Attachments is { Count: FilesPerMessage }
                    ? page
                    : throw new InvalidOperationException("The catch-up read did not return the file messages.");
            });
            WriteReads($"r{round} catch-up read, 500 recent file messages", before, await CatchUpReadsAsync(ct));
        }
    }

    private const int CatchUpFiles = 500;
    private const int FilesPerMessage = 10;

    // The catch-up statement's logical reads and executions so far (sys.dm_exec_query_stats; its text is unique; the plan's
    // own database attribute keeps other databases' runs of the same statement on the shared instance out).
    private static async Task<(long Reads, long Executions)> CatchUpReadsAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(BenchDatabase.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand(
            """
            SELECT ISNULL(SUM(qs.total_logical_reads), 0), ISNULL(SUM(qs.execution_count), 0)
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.value) = DB_ID()
              AND t.text LIKE N'%WHERE i.id >= @bound%' AND t.text NOT LIKE N'%dm_exec_query_stats%';
            """,
            connection);
        await using SqlDataReader row = await command.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return (row.GetInt64(0), row.GetInt64(1));
    }

    // The sums count only while the statement's plan stays cached (the rows of sys.dm_exec_query_stats go with it): fewer
    // executions than the measurement's calls mean the cache dropped the plan during the run, and the difference is
    // not a measurement.
    private void WriteReads(string name, (long Reads, long Executions) before, (long Reads, long Executions) after)
    {
        if (after.Executions - before.Executions < Warmup + Measured)
        {
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{name}: logical reads not measured: the plan cache did not keep the statement's plan for the run ({after.Executions - before.Executions} executions counted, {Warmup + Measured} calls)"));
            return;
        }

        long executions = after.Executions - before.Executions;
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{name}: logical reads per read {(after.Reads - before.Reads) / (double)executions:F0} ({after.Executions - before.Executions} reads)"));
    }

    internal async Task MeasureAsync<T>(string name, Func<Task<T>> operation)
    {
        for (int i = 0; i < Warmup; i++)
        {
            await operation();
        }

        var samples = new double[Measured];
        for (int i = 0; i < Measured; i++)
        {
            long started = Stopwatch.GetTimestamp();
            await operation();
            samples[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        Array.Sort(samples);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{name}: p50 {samples[Measured / 2]:F3} ms p90 {samples[(int)(Measured * 0.90)]:F3} ms p99 {samples[(int)(Measured * 0.99)]:F3} ms mean {samples.Average():F3} ms"));
    }
}

/// <summary>The benchmark's own database: created and migrated on first use, filled once with set-based statements.</summary>
internal static class BenchDatabase
{
    public sealed record Population(Guid Hot, Guid[] HotMembers, Guid SyncUser, int SyncRows);

    /// <summary>The benchmark database on the test server (<c>YANKI_BENCH_DB</c>).</summary>
    public static string ConnectionString => new SqlConnectionStringBuilder
    {
        DataSource = Environment.GetEnvironmentVariable(YankiDatabaseFixture.ServerVariable) is { Length: > 0 } s ? s : YankiDatabaseFixture.DefaultServer,
        InitialCatalog = Environment.GetEnvironmentVariable("YANKI_BENCH_DB"),
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        Encrypt = false,
        MaxPoolSize = 200,
    }.ConnectionString;

    public static async Task<ServiceProvider> OpenAsync(CancellationToken ct)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Database:ConnectionString"] = ConnectionString,
                ["Yanki:Database:CommandTimeoutSeconds"] = "60",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(TimeProvider.System);
        services.AddYankiData(configuration);
        ServiceProvider provider = services.BuildServiceProvider();
        await using (AsyncServiceScope scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateAsync(ct);
        }

        return provider;
    }

    public static async Task<Population> PopulateAsync(IServiceProvider services, ITestOutputHelper output, CancellationToken ct)
    {
        await using SqlConnection connection = await services.GetRequiredService<SqlConnectionSource>().OpenAsync(ct);

        Guid hot;
        await using (var find = new SqlCommand("SELECT id FROM conversations WHERE title = N'bench-hot' AND last_seq > 0;", connection))
        {
            hot = await find.ExecuteScalarAsync(ct) is Guid found ? found : Guid.Empty;
        }

        if (hot == Guid.Empty)
        {
            var started = Stopwatch.StartNew();
            Guid[] users = await CreateUsersAsync(services, ct);
            var conversations = services.GetRequiredService<IConversationWriter>();
            hot = (await conversations.CreateGroupAsync(new GroupCreateRequest(users[0], Guid.NewGuid(), users[1..20], "bench-hot"), ct)).Conversation!.Id;
            var random = new Random(4);
            for (int g = 0; g < HotPathBenchmark.OtherGroups; g++)
            {
                Guid owner = users[random.Next(users.Length)];
                Guid[] others = [.. Enumerable.Range(0, 5).Select(_ => users[random.Next(users.Length)]).Where(u => u != owner).Distinct()];
                await conversations.CreateGroupAsync(new GroupCreateRequest(owner, Guid.NewGuid(), others, "bench-other"), ct);
            }

            await ExecuteAsync(connection, FillSql, ct);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"populated in {started.Elapsed.TotalSeconds:F0} s"));
        }

        Guid[] members;
        await using (var read = new SqlCommand("SELECT user_id FROM conversation_members WHERE conversation_id = @c ORDER BY user_id;", connection))
        {
            read.Parameters.AddWithValue("@c", hot);
            var list = new List<Guid>();
            await using SqlDataReader rows = await read.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                list.Add(rows.GetGuid(0));
            }

            members = [.. list];
        }

        Guid syncUser;
        int syncRows;
        await using (var busiest = new SqlCommand(
            "SELECT TOP (1) user_id, COUNT(*) FROM conversation_members GROUP BY user_id ORDER BY COUNT(*) DESC, user_id;", connection))
        await using (SqlDataReader row = await busiest.ExecuteReaderAsync(ct))
        {
            await row.ReadAsync(ct);
            syncUser = row.GetGuid(0);
            syncRows = row.GetInt32(1);
        }

        return new Population(hot, members, syncUser, syncRows);
    }

    private static async Task<Guid[]> CreateUsersAsync(IServiceProvider services, CancellationToken ct)
    {
        await using AsyncServiceScope scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        DateTime now = DateTime.UtcNow;
        var source = new IdentitySource
        {
            Kind = IdentitySourceKind.Local,
            Name = "bench",
            HomeDomain = "yanki.test",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.IdentitySources.Add(source);
        await db.SaveChangesAsync(ct);
        var users = new User[HotPathBenchmark.Users];
        for (int i = 0; i < users.Length; i++)
        {
            users[i] = new User
            {
                IdentitySourceId = source.Id,
                HomeDomain = "yanki.test",
                UserName = "bench" + i.ToString(CultureInfo.InvariantCulture),
                DisplayName = "bench " + i.ToString(CultureInfo.InvariantCulture),
                State = UserState.Active,
                CreatedAt = now,
                UpdatedAt = now,
            };
        }

        db.Users.AddRange(users);
        await db.SaveChangesAsync(ct);
        return [.. users.Select(static u => u.Id)];
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 3_600 };
        await command.ExecuteNonQueryAsync(ct);
    }

    // Set-based fill (not a hot path: table variables are fine here). Message ids are UUIDv7-shaped and time-ordered (the
    // 48-bit millisecond first), all in the past, so the catch-up read finds only what the benchmark sends.
    private static readonly string FillSql = string.Create(CultureInfo.InvariantCulture, $"""
        SET NOCOUNT ON;
        DECLARE @hot uniqueidentifier = (SELECT id FROM conversations WHERE title = N'bench-hot');
        DECLARE @t0 bigint = DATEDIFF_BIG(millisecond, '1970-01-01', SYSUTCDATETIME()) - CONVERT(bigint, 40) * 24 * 3600 * 1000;
        DECLARE @members TABLE (k int PRIMARY KEY, user_id uniqueidentifier);
        INSERT INTO @members SELECT ROW_NUMBER() OVER (ORDER BY user_id) - 1, user_id FROM conversation_members WHERE conversation_id = @hot;
        DECLARE @n int = (SELECT COUNT(*) FROM @members);

        WITH n AS (SELECT TOP ({HotPathBenchmark.HotMessages}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                   FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c)
        INSERT INTO messages (conversation_id, seq, id, sender_id, kind, parent_id, body, metadata, client_msg_id, rev, edited_at, deleted_at, created_at)
        SELECT @hot, n.i, CONVERT(binary(6), @t0 + n.i) + CONVERT(binary(10), NEWID()), m.user_id,
               CASE WHEN n.i BETWEEN {HotPathBenchmark.FileRangeFrom} AND {HotPathBenchmark.FileRangeFrom + HotPathBenchmark.FileRange - 1} THEN 2 ELSE 0 END,
               NULL, N'Merhaba, toplantı saat üçte; gündem ekte. ' + CONVERT(nvarchar(20), n.i), NULL, NEWID(), NULL, NULL, NULL,
               DATEADD(millisecond, CONVERT(int, n.i % 86400000), DATEADD(day, -40, SYSUTCDATETIME()))
        FROM n JOIN @members AS m ON m.k = n.i % @n;
        UPDATE conversations SET last_seq = {HotPathBenchmark.HotMessages}, last_message_at = SYSUTCDATETIME() WHERE id = @hot;

        WITH n AS (SELECT TOP ({HotPathBenchmark.OtherMessages}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b),
             c AS (SELECT id, ROW_NUMBER() OVER (ORDER BY id) AS r FROM conversations WHERE title = N'bench-other')
        INSERT INTO messages (conversation_id, seq, id, sender_id, kind, parent_id, body, metadata, client_msg_id, rev, edited_at, deleted_at, created_at)
        SELECT c.id, n.i, CONVERT(binary(6), @t0 + {HotPathBenchmark.HotMessages} + c.r * {HotPathBenchmark.OtherMessages} + n.i) + CONVERT(binary(10), NEWID()),
               (SELECT TOP (1) cm.user_id FROM conversation_members AS cm WHERE cm.conversation_id = c.id ORDER BY cm.user_id),
               CASE WHEN n.i % 5 = 0 THEN 2 ELSE 0 END,
               NULL, N'Kısa bir mesaj ' + CONVERT(nvarchar(20), n.i), NULL, NEWID(), NULL, NULL, NULL, DATEADD(day, -39, SYSUTCDATETIME())
        FROM c CROSS JOIN n;
        UPDATE conversations SET last_seq = {HotPathBenchmark.OtherMessages}, last_message_at = SYSUTCDATETIME() WHERE title = N'bench-other';

        -- One attachment per file message (the hot range and every fifth message of the others): about 200,100 rows.
        INSERT INTO attachments (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key, stored_at,
                                 file_name, media_type, size_bytes, sha256, scan_status, scan_detail, scanned_at, scanned_by, has_preview,
                                 placeholder, width, height, created_at, deleted_at, content_deleted_at)
        SELECT x.id, 0, NULL, m.conversation_id, m.sender_id, m.id, 0,
               'files/2026/11/' + LOWER(CONVERT(varchar(32), x.id, 2)), SYSUTCDATETIME(),
               N'Çalışma planı ' + CONVERT(nvarchar(20), m.seq) + N'.pdf', 'application/pdf', 123456, NULL, 1, NULL, SYSUTCDATETIME(), N'bench', 0,
               NULL, NULL, NULL, SYSUTCDATETIME(), NULL, NULL
        FROM messages AS m
        CROSS APPLY (SELECT CONVERT(binary(6), DATEDIFF_BIG(millisecond, '1970-01-01', m.created_at)) + CONVERT(binary(10), NEWID()) AS id) AS x
        WHERE m.kind = 2;

        UPDATE STATISTICS messages;
        UPDATE STATISTICS attachments;
        """);
}
