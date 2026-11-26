using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Data;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The M1 identity migration on a database that already holds M0 data: up, down and up again. Runs on
/// its own database (one fixture per test class), so moving the schema back and forth disturbs no
/// other test.
/// </summary>
public sealed class IdentityMigrationTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string InitMigration = "20260905131614_Init";

    [RequiresSqlServerFact]
    public async Task M1_identity_applies_to_an_M0_database_with_data_and_rolls_back_cleanly()
    {
        CancellationToken ct = CancellationToken.None;

        // Back to the M0 schema, then the rows an M0 node could have written.
        await MigrateToAsync(InitMigration, ct);
        Assert.False(await ColumnExistsAsync("users", "sid", ct));
        Assert.Equal("conversation_id", await ThreadIndexIncludesAsync(ct));

        Guid userId = Guid.NewGuid();
        Guid sessionId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO users (id, identity_source_id, home_domain, user_name, display_name, state, is_org_admin, is_bot, created_at, updated_at)
            VALUES (@user, @source, N'yanki.test', N'm0-user', N'M0 User', 0, 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME());
            INSERT INTO sessions (id, user_id, token_hash, issued_at, expires_at, last_seen_at)
            VALUES (@session, @user, N'm0-token-hash', SYSUTCDATETIME(), DATEADD(day, 30, SYSUTCDATETIME()), SYSUTCDATETIME());
            """,
            ct,
            new SqlParameter("@user", userId),
            new SqlParameter("@source", fixture.IdentitySourceId),
            new SqlParameter("@session", sessionId));

        // Up: additive. Existing rows get the defaults, nothing else changes.
        await MigrateToAsync(target: null, ct);
        foreach ((string table, string column) in new[] { ("users", "sid"), ("users", "upn"), ("users", "is_org_admin_granted"), ("sessions", "auth_method") })
        {
            Assert.True(await ColumnExistsAsync(table, column, ct), $"{table}.{column} is missing after the migration.");
        }

        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT CONVERT(int, auth_method) FROM sessions WHERE id = @id;", ct, new SqlParameter("@id", sessionId)));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT CONVERT(int, is_org_admin) + 2 * CONVERT(int, is_org_admin_granted) FROM users WHERE id = @id;",
            ct,
            new SqlParameter("@id", userId)));

        Assert.True(await TableExistsAsync("sign_in_handoffs", ct));
        Assert.True(await TableExistsAsync("data_protection_keys", ct));
        Assert.Equal("([sid] IS NOT NULL)|1", await IndexAsync("users", "IX_users_sid", ct));
        Assert.Equal("([revoked_at] IS NOT NULL)|0", await IndexAsync("sessions", "IX_sessions_revoked_at", ct));
        Assert.Null(await ThreadIndexIncludesAsync(ct));
        Assert.Equal(0, await UncompressedMessageIndexesAsync(ct));

        // Down: back to exactly the M0 shape, data kept.
        await MigrateToAsync(InitMigration, ct);
        Assert.False(await ColumnExistsAsync("users", "sid", ct));
        Assert.False(await ColumnExistsAsync("sessions", "auth_method", ct));
        Assert.Null(await IndexAsync("sessions", "IX_sessions_revoked_at", ct));
        Assert.False(await TableExistsAsync("sign_in_handoffs", ct));
        Assert.False(await TableExistsAsync("data_protection_keys", ct));
        Assert.Equal("conversation_id", await ThreadIndexIncludesAsync(ct));
        Assert.Equal(0, await UncompressedMessageIndexesAsync(ct));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sessions WHERE id = @id;", ct, new SqlParameter("@id", sessionId)));

        // And up again, leaving the database where the fixture found it.
        await MigrateToAsync(target: null, ct);
        Assert.True(await ColumnExistsAsync("users", "sid", ct));
    }

    private async Task MigrateToAsync(string? target, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = fixture.CreateScope();
        YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        await db.GetService<IMigrator>().MigrateAsync(target, cancellationToken);
    }

    private async Task<bool> ColumnExistsAsync(string table, string column, CancellationToken cancellationToken) =>
        await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(@table) AND name = @column;",
            cancellationToken,
            new SqlParameter("@table", "dbo." + table),
            new SqlParameter("@column", column)) == 1;

    private async Task<bool> TableExistsAsync(string table, CancellationToken cancellationToken) =>
        await fixture.ScalarAsync<int>(
            "SELECT CASE WHEN OBJECT_ID(@table, N'U') IS NULL THEN 0 ELSE 1 END;",
            cancellationToken,
            new SqlParameter("@table", "dbo." + table)) == 1;

    /// <summary><c>filter|is_unique</c> of an index, or null when it does not exist.</summary>
    private Task<string?> IndexAsync(string table, string index, CancellationToken cancellationToken) =>
        fixture.ScalarAsync<string>(
            "SELECT i.filter_definition + N'|' + CONVERT(nvarchar(1), i.is_unique) FROM sys.indexes AS i WHERE i.object_id = OBJECT_ID(@table) AND i.name = @index;",
            cancellationToken,
            new SqlParameter("@table", "dbo." + table),
            new SqlParameter("@index", index));

    private Task<string?> ThreadIndexIncludesAsync(CancellationToken cancellationToken) =>
        fixture.ScalarAsync<string>(
            """
            SELECT STRING_AGG(c.name, ',')
            FROM sys.indexes AS i
            JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID('dbo.messages') AND i.name = 'IX_messages_parent_id_seq' AND ic.is_included_column = 1;
            """,
            cancellationToken);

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
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
