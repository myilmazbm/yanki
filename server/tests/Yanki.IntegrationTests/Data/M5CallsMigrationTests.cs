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
/// M5 (m5-schema): the M5 migration on a database that holds M4 rows: up, down and up again. It adds two tables and
/// nullable, default-free columns to the two call tables (never written before M5), creates indexes only on the call
/// tables and the new ones, and names no table of the message hot path in either direction. Own database.
/// </summary>
public sealed partial class M5CallsMigrationTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly string[] AddedTables = ["cluster_secrets", "web_push_subscriptions"];

    private static readonly string[] AddedColumns =
    [
        "call_participants.media_session_id",
        "call_participants.removed_at",
        "call_participants.removed_by",
        "call_participants.role",
        "call_participants.seat_request_id",
        "call_participants.seat_session_id",
        "calls.card_message_id",
        "calls.link_secret",
        "calls.media_node",
        "calls.media_room_id",
        "calls.outcome",
        "calls.ring_deadline",
        "calls.start_request_id",
        "calls.title",
        "calls.version",
        "calls.webinar",
    ];

    [RequiresSqlServerFact]
    public async Task M5_adds_to_the_call_tables_only_and_rolls_back_cleanly()
    {
        CancellationToken ct = CancellationToken.None;
        await MigrateToAsync(M4Files.Id, ct);
        string[] tablesBefore = await ListAsync("SELECT name FROM sys.tables;", ct);
        string[] columnsBefore = await ListAsync(ColumnsSql, ct);
        string[] hotSchemaBefore = await ListAsync(HotSchemaSql, ct);

        Guid conversationId = await fixture.CreateConversationAsync(ct);
        Guid userId = (await fixture.CreateUsersAsync(1, "m4-", ct))[0];
        await ExecuteAsync(
            "INSERT INTO messages (conversation_id, seq, id, sender_id, kind, body, client_msg_id, created_at) VALUES (@c, 1, CONVERT(binary(16), NEWID()), @u, 0, N'kept', NEWID(), SYSUTCDATETIME());",
            ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@u", userId));

        await MigrateToAsync(M5Calls.Id, ct);
        Assert.Equal(AddedTables, (await ListAsync("SELECT name FROM sys.tables;", ct)).Except(tablesBefore).Order(StringComparer.Ordinal));
        string[] added = [.. (await ListAsync(ColumnsSql, ct)).Except(columnsBefore)];
        Assert.Equal(AddedColumns, added.Where(c => !c.StartsWith("cluster_secrets.", StringComparison.Ordinal) && !c.StartsWith("web_push_subscriptions.", StringComparison.Ordinal)).Select(c => c.Split('|')[0]));
        Assert.All(added.Where(c => c.StartsWith("call", StringComparison.Ordinal)), c => Assert.EndsWith("|1|0", c, StringComparison.Ordinal));
        Assert.Equal(hotSchemaBefore, await ListAsync(HotSchemaSql, ct));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM messages WHERE body = N'kept';", ct));

        await MigrateToAsync(M4Files.Id, ct);
        Assert.Equal(tablesBefore, await ListAsync("SELECT name FROM sys.tables;", ct));
        Assert.Equal(columnsBefore, await ListAsync(ColumnsSql, ct));
        await MigrateToAsync(target: null, ct);

        // Neither direction's SQL names a table of the message hot path.
        await using AsyncServiceScope scope = fixture.CreateScope();
        IMigrator migrator = scope.ServiceProvider.GetRequiredService<YankiDbContext>().GetService<IMigrator>();
        foreach (string script in new[]
                 {
                     migrator.GenerateScript(fromMigration: M4Files.Id, toMigration: M5Calls.Id),
                     migrator.GenerateScript(fromMigration: M5Calls.Id, toMigration: M4Files.Id),
                 })
        {
            Assert.DoesNotMatch(HotTable(), script);
        }

        // M5CallsMovedAt (P46): one nullable, default-free column on calls, and its scripts name calls only.
        Assert.Contains("calls.media_moved_at|1|0", await ListAsync(ColumnsSql, ct));
        foreach (string script in new[]
                 {
                     migrator.GenerateScript(fromMigration: M5Calls.Id, toMigration: M5CallsMovedAt.Id),
                     migrator.GenerateScript(fromMigration: M5CallsMovedAt.Id, toMigration: M5Calls.Id),
                 })
        {
            Assert.DoesNotMatch(HotTable(), script);
            Assert.DoesNotContain("[call_participants]", script, StringComparison.Ordinal);
        }

        // M5CallsMediaGone (P48): one nullable, default-free column on call_participants, and its scripts name it only.
        Assert.Contains("call_participants.media_gone_at|1|0", await ListAsync(ColumnsSql, ct));
        foreach (string script in new[]
                 {
                     migrator.GenerateScript(fromMigration: M5CallsMovedAt.Id, toMigration: M5CallsMediaGone.Id),
                     migrator.GenerateScript(fromMigration: M5CallsMediaGone.Id, toMigration: M5CallsMovedAt.Id),
                 })
        {
            Assert.DoesNotMatch(HotTable(), script);
            Assert.DoesNotContain("[calls]", script, StringComparison.Ordinal);
        }
    }

    /// <summary>Every column of every table: name, nullable flag, whether it has a default constraint.</summary>
    private const string ColumnsSql =
        """
        SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT, '.', c.name COLLATE DATABASE_DEFAULT, '|', c.is_nullable, '|', IIF(c.default_object_id = 0, 0, 1))
        FROM sys.columns AS c JOIN sys.tables AS t ON t.object_id = c.object_id;
        """;

    /// <summary>Every column and index of messages, conversations and conversation_members, as text.</summary>
    private const string HotSchemaSql =
        """
        SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT, '.', c.name COLLATE DATABASE_DEFAULT, '|', c.system_type_id, '|', c.max_length, '|', c.is_nullable)
        FROM sys.columns AS c JOIN sys.tables AS t ON t.object_id = c.object_id
        WHERE t.name IN ('messages', 'conversations', 'conversation_members', 'sessions', 'devices')
        UNION ALL
        SELECT CONCAT(OBJECT_NAME(i.object_id) COLLATE DATABASE_DEFAULT, '#', i.name COLLATE DATABASE_DEFAULT, '|', i.type_desc COLLATE DATABASE_DEFAULT, '|', i.is_unique, '|', i.filter_definition COLLATE DATABASE_DEFAULT)
        FROM sys.indexes AS i
        WHERE i.object_id IN (OBJECT_ID('dbo.messages'), OBJECT_ID('dbo.conversations'), OBJECT_ID('dbo.conversation_members'), OBJECT_ID('dbo.sessions'), OBJECT_ID('dbo.devices'));
        """;

    [GeneratedRegex(@"\[(messages|conversations|conversation_members)\]", RegexOptions.IgnoreCase)]
    private static partial Regex HotTable();

    private async Task MigrateToAsync(string? target, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = fixture.CreateScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.GetService<IMigrator>().MigrateAsync(target, cancellationToken);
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
