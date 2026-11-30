using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Users;

/// <summary>Writes directory rows straight into <c>dbo.users</c> of a test database (any writer may change them).</summary>
internal static class UserDirectorySql
{
    /// <summary>
    /// One user row as the tests seed it; <paramref name="State"/> 0 active, 1 disabled, 2 deleted. The other directory
    /// columns are optional (the 50,000-user measurement fills them to the width of directory-synced rows).
    /// </summary>
    public sealed record Row(
        Guid Id, string DisplayName, string? Upn, byte State = 0,
        string? Email = null, string? Sid = null, string? ExternalId = null, string? Title = null, string? Department = null,
        bool IsBot = false);

    /// <summary>Inserts <paramref name="rows"/> with one bulk copy.</summary>
    public static async Task InsertAsync(YankiDatabaseFixture fixture, IReadOnlyList<Row> rows, CancellationToken cancellationToken)
    {
        DateTime now = fixture.Clock.GetUtcNow().UtcDateTime;
        using var table = new DataTable();
        table.Columns.Add("id", typeof(Guid));
        table.Columns.Add("identity_source_id", typeof(Guid));
        table.Columns.Add("home_domain", typeof(string));
        table.Columns.Add("user_name", typeof(string));
        table.Columns.Add("upn", typeof(string));
        table.Columns.Add("display_name", typeof(string));
        table.Columns.Add("email", typeof(string));
        table.Columns.Add("sid", typeof(string));
        table.Columns.Add("external_id", typeof(string));
        table.Columns.Add("title", typeof(string));
        table.Columns.Add("department", typeof(string));
        table.Columns.Add("state", typeof(byte));
        table.Columns.Add("is_bot", typeof(bool));
        table.Columns.Add("is_org_admin", typeof(bool));
        table.Columns.Add("is_org_admin_granted", typeof(bool));
        table.Columns.Add("created_at", typeof(DateTime));
        table.Columns.Add("updated_at", typeof(DateTime));
        foreach (Row row in rows)
        {
            table.Rows.Add(
                row.Id, fixture.IdentitySourceId, "yanki.test", row.Id.ToString("N"), (object?)row.Upn ?? DBNull.Value,
                row.DisplayName, Value(row.Email), Value(row.Sid), Value(row.ExternalId), Value(row.Title), Value(row.Department),
                row.State, row.IsBot, false, false, now, now);
        }

        await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
        using var bulk = new SqlBulkCopy(connection) { DestinationTableName = "dbo.users", BulkCopyTimeout = 600 };
        foreach (DataColumn column in table.Columns)
        {
            bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        }

        await bulk.WriteToServerAsync(table, cancellationToken);
    }

    private static object Value(string? text) => (object?)text ?? DBNull.Value;

    /// <summary>Runs one statement against the test database.</summary>
    public static async Task ExecuteAsync(YankiDatabaseFixture fixture, string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
