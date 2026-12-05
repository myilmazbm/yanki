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
/// The M4 migration on a database that holds M3 rows: up, down and up again. The message hot path's tables keep their
/// columns, indexes and rows; the one statement of either direction that names one of them rebuilds
/// <c>IX_conversation_members_user_id</c> with (up) or without (down) <c>joined_at</c> in its INCLUDE list. A row in the
/// old <c>attachments</c> table (which no code before M4 writes) stops the migration before anything changes. Own
/// database (one fixture per class).
/// </summary>
public sealed partial class M4FilesMigrationTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string M3Head = M3TextLengths.Id;

    /// <summary>M2Chat's INCLUDE list of <c>IX_conversation_members_user_id</c>, in index column order.</summary>
    private const string M3MemberIncludes = "last_read_seq,mention_count,muted,notify_level,role,visible_from_seq";

    private static readonly string[] AddedTables =
        ["desktop_releases", "desktop_update_envelopes", "file_policy", "file_share_checks", "scanner_proofs", "upload_parts", "upload_sessions"];

    [RequiresSqlServerFact]
    public async Task M4_leaves_the_message_tables_alone_refuses_a_written_attachments_table_and_rolls_back_cleanly()
    {
        CancellationToken ct = CancellationToken.None;
        await MigrateToAsync(M3Head, ct);
        string[] tablesBefore = await ListAsync("SELECT name FROM sys.tables;", ct);
        string[] hotSchemaBefore = await HotSchemaAsync(ct);
        Assert.Equal(M3MemberIncludes, await MemberIndexIncludesAsync(ct));

        Guid userId = (await fixture.CreateUsersAsync(1, "m3-", ct))[0];
        Guid conversationId = await fixture.CreateConversationAsync(ct);
        await ExecuteAsync(
            """
            INSERT INTO messages (conversation_id, seq, id, sender_id, kind, body, client_msg_id, created_at)
            VALUES (@c, 1, CONVERT(binary(16), NEWID()), @u, 0, N'kept', NEWID(), SYSUTCDATETIME());
            """,
            ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@u", userId));

        // A row in the M3 attachments table: the migration throws and changes nothing.
        await ExecuteAsync(
            """
            INSERT INTO attachments (id, conversation_id, uploader_id, object_key, file_name, mime_type, size_bytes, sha256, scan_status, created_at)
            VALUES (NEWID(), @c, @u, N'k', N'n', N'text/plain', 1, N'', 0, SYSUTCDATETIME());
            """,
            ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@u", userId));
        SqlException refused = await Assert.ThrowsAsync<SqlException>(() => MigrateToAsync(target: null, ct));
        Assert.Equal(50000, refused.Number);
        Assert.Equal(tablesBefore, await ListAsync("SELECT name FROM sys.tables;", ct));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE mime_type = N'text/plain';", ct));
        await ExecuteAsync("DELETE FROM attachments;", ct);

        // Up: the new tables and the M4 attachments; the hot tables are unchanged, their row is still there.
        await MigrateToAsync(target: null, ct);
        Assert.Equal(AddedTables, (await ListAsync("SELECT name FROM sys.tables;", ct)).Except(tablesBefore).Order(StringComparer.Ordinal));
        Assert.Equal(hotSchemaBefore, await HotSchemaAsync(ct));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM messages WHERE body = N'kept';", ct));
        Assert.Equal(16, await fixture.ScalarAsync<int>(
            "SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID(N'attachments') AND name = N'id';", ct));
        Assert.Equal(M3MemberIncludes + ",joined_at", await MemberIndexIncludesAsync(ct));

        // Down: the M3 schema comes back; up again.
        await MigrateToAsync(M3Head, ct);
        Assert.Equal(tablesBefore, await ListAsync("SELECT name FROM sys.tables;", ct));
        Assert.Equal(hotSchemaBefore, await HotSchemaAsync(ct));
        Assert.Equal(M3MemberIncludes, await MemberIndexIncludesAsync(ct));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'attachments') AND name = N'mime_type';", ct));

        await MigrateToAsync(target: null, ct);
        Assert.Equal(AddedTables, (await ListAsync("SELECT name FROM sys.tables;", ct)).Except(tablesBefore).Order(StringComparer.Ordinal));
        Assert.Equal(M3MemberIncludes + ",joined_at", await MemberIndexIncludesAsync(ct));

        // Apart from the one index rebuild, neither direction's SQL names a table of the message hot path.
        await using AsyncServiceScope scope = fixture.CreateScope();
        IMigrator migrator = scope.ServiceProvider.GetRequiredService<YankiDbContext>().GetService<IMigrator>();
        foreach (string script in new[]
                 {
                     migrator.GenerateScript(fromMigration: M3Head, toMigration: M4Files.Id),
                     migrator.GenerateScript(fromMigration: M4Files.Id, toMigration: M3Head),
                 })
        {
            string[] hotLines = [.. script.Split('\n').Where(line => HotTable().IsMatch(line))];
            string rebuild = Assert.Single(hotLines);
            Assert.StartsWith("CREATE INDEX [IX_conversation_members_user_id] ON [conversation_members] ([user_id]) INCLUDE (", rebuild, StringComparison.Ordinal);
            Assert.Contains("WITH (DROP_EXISTING = ON);", rebuild, StringComparison.Ordinal);
        }
    }

    [GeneratedRegex(@"\[(messages|conversations|conversation_members)\]", RegexOptions.IgnoreCase)]
    private static partial Regex HotTable();

    private Task<string?> MemberIndexIncludesAsync(CancellationToken cancellationToken) =>
        fixture.ScalarAsync<string>(
            """
            SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.index_column_id)
            FROM sys.indexes AS i
            JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID('dbo.conversation_members') AND i.name = 'IX_conversation_members_user_id'
              AND ic.is_included_column = 1;
            """,
            cancellationToken);

    /// <summary>Every column and index of messages, conversations and conversation_members, as text.</summary>
    private Task<string[]> HotSchemaAsync(CancellationToken cancellationToken) =>
        ListAsync(
            """
            SELECT CONCAT(t.name COLLATE DATABASE_DEFAULT, '.', c.name COLLATE DATABASE_DEFAULT, '|', c.system_type_id, '|', c.max_length, '|', c.is_nullable)
            FROM sys.columns AS c JOIN sys.tables AS t ON t.object_id = c.object_id
            WHERE t.name IN ('messages', 'conversations', 'conversation_members')
            UNION ALL
            SELECT CONCAT(OBJECT_NAME(i.object_id) COLLATE DATABASE_DEFAULT, '#', i.name COLLATE DATABASE_DEFAULT, '|', i.type_desc COLLATE DATABASE_DEFAULT, '|', i.is_unique, '|', i.filter_definition COLLATE DATABASE_DEFAULT)
            FROM sys.indexes AS i
            WHERE i.object_id IN (OBJECT_ID('dbo.messages'), OBJECT_ID('dbo.conversations'), OBJECT_ID('dbo.conversation_members'));
            """,
            cancellationToken);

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
