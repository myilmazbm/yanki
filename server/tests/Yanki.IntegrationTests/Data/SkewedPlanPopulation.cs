using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// One user in thousands of groups and teams, many users in a few: the distribution that makes the optimizer pick a
/// scan when it compiles for the heavy one. Plus a channel of <see cref="BigMessages"/> messages and a small group,
/// each with two changed messages at the top (revs 1 and 2). The fixture of <see cref="PlanStabilityTests"/>.
/// </summary>
public sealed class SkewedPlanPopulation : IAsyncLifetime
{
    public const int Groups = 40_000;
    public const int HeavyGroups = 24_000;
    public const int OrdinaryGroups = 10;
    public const int Teams = 10_000;
    public const int HeavyTeams = 8_000;
    public const int OrdinaryTeams = 2;
    public const int BigMessages = 30_000;
    public const int SmallMessages = 3;
    private const int OrdinaryUsers = 200;

    private static readonly CancellationToken Ct = CancellationToken.None;

    public YankiDatabaseFixture Fixture { get; } = new();

    public Guid Heavy { get; } = Guid.CreateVersion7();

    public Guid Ordinary { get; private set; }

    public Guid Big { get; } = Guid.CreateVersion7();

    public Guid Small { get; } = Guid.CreateVersion7();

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
    /// Clears this database's plan cache, runs <paramref name="heavy"/> (it compiles the statement) and then
    /// <paramref name="ordinary"/>, and checks the ordinary call's logical reads; then the other order, checking the
    /// heavy call's. The bound is a generous per-row cost of the pinned plan (a few seeks per row plus a constant), far
    /// below a scan of the population's tables.
    /// </summary>
    public async Task AssertBothOrdersAsync(string statement, Func<Task> heavy, Func<Task> ordinary, int heavyRows, int ordinaryRows)
    {
        long ordinaryBound = Bound(ordinaryRows);
        long heavyBound = Bound(heavyRows);

        await ClearPlanCacheAsync();
        await heavy();
        await ordinary();
        long ordinaryAfterHeavy = await LastReadsAsync(statement);

        await ClearPlanCacheAsync();
        await ordinary();
        await heavy();
        long heavyAfterOrdinary = await LastReadsAsync(statement);

        Assert.True(ordinaryAfterHeavy <= ordinaryBound, $"ordinary caller after a heavy compile: {ordinaryAfterHeavy} logical reads, bound {ordinaryBound}");
        Assert.True(heavyAfterOrdinary <= heavyBound, $"heavy caller after an ordinary compile: {heavyAfterOrdinary} logical reads, bound {heavyBound}");

        static long Bound(int rows) => (6L * rows) + 30;
    }

    private async Task ClearPlanCacheAsync()
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;";
        await command.ExecuteNonQueryAsync(Ct);
    }

    // The statement's most recent execution on this database (with parameter-sensitive plans a statement can have
    // several cache entries; the last one to run is the call just made).
    private async Task<long> LastReadsAsync(string statement)
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) qs.last_logical_reads
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.value) = DB_ID()
              AND st.text LIKE @statement AND st.text NOT LIKE N'%dm_exec_query_stats%'
            ORDER BY qs.last_execution_time DESC;
            """;
        command.Parameters.Add("@statement", SqlDbType.NVarChar, 400).Value = statement;
        object? reads = await command.ExecuteScalarAsync(Ct);
        Assert.NotNull(reads);
        return Convert.ToInt64(reads, CultureInfo.InvariantCulture);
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
            ("last_rev", typeof(long)), ("members_rev", typeof(long)));
        using DataTable memberTable = Table(
            ("conversation_id", typeof(Guid)), ("user_id", typeof(Guid)), ("role", typeof(byte)), ("last_read_seq", typeof(long)),
            ("mention_count", typeof(int)), ("muted", typeof(bool)), ("notify_level", typeof(byte)), ("joined_at", typeof(DateTime)),
            ("visible_from_seq", typeof(long)));

        // The heavy user is in 24,000 of the 40,000 groups, spread over the key range; ordinary user k in 10 groups.
        var groups = new Guid[Groups];
        for (int i = 0; i < Groups; i++)
        {
            groups[i] = Guid.CreateVersion7();
            conversationTable.Rows.Add(groups[i], (byte)1, "corp.example", $"group {i}", 1L, now, false, now, now, 0L, 1L);
            if (i % 5 < 3)
            {
                memberTable.Rows.Add(groups[i], Heavy, (byte)0, 0L, 0, false, (byte)0, now, 1L);
            }
        }

        for (int k = 1; k < users.Count; k++)
        {
            for (int j = 0; j < OrdinaryGroups; j++)
            {
                memberTable.Rows.Add(groups[((k * 97) + (j * 1_999)) % Groups], users[k], (byte)0, 0L, 0, false, (byte)0, now, 1L);
            }
        }

        foreach ((Guid id, int count) in new[] { (Big, BigMessages), (Small, SmallMessages) })
        {
            conversationTable.Rows.Add(id, (byte)1, "corp.example", "changed", (long)count, now, false, now, now, 2L, 1L);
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
                messageTable.Rows.Add(id, seq, Guid.CreateVersion7().ToByteArray(bigEndian: true), Ordinary, (byte)0, $"Merhaba, bu {seq}. mesaj; çalışma günü özeti.", Guid.CreateVersion7(), now, rev);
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

        for (int k = 1; k < users.Count; k++)
        {
            for (int j = 0; j < OrdinaryTeams; j++)
            {
                teamMemberTable.Rows.Add(teams[((k * 53) + (j * 4_999)) % Teams], users[k], (byte)0, now);
            }
        }

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        foreach ((string table, DataTable rows) in new[]
        {
            ("dbo.users", userTable), ("dbo.conversations", conversationTable), ("dbo.conversation_members", memberTable),
            ("dbo.messages", messageTable), ("dbo.teams", teamTable), ("dbo.team_members", teamMemberTable),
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
