using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// One user in thousands of groups, DMs, teams and team channels, many users in a few: the distribution that makes the
/// optimizer pick a scan when it compiles for the heavy one. The DMs and channels give every join of the /sync read
/// (<c>dm_pairs</c>, <c>teams</c>) rows to find, and <c>dm_pairs</c> enough rows that scanning it shows. Plus a channel
/// of <see cref="BigMessages"/> messages and a small group, each with two changed messages at the top (revs 1 and 2) and
/// reactions on the top message (<see cref="BigReactions"/> and one); a team with <see cref="BigTeamChannels"/> channels
/// and one with a single channel. The fixture of <see cref="PlanStabilityTests"/>.
/// </summary>
public sealed class SkewedPlanPopulation : IAsyncLifetime
{
    public const int Groups = 40_000;
    public const int HeavyGroups = 24_000;
    public const int OrdinaryGroups = 10;
    public const int Teams = 10_000;
    public const int HeavyTeams = 8_000;
    public const int OrdinaryTeams = 2;
    public const int HeavyDms = 4_000;
    public const int OrdinaryDms = 3;
    public const int Channels = 6_000;
    public const int HeavyChannels = 3_000;
    public const int OrdinaryChannels = 2;
    public const int BigMessages = 30_000;
    public const int SmallMessages = 3;
    public const int BigReactions = 3_000;
    public const int BigTeamChannels = 1_000;

    /// <summary>The heavy user's conversation memberships: groups, DMs, channels and the two changed conversations.</summary>
    public const int HeavyMemberships = HeavyGroups + HeavyDms + HeavyChannels + 2;

    /// <summary>The ordinary user's conversation memberships, counted the same way.</summary>
    public const int OrdinaryMemberships = OrdinaryGroups + OrdinaryDms + OrdinaryChannels + 2;

    private const int OrdinaryUsers = 200;

    // Each DM partner also has a DM with the next PartnerChain partners: dm_pairs rows nobody of the tests reads.
    private const int PartnerChain = 4;

    private static readonly CancellationToken Ct = CancellationToken.None;

    public YankiDatabaseFixture Fixture { get; } = new();

    public Guid Heavy { get; } = Guid.CreateVersion7();

    public Guid Ordinary { get; private set; }

    public Guid Big { get; } = Guid.CreateVersion7();

    public Guid Small { get; } = Guid.CreateVersion7();

    /// <summary>The top message of <see cref="Big"/>: <see cref="BigReactions"/> reactions "x".</summary>
    public Guid BigTopMessage { get; private set; }

    /// <summary>The top message of <see cref="Small"/>: one reaction "x".</summary>
    public Guid SmallTopMessage { get; private set; }

    /// <summary>A team of the heavy user with <see cref="BigTeamChannels"/> channels.</summary>
    public Guid BigTeam { get; private set; }

    /// <summary>A team of the heavy user with one channel.</summary>
    public Guid SmallTeam { get; private set; }

    public async Task InitializeAsync()
    {
        await Fixture.InitializeAsync();
        if (YankiDatabaseFixture.SkipDatabaseTests)
        {
            return;
        }

        await SeedAsync();
    }

    public Task DisposeAsync() => Fixture.DisposeAsync();

    /// <summary>
    /// How many times one order is taken at most, whatever the reason of each retake (the cache did not keep the plan
    /// across the take's three calls, or the judged run was over the bound).
    /// </summary>
    public const int MaxTakes = 12;

    /// <summary>
    /// The pause of the test before it takes an order again after a measured take over the bound. With SQL Server short of
    /// memory every call reads several times its normal amount for a while (an episode); the episodes seen lasted from
    /// one call to about 150 ms, and every call made a second after one read the normal amount. A plan that is bad for the
    /// second caller reads too much in every take, however long the pause.
    /// </summary>
    public static readonly TimeSpan OverBoundPause = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Clears this database's plan cache, runs <paramref name="heavy"/> (it compiles the statement) and then
    /// <paramref name="ordinary"/> twice, and checks the ordinary caller's second run; then the other order, checking the
    /// heavy caller's. The bound is a generous per-row cost of the pinned plan (a few seeks per row plus a constant), far
    /// below a scan of the population's tables.
    /// </summary>
    /// <remarks>
    /// The claim is about the plan, so it is judged on the plan's steady cost: the second caller's second run of the first
    /// caller's plan. The first run is not judged, but its reads are written to <paramref name="output"/> beside the judged
    /// ones in every measured take, and named in the failure. An order is a measurement of the claim only when the second
    /// caller's runs used the plan the first call compiled (see <see cref="TakeOrderAsync"/>).
    /// With SQL Server short of memory, every call has been seen to read several times its normal amount for a while, on
    /// the same cached plan (an episode in time, not a property of the plan). So a reading over the bound is taken again:
    /// a measured take within the bound settles the order, and the order fails as a bad plan only when every measured take
    /// was over the bound. A plan that is bad for the second caller reads too much on every run, so it fails in every take.
    /// A take that is not a measurement is taken again too, and an order with no measured take fails saying "not measured"
    /// and what each take saw, not with a number of reads. All retakes of an order, whatever their reason, count against
    /// <see cref="MaxTakes"/>; each retake, its reason and the readings of a take over the bound are written to
    /// <paramref name="output"/>. The bound itself is the same in every take.
    /// </remarks>
    public async Task AssertBothOrdersAsync(
        ITestOutputHelper output, string statement, Func<Task> heavy, Func<Task> ordinary, int heavyRows, int ordinaryRows)
    {
        string? ordinaryAfterHeavy = await TakeOrderAsync(
            output, "ordinary caller after a heavy compile", statement, heavy, ordinary, Bound(ordinaryRows));
        string? heavyAfterOrdinary = await TakeOrderAsync(
            output, "heavy caller after an ordinary compile", statement, ordinary, heavy, Bound(heavyRows));

        string[] failures = [.. new[] { ordinaryAfterHeavy, heavyAfterOrdinary }.OfType<string>()];
        if (failures.Length > 0)
        {
            Assert.Fail(string.Join(Environment.NewLine, failures));
        }

        static long Bound(int rows) => (6L * rows) + 30;
    }

    /// <summary>
    /// Takes one order until a measured take is within <paramref name="bound"/>, at most <see cref="MaxTakes"/> times.
    /// Each take clears the database's plan cache, runs <paramref name="first"/>, reads the statement's cache entry, runs
    /// <paramref name="second"/> and reads it again, runs <paramref name="second"/> once more and reads it a third time.
    /// Returns null when the order passes, otherwise the failure's message.
    /// </summary>
    /// <remarks>
    /// "One compiled plan served all three" is read from <c>sys.dm_exec_query_stats</c>, whose rows live and die with the
    /// cached plan and whose <c>execution_count</c> counts executions "since it was last compiled": after the first call the
    /// statement has exactly one entry on this database (the cache was emptied before it, so the first call compiled it);
    /// after each of the second caller's calls it still has exactly one, with the same <c>plan_handle</c>, statement offset,
    /// <c>creation_time</c> and <c>plan_generation_num</c> as the compiling call's, and an <c>execution_count</c> that grew
    /// with that call (by two over the three calls at least). A plan evicted between the calls and compiled again by the
    /// second caller starts its count afresh (and carries a new compile time or generation), so it cannot pass for the
    /// first caller's plan: the plan handle alone is not enough, since it names a plan only while that plan is in the
    /// cache. Each reading's <c>last_logical_reads</c> is then the call just made. Every take starts from an emptied cache,
    /// so each measured take is judged on the plan its own first call compiled; a take within the bound settles the order
    /// only when that plan has the same <c>query_plan_hash</c> as every earlier take over the bound (otherwise the first
    /// caller compiled different plans in different takes, and the order fails saying so).
    /// </remarks>
    private async Task<string?> TakeOrderAsync(
        ITestOutputHelper output, string order, string statement, Func<Task> first, Func<Task> second, long bound)
    {
        var reasons = new List<string>(MaxTakes);
        var overBound = new List<(string PlanHash, string Readings)>(MaxTakes);
        for (int take = 1; take <= MaxTakes; take++)
        {
            await ClearPlanCacheAsync();
            await first();
            IReadOnlyList<PlanEntry> compiled = await EntriesAsync(statement);
            await second();
            IReadOnlyList<PlanEntry> firstRun = await EntriesAsync(statement);
            await second();
            IReadOnlyList<PlanEntry> secondRun = await EntriesAsync(statement);

            string? lost = (compiled, firstRun, secondRun) switch
            {
                ({ Count: 0 }, _, _) => "no cache entry after the first call",
                ({ Count: > 1 }, _, _) => $"{compiled.Count} cache entries after the first call",
                (_, { Count: 0 }, _) => "no cache entry after the second caller's first run",
                (_, { Count: > 1 }, _) => $"{firstRun.Count} cache entries after the second caller's first run",
                (_, _, { Count: 0 }) => "no cache entry after the second caller's second run",
                (_, _, { Count: > 1 }) => $"{secondRun.Count} cache entries after the second caller's second run",
                _ when !firstRun[0].SamePlanAs(compiled[0]) => "the second caller's first run ran a plan compiled after the first call's",
                _ when !secondRun[0].SamePlanAs(compiled[0]) => "the second caller's second run ran a plan compiled after the first call's",
                _ when firstRun[0].Executions <= compiled[0].Executions => "the entry's execution count did not grow with the second caller's first run",
                _ when secondRun[0].Executions <= firstRun[0].Executions => "the entry's execution count did not grow with the second caller's second run",
                _ => null,
            };

            if (lost is not null)
            {
                reasons.Add(lost);
                string again = take < MaxTakes ? "taken again" : "no take left";
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{order}: retake {take} of {MaxTakes}: one cached plan was not seen serving all three calls ({lost}); {again}"));
                continue;
            }

            string planHash = secondRun[0].PlanHash;
            string readings = string.Create(
                CultureInfo.InvariantCulture,
                $"take {take}: second run {secondRun[0].LastReads} (judged), first run {firstRun[0].LastReads}, compiling call {compiled[0].LastReads}, plan hash {planHash}");
            if (secondRun[0].LastReads <= bound)
            {
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{order}: {secondRun[0].LastReads} logical reads on the second run (judged, bound {bound}; the first run {firstRun[0].LastReads}, not judged; the compiling call {compiled[0].LastReads}), plan hash {planHash}, measured at take {take} ({take - 1} retakes)"));
                string[] otherPlans = [.. overBound.Where(over => !string.Equals(over.PlanHash, planHash, StringComparison.Ordinal)).Select(over => over.Readings)];
                return otherPlans.Length == 0
                    ? null
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"{order}: the first caller compiled different plans in different takes: within the bound {bound} at {readings}; over it at {string.Join("; ", otherPlans)}");
            }

            overBound.Add((planHash, readings));
            string next = take < MaxTakes
                ? string.Create(CultureInfo.InvariantCulture, $"taken again after a pause of {OverBoundPause.TotalMilliseconds} ms")
                : "no take left";
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{order}: retake {take} of {MaxTakes}: over the bound {bound} ({readings}); {next}"));
            if (take < MaxTakes)
            {
                await Task.Delay(OverBoundPause, TimeProvider.System, Ct);
            }
        }

        // The failure names what the takes saw, not only "the cache lost it": several entries for the statement
        // (parameter-sensitive plan variants), no entry after the first call every time (a statement that is never
        // cached, such as OPTION (RECOMPILE)) or a plan compiled after the first call's (a recompile) are changes of the
        // product's plans, not cache flakiness, and must not read as noise in the CI log.
        string seen = string.Join("; ", reasons.GroupBy(reason => reason, StringComparer.Ordinal).Select(group => string.Create(
            CultureInfo.InvariantCulture, $"{group.Key} ({group.Count()} of {MaxTakes})")));
        if (overBound.Count > 0)
        {
            string unmeasured = reasons.Count == 0 ? string.Empty : string.Create(
                CultureInfo.InvariantCulture, $"; the other takes were not measured: {seen}");
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{order}: a bad plan: over the bound {bound} in every measured take ({overBound.Count} of {MaxTakes}): {string.Join("; ", overBound.Select(over => over.Readings))}{unmeasured}");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{order}: not measured: one cached plan was not seen serving all three calls in {MaxTakes} takes: {seen}");
    }

    private async Task ClearPlanCacheAsync()
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;";
        await command.ExecuteNonQueryAsync(Ct);
    }

    // The statement's cache entries on this database. The pattern is matched against the statement's own text, not its
    // batch's: the statements of one batch share the batch text.
    private async Task<IReadOnlyList<PlanEntry>> EntriesAsync(string statement)
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT qs.plan_handle, qs.statement_start_offset, qs.creation_time, qs.plan_generation_num, qs.execution_count,
                   qs.last_logical_reads, qs.query_plan_hash
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.value) = DB_ID()
              AND SUBSTRING(st.text, (qs.statement_start_offset / 2) + 1,
                            ((CASE qs.statement_end_offset WHEN -1 THEN DATALENGTH(st.text) ELSE qs.statement_end_offset END
                              - qs.statement_start_offset) / 2) + 1) LIKE @statement
              AND st.text NOT LIKE N'%dm_exec_query_stats%';
            """;
        command.Parameters.Add("@statement", SqlDbType.NVarChar, 400).Value = statement;
        var entries = new List<PlanEntry>();
        await using SqlDataReader row = await command.ExecuteReaderAsync(Ct);
        while (await row.ReadAsync(Ct))
        {
            entries.Add(new PlanEntry(
                (byte[])row[0], row.GetInt32(1), row.GetDateTime(2), row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), Convert.ToHexString((byte[])row[6])));
        }

        return entries;
    }

    private sealed record PlanEntry(byte[] PlanHandle, int StatementStart, DateTime Compiled, long Generation, long Executions, long LastReads, string PlanHash)
    {
        public bool SamePlanAs(PlanEntry other) =>
            PlanHandle.AsSpan().SequenceEqual(other.PlanHandle)
            && StatementStart == other.StatementStart
            && Compiled == other.Compiled
            && Generation == other.Generation;
    }

    private async Task SeedAsync()
    {
        DateTime now = DateTime.UtcNow;
        var users = new List<Guid> { Heavy };
        for (int i = 0; i < OrdinaryUsers; i++)
        {
            users.Add(Guid.CreateVersion7());
        }

        Ordinary = users[1];

        // The heavy user's DM partners (users[OrdinaryUsers + 1 ..]): one DM each with the heavy user.
        var partners = new Guid[HeavyDms];
        for (int i = 0; i < HeavyDms; i++)
        {
            partners[i] = Guid.CreateVersion7();
            users.Add(partners[i]);
        }

        using DataTable userTable = Table(
            ("id", typeof(Guid)), ("identity_source_id", typeof(Guid)), ("home_domain", typeof(string)), ("user_name", typeof(string)),
            ("display_name", typeof(string)), ("state", typeof(byte)), ("is_org_admin", typeof(bool)), ("is_bot", typeof(bool)),
            ("created_at", typeof(DateTime)), ("updated_at", typeof(DateTime)), ("is_org_admin_granted", typeof(bool)));
        for (int i = 0; i < users.Count; i++)
        {
            userTable.Rows.Add(users[i], Fixture.IdentitySourceId, "corp.example", $"plan-{i}", $"Plan {i}", (byte)0, false, false, now, now, false);
        }

        using DataTable conversationTable = Table(
            ("id", typeof(Guid)), ("type", typeof(byte)), ("home_domain", typeof(string)), ("title", typeof(string)), ("last_seq", typeof(long)),
            ("last_message_at", typeof(DateTime)), ("archived", typeof(bool)), ("created_at", typeof(DateTime)), ("updated_at", typeof(DateTime)),
            ("last_rev", typeof(long)), ("members_rev", typeof(long)), ("team_id", typeof(Guid)));
        using DataTable memberTable = Table(
            ("conversation_id", typeof(Guid)), ("user_id", typeof(Guid)), ("role", typeof(byte)), ("last_read_seq", typeof(long)),
            ("mention_count", typeof(int)), ("muted", typeof(bool)), ("notify_level", typeof(byte)), ("joined_at", typeof(DateTime)),
            ("visible_from_seq", typeof(long)));

        // The heavy user is in 24,000 of the 40,000 groups, spread over the key range; ordinary user k in 10 groups.
        var groups = new Guid[Groups];
        for (int i = 0; i < Groups; i++)
        {
            groups[i] = Guid.CreateVersion7();
            conversationTable.Rows.Add(groups[i], (byte)1, "corp.example", $"group {i}", 1L, now, false, now, now, 0L, 1L, DBNull.Value);
            if (i % 5 < 3)
            {
                memberTable.Rows.Add(groups[i], Heavy, (byte)0, 0L, 0, false, (byte)0, now, 1L);
            }
        }

        for (int k = 1; k <= OrdinaryUsers; k++)
        {
            for (int j = 0; j < OrdinaryGroups; j++)
            {
                memberTable.Rows.Add(groups[((k * 97) + (j * 1_999)) % Groups], users[k], (byte)0, 0L, 0, false, (byte)0, now, 1L);
            }
        }

        foreach ((Guid id, int count) in new[] { (Big, BigMessages), (Small, SmallMessages) })
        {
            conversationTable.Rows.Add(id, (byte)1, "corp.example", "changed", (long)count, now, false, now, now, 2L, 1L, DBNull.Value);
            memberTable.Rows.Add(id, Ordinary, (byte)0, 0L, 0, false, (byte)0, now, 1L);
            memberTable.Rows.Add(id, Heavy, (byte)0, 0L, 0, false, (byte)0, now, 1L);
        }

        using DataTable messageTable = Table(
            ("conversation_id", typeof(Guid)), ("seq", typeof(long)), ("id", typeof(byte[])), ("sender_id", typeof(Guid)), ("kind", typeof(byte)),
            ("body", typeof(string)), ("client_msg_id", typeof(Guid)), ("created_at", typeof(DateTime)), ("rev", typeof(long)));
        foreach ((Guid id, int count) in new[] { (Big, BigMessages), (Small, SmallMessages) })
        {
            for (long seq = 1; seq <= count; seq++)
            {
                object rev = seq > count - 2 ? seq - (count - 2) : DBNull.Value;
                Guid messageId = Guid.CreateVersion7();
                if (seq == count)
                {
                    if (id == Big)
                    {
                        BigTopMessage = messageId;
                    }
                    else
                    {
                        SmallTopMessage = messageId;
                    }
                }

                messageTable.Rows.Add(id, seq, messageId.ToByteArray(bigEndian: true), Ordinary, (byte)0, $"Merhaba, bu {seq}. mesaj; çalışma günü özeti.", Guid.CreateVersion7(), now, rev);
            }
        }

        using DataTable teamTable = Table(
            ("id", typeof(Guid)), ("home_domain", typeof(string)), ("slug", typeof(string)), ("name", typeof(string)),
            ("is_private", typeof(bool)), ("archived", typeof(bool)), ("created_at", typeof(DateTime)), ("updated_at", typeof(DateTime)));
        using DataTable teamMemberTable = Table(("team_id", typeof(Guid)), ("user_id", typeof(Guid)), ("role", typeof(byte)), ("joined_at", typeof(DateTime)));
        var teams = new Guid[Teams];
        for (int i = 0; i < Teams; i++)
        {
            teams[i] = Guid.CreateVersion7();
            teamTable.Rows.Add(teams[i], "corp.example", teams[i].ToString("D"), $"Team {i}", false, false, now, now);
            if (i % 5 < 4)
            {
                teamMemberTable.Rows.Add(teams[i], Heavy, (byte)0, now);
            }
        }

        for (int k = 1; k <= OrdinaryUsers; k++)
        {
            for (int j = 0; j < OrdinaryTeams; j++)
            {
                teamMemberTable.Rows.Add(teams[((k * 53) + (j * 4_999)) % Teams], users[k], (byte)0, now);
            }
        }

        // DMs: the heavy user with every partner, each partner with the next PartnerChain partners, ordinary user k with
        // OrdinaryDms partners. dm_pairs keeps user_a below user_b in SQL Server's uniqueidentifier order.
        using DataTable dmTable = Table(("conversation_id", typeof(Guid)), ("user_a", typeof(Guid)), ("user_b", typeof(Guid)), ("created_at", typeof(DateTime)));
        void AddDm(Guid one, Guid other)
        {
            Guid id = Guid.CreateVersion7();
            conversationTable.Rows.Add(id, (byte)0, "corp.example", DBNull.Value, 1L, now, false, now, now, 0L, 1L, DBNull.Value);
            memberTable.Rows.Add(id, one, (byte)0, 0L, 0, false, (byte)0, now, 1L);
            memberTable.Rows.Add(id, other, (byte)0, 0L, 0, false, (byte)0, now, 1L);
            bool oneFirst = new SqlGuid(one).CompareTo(new SqlGuid(other)) < 0;
            dmTable.Rows.Add(id, oneFirst ? one : other, oneFirst ? other : one, now);
        }

        for (int i = 0; i < HeavyDms; i++)
        {
            AddDm(Heavy, partners[i]);
            for (int j = 1; j <= PartnerChain && i + j < HeavyDms; j++)
            {
                AddDm(partners[i], partners[i + j]);
            }
        }

        for (int k = 1; k <= OrdinaryUsers; k++)
        {
            for (int j = 0; j < OrdinaryDms; j++)
            {
                AddDm(users[k], partners[((k * OrdinaryDms) + j) % HeavyDms]);
            }
        }

        // Team channels: the first BigTeamChannels in teams[0], channel i in team i % Teams after them (so the team of
        // channel BigTeamChannels + 1 has that one channel); the heavy user (a member of both teams) in every other
        // channel, ordinary user k in OrdinaryChannels.
        BigTeam = teams[0];
        SmallTeam = teams[BigTeamChannels + 1];
        var channels = new Guid[Channels];
        for (int i = 0; i < Channels; i++)
        {
            channels[i] = Guid.CreateVersion7();
            Guid team = i < BigTeamChannels ? BigTeam : teams[i % Teams];
            conversationTable.Rows.Add(channels[i], (byte)2, "corp.example", $"channel {i}", 1L, now, false, now, now, 0L, 1L, team);
            if (i % 2 == 0)
            {
                memberTable.Rows.Add(channels[i], Heavy, (byte)0, 0L, 0, false, (byte)0, now, 1L);
            }
        }

        for (int k = 1; k <= OrdinaryUsers; k++)
        {
            for (int j = 0; j < OrdinaryChannels; j++)
            {
                memberTable.Rows.Add(channels[((k * 2) + 1 + (j * 2 * OrdinaryUsers)) % Channels], users[k], (byte)0, 0L, 0, false, (byte)0, now, 1L);
            }
        }

        // Reactions "x" on the two top messages: BigReactions users on the large conversation's, the ordinary user on the
        // small one's.
        using DataTable reactionTable = Table(("message_id", typeof(byte[])), ("user_id", typeof(Guid)), ("emoji", typeof(string)), ("created_at", typeof(DateTime)));
        for (int i = 0; i < BigReactions; i++)
        {
            reactionTable.Rows.Add(BigTopMessage.ToByteArray(bigEndian: true), partners[i], "x", now.AddMilliseconds(i));
        }

        reactionTable.Rows.Add(SmallTopMessage.ToByteArray(bigEndian: true), Ordinary, "x", now);

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        foreach ((string table, DataTable rows) in new[]
        {
            ("dbo.users", userTable), ("dbo.teams", teamTable), ("dbo.conversations", conversationTable),
            ("dbo.conversation_members", memberTable), ("dbo.dm_pairs", dmTable), ("dbo.messages", messageTable),
            ("dbo.team_members", teamMemberTable), ("dbo.reactions", reactionTable),
        })
        {
            using var copy = new SqlBulkCopy(connection) { DestinationTableName = table, BulkCopyTimeout = 600, BatchSize = 50_000 };
            foreach (DataColumn column in rows.Columns)
            {
                copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await copy.WriteToServerAsync(rows, Ct);
        }

        await using SqlCommand stats = connection.CreateCommand();
        stats.CommandText = "EXEC sp_updatestats;";
        stats.CommandTimeout = 600;
        await stats.ExecuteNonQueryAsync(Ct);

        // LocalDB (Express) creates a database with AUTO_CLOSE ON: when its last connection goes (another class's fixture
        // empties every SqlClient pool of the process when it ends), the database shuts down and its cached plans go
        // with it. Production databases do not close; this one stays open too, which spares the readings retakes.
        await using SqlCommand open = connection.CreateCommand();
        open.CommandText = "ALTER DATABASE CURRENT SET AUTO_CLOSE OFF;";
        await open.ExecuteNonQueryAsync(Ct);
    }

    private static DataTable Table(params (string Name, Type Type)[] columns)
    {
        var table = new DataTable();
        foreach ((string name, Type type) in columns)
        {
            table.Columns.Add(name, type);
        }

        return table;
    }
}
