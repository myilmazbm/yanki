using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Data;
using Yanki.Data;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The M2 chat migration on a database that already holds M1 rows: up, down and up again, with the message id
/// bytes checked in both directions; and the rule that it never runs at service start on a populated
/// <c>messages</c> table. Own database (one fixture per class), so moving the schema disturbs no other test.
/// </summary>
public sealed class ChatMigrationTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string M1Migration = "20261126133041_M1Identity";
    private const string M2Migration = "20261129071636_M2Chat";

    [RequiresSqlServerFact]
    public async Task M2_chat_converts_message_ids_to_ordered_binary_and_rolls_back_cleanly()
    {
        CancellationToken ct = CancellationToken.None;
        await MigrateToAsync(M1Migration, ct);

        Guid conversationId = Guid.NewGuid();
        Guid userId = (await fixture.CreateUsersAsync(1, "m1-", ct))[0];
        Guid messageId = Guid.CreateVersion7();
        Guid replyId = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO conversations (id, type, home_domain, title, last_seq, archived, created_at, updated_at)
            VALUES (@c, 1, N'yanki.test', N'm1', 2, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
            INSERT INTO conversation_members (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at)
            VALUES (@c, @u, 2, 0, 0, 0, 0, SYSUTCDATETIME());
            INSERT INTO messages (conversation_id, seq, id, sender_id, kind, parent_id, body, client_msg_id, created_at)
            VALUES (@c, 1, @m, @u, 0, NULL, N'root', NEWID(), SYSUTCDATETIME()),
                   (@c, 2, @r, @u, 0, @m, N'reply', NEWID(), SYSUTCDATETIME());
            INSERT INTO reactions (message_id, user_id, emoji, created_at) VALUES (@m, @u, N'+1', SYSUTCDATETIME());
            INSERT INTO thread_meta (root_message_id, conversation_id, reply_count, participant_count) VALUES (@m, @c, 1, 1);
            """,
            ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@u", userId),
            new SqlParameter("@m", messageId),
            new SqlParameter("@r", replyId));

        // Up: ids become RFC-order bytes in every referring column; joins still match; counters start where creation would.
        await MigrateToAsync(target: null, ct);
        byte[] expected = messageId.ToByteArray(bigEndian: true);
        Assert.Equal(expected, await fixture.ScalarAsync<byte[]>("SELECT id FROM messages WHERE seq = 1;", ct));
        Assert.Equal(expected, await fixture.ScalarAsync<byte[]>("SELECT parent_id FROM messages WHERE seq = 2;", ct));
        Assert.Equal(expected, await fixture.ScalarAsync<byte[]>("SELECT message_id FROM reactions;", ct));
        Assert.Equal(expected, await fixture.ScalarAsync<byte[]>("SELECT root_message_id FROM thread_meta;", ct));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM messages AS m JOIN thread_meta AS t ON t.root_message_id = m.id;", ct));
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT members_rev FROM conversations WHERE id = @c;", ct, new SqlParameter("@c", conversationId)));
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT visible_from_seq FROM conversation_members;", ct));
        Assert.Equal("nvarchar|8000", await fixture.ScalarAsync<string>(
            "SELECT t.name + N'|' + CONVERT(nvarchar(10), c.max_length) FROM sys.columns AS c JOIN sys.types AS t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID('dbo.messages') AND c.name = 'body';",
            ct));
        Assert.Equal(0, await UncompressedMessageIndexesAsync(ct));
        Assert.Equal("([rev] IS NOT NULL)|1", await fixture.ScalarAsync<string>(
            "SELECT filter_definition + N'|' + CONVERT(nvarchar(1), is_unique) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.messages') AND name = 'IX_messages_conversation_id_rev';",
            ct));

        // Down: the original uniqueidentifier values come back.
        await MigrateToAsync(M1Migration, ct);
        Assert.Equal(messageId, await fixture.ScalarAsync<Guid>("SELECT id FROM messages WHERE seq = 1;", ct));
        Assert.Equal(messageId, await fixture.ScalarAsync<Guid>("SELECT message_id FROM reactions;", ct));
        Assert.Equal(replyId, await fixture.ScalarAsync<Guid>("SELECT id FROM messages WHERE seq = 2;", ct));
        Assert.Equal(0, await UncompressedMessageIndexesAsync(ct));

        await MigrateToAsync(target: null, ct);
        Assert.Equal(expected, await fixture.ScalarAsync<byte[]>("SELECT id FROM messages WHERE seq = 1;", ct));
    }

    [RequiresSqlServerFact]
    public async Task M2_chat_does_not_run_at_service_start_on_a_populated_messages_table()
    {
        CancellationToken ct = CancellationToken.None;
        await MigrateToAsync(M1Migration, ct);
        try
        {
            // More rows than the startup threshold (100,000), set based.
            await ExecuteAsync(
                """
                DECLARE @c uniqueidentifier = NEWID(), @u uniqueidentifier = NEWID();
                WITH n AS (SELECT TOP (100001) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS seq
                           FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
                INSERT INTO messages (conversation_id, seq, id, sender_id, kind, body, client_msg_id, created_at)
                SELECT @c, n.seq, NEWID(), @u, 0, N'x', NEWID(), SYSUTCDATETIME() FROM n;
                """,
                ct);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddYankiData(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Yanki:Database:ConnectionString"] = fixture.ConnectionString,
                    ["Yanki:Database:MigrateOnStartup"] = "true",
                })
                .Build());
            await using ServiceProvider provider = services.BuildServiceProvider();
            IHostedService migrator = provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "MigrateOnStartupHostedService");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => migrator.StartAsync(ct));
            Assert.Contains("yanki migrate", error.Message, StringComparison.Ordinal);

            await using AsyncServiceScope scope = provider.CreateAsyncScope();
            MigrationStatus status = await scope.ServiceProvider.GetRequiredService<IMigrationRunner>().GetStatusAsync(ct);
            Assert.Contains(M2Migration, status.Pending);
        }
        finally
        {
            await ExecuteAsync("DELETE FROM messages;", ct);
            await MigrateToAsync(target: null, ct);
        }
    }

    private async Task MigrateToAsync(string? target, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = fixture.CreateScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        await db.GetService<IMigrator>().MigrateAsync(target, cancellationToken);
    }

    private Task<int> UncompressedMessageIndexesAsync(CancellationToken cancellationToken) =>
        fixture.ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM sys.indexes AS i
            JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID('dbo.messages') AND p.data_compression_desc <> 'PAGE';
            """,
            cancellationToken);

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
