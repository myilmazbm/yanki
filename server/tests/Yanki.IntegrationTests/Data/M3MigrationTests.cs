using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Data;
using Yanki.Data.Migrations;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The M3 migration on a database that holds M2 rows: up, down and up again, with the rules of plan T16 checked on the
/// real schema (every column added to an existing table nullable and without a default, the M2 rows untouched) and on
/// the migration's SQL (no index on messages or conversation_members created or rebuilt). Own database (one fixture
/// per class), so moving the schema disturbs no other test.
/// </summary>
public sealed partial class M3MigrationTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string M2Head = "20261130010000_M2AsyncStatistics";

    // Two different emoji that SQL_Latin1_General_CP1_CI_AS compares as equal, and the longest standard sequence
    // (kiss, two skin tones: 15 UTF-16 units, 35 UTF-8 bytes).
    private const string Grinning = "\U0001F600";
    private const string Smiley = "\U0001F603";
    private const string Kiss = "\U0001F469\U0001F3FB‍❤️‍\U0001F48B‍\U0001F468\U0001F3FC";

    private static readonly string[] AddedColumns =
    [
        "conversations.last_everyone_mention_seq",
        "conversations.member_count",
        "conversations.visibility",
        "messages.deleted_by",
        "messages.mentions",
        "messages.reaction_summary",
        "teams.general_conversation_id",
    ];

    private static readonly string[] AddedTables = ["loss_audits", "message_changes", "search_nodes"];

    // Every column of the M2 head, as table.column; read once, the first time the test reaches it.
    private string[] _m2Columns = [];

    [RequiresSqlServerFact]
    public async Task M3_adds_only_nullable_columns_keeps_M2_rows_and_rolls_back_cleanly()
    {
        CancellationToken ct = CancellationToken.None;
        await MigrateToAsync(M2Head, ct);
        string[] tablesBefore = await ListAsync("SELECT name FROM sys.tables;", ct);
        string[] guardedIndexesBefore = await GuardedIndexesAsync(ct);

        Guid userId = (await fixture.CreateUsersAsync(1, "m2-", ct))[0];
        Guid conversationId = Guid.NewGuid();
        byte[] messageId = Guid.NewGuid().ToByteArray(bigEndian: true);
        await ExecuteAsync(
            """
            INSERT INTO conversations (id, type, home_domain, title, last_seq, last_rev, members_rev, archived, created_at, updated_at)
            VALUES (@c, 1, N'yanki.test', N'm2', 2, 1, 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
            INSERT INTO conversation_members (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, visible_from_seq, joined_at)
            VALUES (@c, @u, 2, 2, 0, 0, 0, 1, SYSUTCDATETIME());
            INSERT INTO messages (conversation_id, seq, id, sender_id, kind, body, client_msg_id, rev, deleted_at, created_at)
            VALUES (@c, 1, @m, @u, 0, NULL, NEWID(), 1, SYSUTCDATETIME(), SYSUTCDATETIME()),
                   (@c, 2, CONVERT(binary(16), NEWID()), @u, 0, N'kept', NEWID(), NULL, NULL, SYSUTCDATETIME());
            INSERT INTO reactions (message_id, user_id, emoji, created_at) VALUES (@m, @u, @e, SYSUTCDATETIME());
            -- Column statistics outside an index (like an auto-created _WA_Sys one) block a collation change.
            CREATE STATISTICS [st_reactions_emoji] ON reactions (emoji);
            """,
            ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@u", userId),
            new SqlParameter("@m", messageId),
            new SqlParameter("@e", Grinning));

        // Up: exactly the expected columns appear on existing tables, all nullable and without a default; the M2 rows
        // keep their values and read NULL in the new columns; the messages indexes are the same, all page compressed.
        await MigrateToAsync(M3TextLengths.Id, ct);
        Assert.Equal(AddedColumns, await NewColumnsAsync(tablesBefore, ct));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM sys.columns AS c JOIN sys.tables AS t ON t.object_id = c.object_id
            WHERE t.name + '.' + c.name IN ('{string.Join("','", AddedColumns)}') AND (c.is_nullable = 0 OR c.default_object_id <> 0);
            """,
            ct));
        Assert.Equal(AddedTables, (await ListAsync("SELECT name FROM sys.tables;", ct)).Except(tablesBefore).Order(StringComparer.Ordinal));
        Assert.Equal(guardedIndexesBefore, await GuardedIndexesAsync(ct));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM sys.indexes AS i JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID('dbo.messages') AND p.data_compression_desc <> 'PAGE';
            """,
            ct));
        Assert.Equal("2|1|1|0", await fixture.ScalarAsync<string>(
            """
            SELECT CONCAT(COUNT(*), '|', SUM(CASE WHEN rev = 1 AND deleted_at IS NOT NULL THEN 1 ELSE 0 END), '|',
                          SUM(CASE WHEN body = N'kept' THEN 1 ELSE 0 END), '|',
                          SUM(CASE WHEN deleted_by IS NOT NULL OR mentions IS NOT NULL OR reaction_summary IS NOT NULL THEN 1 ELSE 0 END))
            FROM messages;
            """,
            ct));
        Assert.Equal("2|1|1|1", await fixture.ScalarAsync<string>(
            """
            SELECT CONCAT(last_seq, '|', last_rev, '|', members_rev, '|',
                          CASE WHEN visibility IS NULL AND member_count IS NULL AND last_everyone_mention_seq IS NULL THEN 1 ELSE 0 END)
            FROM conversations;
            """,
            ct));

        // The M3 forms: a second, different emoji by the same user is a new key (binary collation), and a worst-case
        // reaction summary keeps every emoji byte in the UTF-8 column and stays under 2 KB.
        await ExecuteAsync(
            """
            INSERT INTO reactions (message_id, user_id, emoji, created_at) VALUES (@m, @u, @e, SYSUTCDATETIME());
            CREATE STATISTICS [st_reactions_emoji] ON reactions (emoji);
            """,
            ct,
            new SqlParameter("@m", messageId),
            new SqlParameter("@u", userId),
            new SqlParameter("@e", Smiley));
        string entry = $"[\"{Kiss}\",{int.MaxValue},\"{userId:D}\"]";
        string summary = "[" + string.Join(',', Enumerable.Repeat(entry, 20)) + "]";
        await ExecuteAsync(
            "UPDATE messages SET reaction_summary = @s WHERE seq = 2;",
            ct,
            new SqlParameter("@s", System.Data.SqlDbType.NVarChar, 4000) { Value = summary });
        Assert.Equal(summary, await fixture.ScalarAsync<string>("SELECT reaction_summary FROM messages WHERE seq = 2;", ct));
        Assert.InRange(await fixture.ScalarAsync<int>("SELECT DATALENGTH(reaction_summary) FROM messages WHERE seq = 2;", ct), 1, 2000);

        // Down: the M2 schema and rows come back; of the two reactions that collide under the old collation the oldest stays.
        await MigrateToAsync(M2Head, ct);
        Assert.Equal(tablesBefore, (await ListAsync("SELECT name FROM sys.tables;", ct)).Order(StringComparer.Ordinal));
        Assert.Empty(await NewColumnsAsync(tablesBefore, ct));
        Assert.Equal(guardedIndexesBefore, await GuardedIndexesAsync(ct));
        Assert.Equal(2, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM messages WHERE body = N'kept' OR rev = 1;", ct));
        Assert.Equal(Grinning, await fixture.ScalarAsync<string>("SELECT STRING_AGG(emoji, N',') FROM reactions;", ct));

        await MigrateToAsync(M3TextLengths.Id, ct);
        Assert.Equal(AddedColumns, await NewColumnsAsync(tablesBefore, ct));
    }

    [RequiresSqlServerFact]
    public async Task M3_creates_or_rebuilds_no_index_on_messages_or_conversation_members()
    {
        await using AsyncServiceScope scope = fixture.CreateScope();
        IMigrator migrator = scope.ServiceProvider.GetRequiredService<YankiDbContext>().GetService<IMigrator>();

        string up = migrator.GenerateScript(fromMigration: M2Head, toMigration: M3Messaging.Id);
        string down = migrator.GenerateScript(fromMigration: M3Messaging.Id, toMigration: M2Head);

        foreach (string script in new[] { up, down })
        {
            Assert.DoesNotMatch(IndexOnGuardedTable(), script);
            Assert.DoesNotMatch(Rebuild(), script);
        }
    }

    // CREATE [UNIQUE] [NONCLUSTERED|CLUSTERED] INDEX ... ON [messages|conversation_members], or ALTER INDEX ... ON them.
    [GeneratedRegex(@"(CREATE\s+(UNIQUE\s+)?((NON)?CLUSTERED\s+)?|ALTER\s+)INDEX\s+\S+\s+ON\s+\[?(dbo\]?\.\[?)?(messages|conversation_members)\b", RegexOptions.IgnoreCase)]
    private static partial Regex IndexOnGuardedTable();

    [GeneratedRegex(@"\bREBUILD\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rebuild();

    /// <summary>Columns of <paramref name="tables"/> that the M2 head did not have, as <c>table.column</c>, sorted.</summary>
    private async Task<string[]> NewColumnsAsync(string[] tables, CancellationToken cancellationToken)
    {
        string[] current = await ListAsync(
            $"""
            SELECT t.name + '.' + c.name FROM sys.columns AS c JOIN sys.tables AS t ON t.object_id = c.object_id
            WHERE t.name IN ('{string.Join("','", tables)}');
            """,
            cancellationToken);
        return current.Except(_m2Columns).Order(StringComparer.Ordinal).ToArray();
    }

    private async Task<string[]> GuardedIndexesAsync(CancellationToken cancellationToken) =>
        await ListAsync(
            """
            SELECT CONCAT(i.name COLLATE DATABASE_DEFAULT, '|', i.index_id, '|', i.type_desc COLLATE DATABASE_DEFAULT, '|', i.is_unique, '|', i.filter_definition COLLATE DATABASE_DEFAULT)
            FROM sys.indexes AS i WHERE i.object_id IN (OBJECT_ID('dbo.messages'), OBJECT_ID('dbo.conversation_members'));
            """,
            cancellationToken);

    private async Task MigrateToAsync(string? target, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = fixture.CreateScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.GetService<IMigrator>().MigrateAsync(target, cancellationToken);
        if (target == M2Head && _m2Columns.Length == 0)
        {
            _m2Columns = await ListAsync(
                "SELECT t.name + '.' + c.name FROM sys.columns AS c JOIN sys.tables AS t ON t.object_id = c.object_id;",
                cancellationToken);
        }
    }

    private async Task<string[]> ListAsync(string sql, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        var values = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            values.Add(reader.GetString(0));
        }

        return [.. values.Order(StringComparer.Ordinal)];
    }

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
