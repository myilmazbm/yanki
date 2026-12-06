using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Data;

namespace Yanki.Seed;

/// <summary>
/// <c>yanki-seed reads</c> (M4 line 8, "the reads that changed, before and after"; docs/m4-measurements.md): the method of
/// m4-files-message's <c>HotPathBenchmark</c> as a command, on a database <c>yanki-seed</c> seeded. In process, through
/// the product's own data layer on one connection at a time: a text send in the busiest group, the <c>/sync</c> rows of
/// the user with the most memberships, the latest history page of that group, the catch-up read of the 500 most recent
/// messages; and, on a build with file messages, the catch-up read of 500 file messages of ten attachments each (the
/// second file of this command, <c>ReadsBenchFiles.cs</c>). Each step: a warm-up, then the measured repetitions, p50 /
/// p90 / p99 / mean; the catch-up reads with their logical reads from <c>sys.dm_exec_query_stats</c>.
/// </summary>
/// <remarks>
/// It never migrates: "before" runs on the build before M4 against the database as it is (that build's command is this
/// file and the dispatch line cherry-picked, without <c>ReadsBenchFiles.cs</c>), "after" on M4's build after
/// <c>yanki migrate</c>. It writes: the sends (warm-up and measured, every round) go into the busiest group, and the file
/// part adds 5,000 clean attachment rows and 500 file messages per round; the report says how many.
/// </remarks>
internal static partial class ReadsBench
{
    public static async Task<int> RunAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        int warmup = arguments.Int("--warmup", 300);
        int measured = arguments.Int("--measured", 3_000);
        int rounds = arguments.Int("--rounds", 2);
        string? reportPath = arguments.String("--report");
        arguments.String("--connection");
        List<string> unused = [.. arguments.Unused()];
        if (unused.Count > 0)
        {
            await error.WriteLineAsync($"Unknown option(s) for 'reads': {string.Join(", ", unused)}.");
            return 2;
        }

        if (warmup < 0 || measured < 1 || rounds < 1)
        {
            await error.WriteLineAsync("--warmup must be 0 or more, --measured and --rounds 1 or more.");
            return 2;
        }

        // Only a database this tool seeded: the command writes into it.
        await database.RequireMarkedAsync(cancellationToken);
        await using ServiceProvider services = Open(database.ConnectionString);
        Population population = await PopulateAsync(database, cancellationToken);
        await output.WriteLineAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"reads: group of {population.HotMessages} messages and {population.Members.Length} members; /sync user of {population.SyncRows} memberships."));

        var bench = new Context(services, database.ConnectionString, population, warmup, measured, output);
        List<Func<int, Task>> steps =
        [
            round => bench.SendAsync(round),
            round => bench.MeasureAsync(round, "sync rows", population.SyncRows, () => bench.Reader.ReadSyncAsync(population.SyncUser, cancellationToken)),
            round => bench.MeasureAsync(round, "history page, latest 50", 50, () => bench.Reader.ReadHistoryAsync(population.Hot, population.Members[1 % population.Members.Length], new HistoryQuery(HistoryDirection.Latest, 0, 50), cancellationToken)),
            round => bench.CatchUpAsync(round, cancellationToken),
        ];
        AddFileSteps(steps, bench, cancellationToken);
        var clock = Stopwatch.StartNew();
        for (int round = 1; round <= rounds; round++)
        {
            foreach (Func<int, Task> step in steps)
            {
                await step(round);
            }
        }

        if (reportPath is not null)
        {
            await using FileStream file = File.Create(reportPath);
            await using var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("tool", "yanki-seed reads");
            json.WriteString("format", "yanki-seed-reads/1");
            json.WriteString("generatedUtc", DateTime.UtcNow);
            json.WriteString("build", typeof(IChatMessageWriter).Assembly.GetName().Version?.ToString());
            json.WriteBoolean("fileSteps", steps.Count > 4);
            json.WriteString("method", "in process, the product's data layer (IChatMessageWriter, IConversationReader, IDeliveryReader), one call at a time; per step a warm-up then the measured calls (m4-files-message's HotPathBenchmark)");
            json.WriteNumber("warmup", warmup);
            json.WriteNumber("measured", measured);
            json.WriteNumber("rounds", rounds);
            json.WriteStartObject("population");
            json.WriteNumber("groupMessages", population.HotMessages);
            json.WriteNumber("groupMembers", population.Members.Length);
            json.WriteNumber("syncUserMemberships", population.SyncRows);
            json.WriteEndObject();
            json.WriteStartObject("written");
            json.WriteNumber("textMessages", bench.TextMessagesWritten);
            json.WriteNumber("fileMessages", bench.FileMessagesWritten);
            json.WriteNumber("attachmentRows", bench.AttachmentRowsWritten);
            json.WriteEndObject();
            json.WriteNumber("seconds", Math.Round(clock.Elapsed.TotalSeconds, 1));
            json.WriteStartArray("steps");
            foreach (StepResult result in bench.Results)
            {
                result.Write(json);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return 0;
    }

    /// <summary>The file message steps (M4's build: <c>ReadsBenchFiles.cs</c>); a build without that file has none.</summary>
    static partial void AddFileSteps(List<Func<int, Task>> steps, Context bench, CancellationToken cancellationToken);

    private static ServiceProvider Open(string connectionString)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Database:ConnectionString"] = connectionString,
                ["Yanki:Database:CommandTimeoutSeconds"] = "60",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(TimeProvider.System);
        services.AddYankiData(configuration);
        return services.BuildServiceProvider();
    }

    /// <summary>The busiest group (most messages), its members, and the user with the most memberships.</summary>
    private static async Task<Population> PopulateAsync(SeedDatabase database, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        Guid hot;
        long messages;
        await using (var find = new SqlCommand("SELECT TOP (1) id, last_seq FROM dbo.conversations WHERE type = 1 AND archived = 0 ORDER BY last_seq DESC, id;", connection))
        await using (SqlDataReader row = await find.ExecuteReaderAsync(cancellationToken))
        {
            if (!await row.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("The database has no group conversation to send into.");
            }

            hot = row.GetGuid(0);
            messages = row.GetInt64(1);
        }

        var members = new List<Guid>();
        await using (var read = new SqlCommand("SELECT user_id FROM dbo.conversation_members WHERE conversation_id = @c ORDER BY user_id;", connection))
        {
            read.Parameters.AddWithValue("@c", hot);
            await using SqlDataReader rows = await read.ExecuteReaderAsync(cancellationToken);
            while (await rows.ReadAsync(cancellationToken))
            {
                members.Add(rows.GetGuid(0));
            }
        }

        await using var busiest = new SqlCommand("SELECT TOP (1) user_id, COUNT(*) FROM dbo.conversation_members GROUP BY user_id ORDER BY COUNT(*) DESC, user_id;", connection);
        await using SqlDataReader top = await busiest.ExecuteReaderAsync(cancellationToken);
        await top.ReadAsync(cancellationToken);
        return new Population(hot, messages, [.. members], top.GetGuid(0), top.GetInt32(1));
    }

    internal sealed record Population(Guid Hot, long HotMessages, Guid[] Members, Guid SyncUser, int SyncRows);

    /// <summary>One measured step: its distribution, and for the catch-up reads the logical reads per execution.</summary>
    internal sealed record StepResult(int Round, string Name, int Rows, double[] SortedMs, double? LogicalReadsPerRead, long? Executions)
    {
        public double At(double q) => SortedMs[Math.Clamp((int)(SortedMs.Length * q), 0, SortedMs.Length - 1)];

        public void Write(Utf8JsonWriter json)
        {
            json.WriteStartObject();
            json.WriteNumber("round", Round);
            json.WriteString("name", Name);
            json.WriteNumber("rows", Rows);
            json.WriteNumber("calls", SortedMs.Length);
            json.WriteNumber("p50Ms", Math.Round(At(0.50), 3));
            json.WriteNumber("p90Ms", Math.Round(At(0.90), 3));
            json.WriteNumber("p99Ms", Math.Round(At(0.99), 3));
            json.WriteNumber("meanMs", Math.Round(SortedMs.Average(), 3));
            if (LogicalReadsPerRead is { } reads)
            {
                json.WriteNumber("logicalReadsPerRead", Math.Round(reads));
                json.WriteNumber("readsCounted", Executions ?? 0);
            }

            json.WriteEndObject();
        }
    }

    /// <summary>What the steps share.</summary>
    internal sealed class Context(ServiceProvider services, string connectionString, Population population, int warmup, int measured, TextWriter output)
    {
        public const int CatchUp = 500;

        private int _next;

        public string ConnectionString => connectionString;

        public Population Population => population;

        public IChatMessageWriter Writer { get; } = services.GetRequiredService<IChatMessageWriter>();

        public IConversationReader Reader { get; } = services.GetRequiredService<IConversationReader>();

        public IDeliveryReader Delivery { get; } = services.GetRequiredService<IDeliveryReader>();

        public List<StepResult> Results { get; } = [];

        public long TextMessagesWritten { get; private set; }

        public long FileMessagesWritten { get; set; }

        public long AttachmentRowsWritten { get; set; }

        /// <summary>A member of the group in turn (the senders rotate as in the benchmark).</summary>
        public Guid NextMember() => population.Members[_next++ % population.Members.Length];

        /// <summary>When this round's send step began (less 5 ms): its sends are the catch-up read's rows.</summary>
        public DateTime SendStartUtc { get; private set; }

        public async Task SendAsync(int round)
        {
            SendStartUtc = DateTime.UtcNow.AddMilliseconds(-5);
            await MeasureAsync(round, "send, text", 1, async () =>
            {
                AppendResult result = await Writer.AppendAsync(
                    new ChatAppendRequest(population.Hot, NextMember(), Core.Ids.UuidV7.Shared.Next(), "Merhaba, toplantı saat üçte; gündem ekte.", null),
                    CancellationToken.None);
                TextMessagesWritten++;
                return result.Status == AppendStatus.Appended ? result : throw new InvalidOperationException(result.Status.ToString());
            });
        }

        public async Task CatchUpAsync(int round, CancellationToken cancellationToken)
        {
            // As the benchmark: from the start of this round's sends, whose first 500 the read returns.
            DateTime since = SendStartUtc;
            Dictionary<string, (long Reads, long Executions)> before = await CatchUpReadsAsync(cancellationToken);
            await MeasureAsync(round, "catch-up read, 500 recent", CatchUp, () => Delivery.ReadRecentAsync(since, null, CatchUp, cancellationToken));
            Note(await CatchUpReadsAsync(cancellationToken), before);
        }

        public async Task MeasureAsync<T>(int round, string name, int rows, Func<Task<T>> operation)
        {
            for (int i = 0; i < warmup; i++)
            {
                await operation();
            }

            double[] samples = new double[measured];
            for (int i = 0; i < measured; i++)
            {
                long started = Stopwatch.GetTimestamp();
                await operation();
                samples[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }

            Array.Sort(samples);
            var result = new StepResult(round, name, rows, samples, null, null);
            Results.Add(result);
            await output.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"r{round} {name}: p50 {result.At(0.5):F3} ms p90 {result.At(0.9):F3} ms p99 {result.At(0.99):F3} ms mean {samples.Average():F3} ms"));
        }

        /// <summary>
        /// Puts the logical reads of the catch-up statement between two readings on the last result. Counted per cache
        /// entry (plan and its creation time): an entry that appeared between the readings counts whole (the statement
        /// recompiled after the rows it reads changed), one in both counts its difference.
        /// </summary>
        public void Note(Dictionary<string, (long Reads, long Executions)> after, Dictionary<string, (long Reads, long Executions)> before)
        {
            long reads = 0;
            long executions = 0;
            foreach ((string entry, (long Reads, long Executions) now) in after)
            {
                (long Reads, long Executions) then = before.GetValueOrDefault(entry);
                reads += now.Reads - then.Reads;
                executions += now.Executions - then.Executions;
            }

            StepResult last = Results[^1];
            Results[^1] = last with
            {
                LogicalReadsPerRead = executions > 0 ? reads / (double)executions : null,
                Executions = executions,
            };
        }

        /// <summary>
        /// The catch-up statement's logical reads and executions so far, per plan cache entry (<c>sys.dm_exec_query_stats</c>;
        /// its text is unique; the plan's database attribute keeps other databases' runs of the same statement out).
        /// </summary>
        public async Task<Dictionary<string, (long Reads, long Executions)>> CatchUpReadsAsync(CancellationToken cancellationToken)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(
                """
                SELECT CONVERT(varchar(130), qs.plan_handle, 1) + '|' + CONVERT(varchar(40), qs.creation_time, 126) + '|'
                       + CONVERT(varchar(12), qs.statement_start_offset),
                       qs.total_logical_reads, qs.execution_count
                FROM sys.dm_exec_query_stats AS qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS t
                CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
                WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.value) = DB_ID()
                  AND t.text LIKE N'%WHERE i.id >= @bound%' AND t.text NOT LIKE N'%dm_exec_query_stats%';
                """,
                connection);
            var entries = new Dictionary<string, (long Reads, long Executions)>(StringComparer.Ordinal);
            await using SqlDataReader row = await command.ExecuteReaderAsync(cancellationToken);
            while (await row.ReadAsync(cancellationToken))
            {
                entries[row.GetString(0)] = (row.GetInt64(1), row.GetInt64(2));
            }

            return entries;
        }
    }
}
