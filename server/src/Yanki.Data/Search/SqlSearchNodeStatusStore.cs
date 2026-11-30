using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Search;
using Yanki.Data.Chat;
using Yanki.Data.Modeling;

namespace Yanki.Data.Search;

/// <summary>
/// The <c>search_nodes</c> rows (T9). A node writes its own row every few seconds; the table holds a handful of rows. The
/// upsert is <c>UPDATE</c> then <c>INSERT</c> guarded by a catch on the key violation (the cluster registry's pattern).
/// <c>updated_at</c> is SQL Server's clock: the change sweep compares it with its own cutoff.
/// </summary>
public sealed class SqlSearchNodeStatusStore(SqlConnectionSource connections) : ISearchNodeStatusStore
{
    private const string Assignments = """
        ready = @ready, document_count = @document_count, message_cursor = @message_cursor, change_cursor = @change_cursor,
        feed_lag_ms = @feed_lag_ms, index_bytes = @index_bytes, rebuild_started_at = @rebuild_started_at,
        rebuild_completed_at = @rebuild_completed_at, rebuild_document_count = @rebuild_document_count,
        updated_at = SYSUTCDATETIME()
        """;

    private const string WriteSql = $"""
        SET NOCOUNT ON;
        UPDATE dbo.search_nodes SET {Assignments} WHERE node_id = @node_id;
        IF @@ROWCOUNT = 0
        BEGIN
            BEGIN TRY
                INSERT INTO dbo.search_nodes
                    (node_id, ready, document_count, message_cursor, change_cursor, feed_lag_ms, index_bytes,
                     rebuild_started_at, rebuild_completed_at, rebuild_document_count, updated_at)
                VALUES
                    (@node_id, @ready, @document_count, @message_cursor, @change_cursor, @feed_lag_ms, @index_bytes,
                     @rebuild_started_at, @rebuild_completed_at, @rebuild_document_count, SYSUTCDATETIME());
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() IN (2601, 2627)
                    UPDATE dbo.search_nodes SET {Assignments} WHERE node_id = @node_id;
                ELSE
                    THROW;
            END CATCH;
        END;
        """;

    private const string ReadAllSql = """
        SET NOCOUNT ON;
        SELECT node_id, ready, document_count, message_cursor, change_cursor, feed_lag_ms, index_bytes,
               rebuild_started_at, rebuild_completed_at, rebuild_document_count, updated_at
        FROM dbo.search_nodes
        ORDER BY node_id;
        """;

    /// <inheritdoc />
    public Task WriteAsync(SearchNodeStatus status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentException.ThrowIfNullOrEmpty(status.NodeId);
        return ChatSql.RunAsync(
            connections,
            WriteSql,
            command =>
            {
                command.Parameters.Add("@node_id", SqlDbType.NVarChar, 128).Value = status.NodeId;
                command.Parameters.Add("@ready", SqlDbType.Bit).Value = status.Ready;
                command.Parameters.Add("@document_count", SqlDbType.BigInt).Value = Math.Max(status.DocumentCount, 0);
                MessageIdStorage.AddParameter(command, "@message_cursor", status.Position.MessageId);
                command.Parameters.Add("@change_cursor", SqlDbType.BigInt).Value = Math.Max(status.Position.ChangeId, 0);
                command.Parameters.Add("@feed_lag_ms", SqlDbType.Int).Value = (object?)status.FeedLagMs ?? DBNull.Value;
                command.Parameters.Add("@index_bytes", SqlDbType.BigInt).Value = (object?)status.IndexBytes ?? DBNull.Value;
                AddTime(command, "@rebuild_started_at", status.RebuildStartedAt);
                AddTime(command, "@rebuild_completed_at", status.RebuildCompletedAt);
                command.Parameters.Add("@rebuild_document_count", SqlDbType.BigInt).Value = (object?)status.RebuildDocumentCount ?? DBNull.Value;
            },
            async (command, ct) => await command.ExecuteNonQueryAsync(ct),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SearchNodeStatus>> ReadAllAsync(CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ReadAllSql,
            static _ => { },
            async (command, ct) =>
            {
                var rows = new List<SearchNodeStatus>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(ReadStatus(reader));
                }

                return (IReadOnlyList<SearchNodeStatus>)rows;
            },
            cancellationToken);

    /// <summary>Reads one row of the status read (rows are buffered: no blocking read).</summary>
    private static SearchNodeStatus ReadStatus(SqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetBoolean(1),
        reader.GetInt64(2),
        new SearchFeedPosition(
            reader.IsDBNull(3) ? null : MessageIdStorage.Read(reader, 3),
            reader.IsDBNull(4) ? 0 : reader.GetInt64(4)),
        reader.IsDBNull(5) ? null : reader.GetInt32(5),
        reader.IsDBNull(6) ? null : reader.GetInt64(6),
        SearchSql.UtcOrNull(reader, 7),
        SearchSql.UtcOrNull(reader, 8),
        reader.IsDBNull(9) ? null : reader.GetInt64(9),
        SearchSql.Utc(reader, 10));

    private static void AddTime(SqlCommand command, string name, DateTime? value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified) : DBNull.Value;
    }
}
