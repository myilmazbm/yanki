using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;

namespace Yanki.Seed;

/// <summary>
/// What a seeded database holds and how it is laid out: SQL version and memory limit, row counts and sizes,
/// page fullness and depth of every index of the large tables (<c>sys.dm_db_index_physical_stats</c>, SAMPLED),
/// and the distributions of the plan. Written as JSON; carries no host, domain or account name.
/// </summary>
internal static class SeedReport
{
    private static readonly string[] Tables =
        ["messages", "conversation_members", "conversations", "dm_pairs", "users", "sessions"];

    public static async Task WriteAsync(SeedDatabase database, SeedState state, SeedPlan plan, Stream destination, CancellationToken cancellationToken)
    {
        await using var json = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("tool", "yanki-seed");
        json.WriteString("format", "yanki-seed-report/1");
        json.WriteString("generatedUtc", DateTime.UtcNow);
        json.WriteString("database", database.DatabaseName);
        json.WriteNumber("phase", state.Phase);
        json.WriteBoolean("complete", state.Phase >= SeedPhase.Done);
        if (state.Anchor is { } anchor)
        {
            json.WriteString("historyEndUtc", anchor);
        }

        json.WritePropertyName("parameters");
        json.WriteRawValue(plan.Parameters.ToCanonicalJson());

        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        await WriteSqlAsync(json, connection, cancellationToken);
        WritePlan(json, plan);
        await WriteTablesAsync(json, connection, cancellationToken);
        await WriteIndexesAsync(json, connection, cancellationToken);
        json.WriteEndObject();
        await json.FlushAsync(cancellationToken);
    }

    /// <summary>The plan's distributions only, without a database (the <c>plan</c> command).</summary>
    public static async Task WritePlanAsync(SeedPlan plan, Stream destination, CancellationToken cancellationToken)
    {
        await using var json = new Utf8JsonWriter(destination, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WritePropertyName("parameters");
        json.WriteRawValue(plan.Parameters.ToCanonicalJson());
        WritePlan(json, plan);
        json.WriteEndObject();
        await json.FlushAsync(cancellationToken);
    }

    private static async Task WriteSqlAsync(Utf8JsonWriter json, SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)),
                   CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(64)),
                   CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
                   CAST(SERVERPROPERTY('EngineEdition') AS int),
                   (SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()),
                   (SELECT CAST(value_in_use AS bigint) FROM sys.configurations WHERE name = N'max server memory (MB)'),
                   (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()),
                   (SELECT recovery_model_desc FROM sys.databases WHERE database_id = DB_ID()),
                   (SELECT is_auto_update_stats_async_on FROM sys.databases WHERE database_id = DB_ID());
            """,
            connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        json.WriteStartObject("sql");
        json.WriteString("productVersion", reader.GetString(0));
        json.WriteString("productLevel", reader.GetString(1));
        json.WriteString("edition", reader.GetString(2));
        json.WriteNumber("engineEdition", reader.GetInt32(3));
        json.WriteNumber("compatibilityLevel", reader.GetByte(4));
        json.WriteNumber("maxServerMemoryMb", reader.GetInt64(5));
        json.WriteBoolean("readCommittedSnapshot", reader.GetBoolean(6));
        json.WriteString("recoveryModel", reader.GetString(7));
        json.WriteBoolean("autoUpdateStatisticsAsync", reader.GetBoolean(8));
        json.WriteEndObject();
    }

    private static void WritePlan(Utf8JsonWriter json, SeedPlan plan)
    {
        json.WriteStartObject("plan");
        json.WriteNumber("users", plan.Parameters.Users);
        json.WriteStartObject("conversations");
        foreach (ConversationType type in Enum.GetValues<ConversationType>())
        {
            json.WriteNumber(type.ToString().ToLowerInvariant(), plan.Types.Count(t => t == type));
        }

        json.WriteEndObject();
        if (plan.Clamped5k > 0)
        {
            json.WriteNumber("channel5kSizeClampedTo", plan.Clamped5k);
        }

        int[] perUser = plan.MembershipsPerUser();
        json.WriteNumber("memberships", perUser.Sum(value => (long)value));
        WriteDistribution(json, "membershipsPerUser", perUser.Select(value => (long)value).ToArray());
        int[] sorted = [.. perUser];
        Array.Sort(sorted);
        if (sorted.Length > 0)
        {
            // The /sync measurement reports the top decile of users by memberships separately (plan §1.3 item 5).
            json.WriteNumber("topDecileMembershipsFrom", sorted[(int)(sorted.Length * 0.9)]);
        }

        long[] perConversation = new long[plan.ConversationCount];
        for (int c = 0; c < plan.ConversationCount; c++)
        {
            perConversation[c] = plan.MessageCount(c);
        }

        json.WriteNumber("messages", perConversation.Sum());
        json.WriteNumber("tailMessages", plan.TailCounts.Sum(value => (long)value));
        WriteDistribution(json, "messagesPerConversation", perConversation);
        json.WriteEndObject();
    }

    private static void WriteDistribution(Utf8JsonWriter json, string name, long[] values)
    {
        long[] sorted = [.. values];
        Array.Sort(sorted);
        json.WriteStartObject(name);
        if (sorted.Length > 0)
        {
            json.WriteNumber("min", sorted[0]);
            json.WriteNumber("p50", sorted[(int)((sorted.Length - 1) * 0.50)]);
            json.WriteNumber("p90", sorted[(int)((sorted.Length - 1) * 0.90)]);
            json.WriteNumber("p99", sorted[(int)((sorted.Length - 1) * 0.99)]);
            json.WriteNumber("max", sorted[^1]);
            json.WriteNumber("mean", Math.Round(sorted.Average(), 2));
        }

        json.WriteEndObject();
    }

    private static async Task WriteTablesAsync(Utf8JsonWriter json, SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT t.name, SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END),
                   SUM(ps.reserved_page_count), SUM(ps.used_page_count)
            FROM sys.dm_db_partition_stats AS ps
            JOIN sys.tables AS t ON t.object_id = ps.object_id
            WHERE SCHEMA_NAME(t.schema_id) = N'dbo' AND t.name IN (SELECT value FROM OPENJSON(@tables))
            GROUP BY t.name
            ORDER BY t.name;
            """,
            connection)
        { CommandTimeout = 600 };
        command.Parameters.Add("@tables", System.Data.SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(Tables);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        json.WriteStartArray("tables");
        while (await reader.ReadAsync(cancellationToken))
        {
            json.WriteStartObject();
            json.WriteString("name", reader.GetString(0));
            json.WriteNumber("rows", reader.GetInt64(1));
            json.WriteNumber("reservedMb", Math.Round(reader.GetInt64(2) * 8 / 1024.0, 1));
            json.WriteNumber("usedMb", Math.Round(reader.GetInt64(3) * 8 / 1024.0, 1));
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    private static async Task WriteIndexesAsync(Utf8JsonWriter json, SqlConnection connection, CancellationToken cancellationToken)
    {
        json.WriteStartArray("indexes");
        foreach (string table in Tables)
        {
            await using var command = new SqlCommand(
                """
                SELECT i.name, s.index_depth, s.page_count, s.avg_page_space_used_in_percent,
                       s.avg_fragmentation_in_percent, s.record_count, p.data_compression_desc, i.is_disabled
                FROM sys.indexes AS i
                CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), i.object_id, i.index_id, NULL, 'SAMPLED') AS s
                JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id AND p.partition_number = s.partition_number
                WHERE i.object_id = OBJECT_ID(@table) AND s.index_level = 0 AND s.alloc_unit_type_desc = N'IN_ROW_DATA'
                ORDER BY i.index_id;
                """,
                connection)
            { CommandTimeout = 0 };
            command.Parameters.Add("@table", System.Data.SqlDbType.NVarChar, 256).Value = "dbo." + table;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                json.WriteStartObject();
                json.WriteString("table", table);
                json.WriteString("index", await reader.IsDBNullAsync(0, cancellationToken) ? "(heap)" : reader.GetString(0));
                json.WriteNumber("depth", reader.GetByte(1));
                json.WriteNumber("leafPages", reader.GetInt64(2));
                await WriteNullableNumberAsync(json, "avgPageFullPercent", reader, 3, cancellationToken);
                await WriteNullableNumberAsync(json, "fragmentationPercent", reader, 4, cancellationToken);
                if (!await reader.IsDBNullAsync(5, cancellationToken))
                {
                    json.WriteNumber("leafRecords", reader.GetInt64(5));
                }

                json.WriteString("compression", reader.GetString(6));
                json.WriteBoolean("disabled", reader.GetBoolean(7));
                json.WriteEndObject();
            }
        }

        json.WriteEndArray();
    }

    private static async Task WriteNullableNumberAsync(Utf8JsonWriter json, string name, SqlDataReader reader, int ordinal, CancellationToken cancellationToken)
    {
        if (!await reader.IsDBNullAsync(ordinal, cancellationToken))
        {
            json.WriteNumber(name, Math.Round(reader.GetDouble(ordinal), 2));
        }
    }

    /// <summary>One-line summary for the console.</summary>
    public static string Summary(SeedPlan plan) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"plan: {plan.Parameters.Users} users, {plan.ConversationCount} conversations, {plan.Members.Length} memberships, " +
            $"{plan.BulkCounts.Sum(v => (long)v) + plan.TailCounts.Sum(v => (long)v)} messages ({plan.TailCounts.Sum(v => (long)v)} in the tail)");
}
