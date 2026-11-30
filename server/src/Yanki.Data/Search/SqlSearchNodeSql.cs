using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Data.Chat;
using Yanki.Data.Modeling;

namespace Yanki.Data.Search;

/// <summary>The search node's SQL beyond the feed contract (see <see cref="ISearchNodeSql"/>).</summary>
public sealed class SqlSearchNodeSql(SqlConnectionSource connections) : ISearchNodeSql
{
    /// <summary>Most seqs one range of <see cref="ReadMessagesAsync"/> reads.</summary>
    public const int MaxSeqsPerRange = 1_000;

    // Keys only: the unique index on messages.id carries the clustered key (conversation_id, seq), so this is a range seek
    // with no key lookup. The second result set is the clock after the read.
    private const string SettledKeysSql = $"""
        SET NOCOUNT ON;
        {SearchSql.DeclareBound}
        SELECT TOP (@limit) i.id, i.conversation_id, i.seq
        FROM dbo.messages AS i WITH (FORCESEEK (IX_messages_id (id)))
        WHERE i.id > @after AND i.id <= @bound
        ORDER BY i.id;
        SELECT @now, CAST(SYSUTCDATETIME() AS datetime2(3));
        """;

    private const string MessagesSql = $"""
        SET NOCOUNT ON;
        SELECT {SearchSql.MessageColumns}
        FROM OPENJSON(@ranges) WITH (i int '$.i', c uniqueidentifier '$.c', f bigint '$.f', t bigint '$.t') AS r
        CROSS APPLY (SELECT TOP (1000) x.*
                     FROM dbo.messages AS x
                     WHERE x.conversation_id = r.c AND x.seq >= r.f AND x.seq <= r.t
                     ORDER BY x.seq) AS m
        ORDER BY r.i, m.seq;
        """;

    private const string LastSeqsSql = """
        SET NOCOUNT ON;
        SELECT c.id, c.last_seq
        FROM OPENJSON(@ids) WITH (id uniqueidentifier '$') AS j
        JOIN dbo.conversations AS c ON c.id = j.id;
        SELECT SYSUTCDATETIME();
        """;

    // No index on changed_at: the backward walk of the clustered key stops at the first row old enough, which is the
    // newest such row because ids follow insertion time. It reads only the rows younger than the age.
    private const string ChangeStartSql = """
        SET NOCOUNT ON;
        SELECT ISNULL((SELECT TOP (1) c.id
                       FROM dbo.message_changes AS c
                       WHERE c.changed_at < DATEADD(millisecond, -@age_ms, SYSUTCDATETIME())
                       ORDER BY c.id DESC), 0);
        """;

    private const string RetentionSql = """
        SET NOCOUNT ON;
        SELECT SYSUTCDATETIME(),
               (SELECT n.updated_at FROM dbo.search_nodes AS n WHERE n.node_id = @node_id),
               (SELECT TOP (1) c.changed_at FROM dbo.message_changes AS c WHERE c.id > @change_id ORDER BY c.id);
        """;

    // docs/data-model.md, message_changes "Saklama". A node counts while its status row is younger than the retention and
    // the first change it has not read is younger too (a node behind retention is not ready and rebuilds, T9); the sweep
    // never passes the smallest cursor of the counting nodes. With none counting the retention alone applies. The batch
    // looks at the oldest rows by the clustered key only and deletes those that qualify: an old row behind a younger one
    // waits for the next sweep, and the statement never walks the table. The batch stays under the 5,000-lock escalation
    // threshold, so the change inserts at the other end of the key never wait for a table lock.
    private const string SweepSql = """
        SET NOCOUNT ON;
        DECLARE @now datetime2(3) = SYSUTCDATETIME();
        DECLARE @cutoff datetime2(3) = DATEADD(second, -@retention_s, @now);
        DECLARE @keep bigint = (
            SELECT MIN(ISNULL(n.change_cursor, 0))
            FROM dbo.search_nodes AS n
            WHERE n.updated_at >= @cutoff
              AND ISNULL((SELECT TOP (1) c.changed_at
                          FROM dbo.message_changes AS c
                          WHERE c.id > ISNULL(n.change_cursor, 0)
                          ORDER BY c.id), @now) >= @cutoff);
        WITH d AS (SELECT TOP (@batch) c.id, c.changed_at FROM dbo.message_changes AS c ORDER BY c.id)
        DELETE FROM d WHERE d.changed_at < @cutoff AND (@keep IS NULL OR d.id <= @keep);
        SELECT @@ROWCOUNT;
        """;

    /// <inheritdoc />
    public Task<SettledKeysPage> ReadSettledKeysAsync(Guid? afterId, TimeSpan margin, int limit, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            SettledKeysSql,
            command =>
            {
                SearchSql.AddAfter(command, afterId);
                SearchSql.AddMargin(command, margin);
                ChatSql.AddInt32(command, "@limit", Math.Max(limit, 1));
            },
            async (command, ct) =>
            {
                var keys = new List<MessageKey>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    keys.Add(new MessageKey(MessageIdStorage.Read(reader, 0), reader.GetGuid(1), reader.GetInt64(2)));
                }

                await reader.NextResultAsync(ct);
                await reader.ReadAsync(ct);
                return new SettledKeysPage(keys, SearchSql.Utc(reader, 0), SearchSql.Utc(reader, 1));
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<SearchRow>> ReadMessagesAsync(IReadOnlyList<SeqRange> ranges, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<SearchRow>>([]);
        }

        return ChatSql.RunAsync(
            connections,
            MessagesSql,
            command => command.Parameters.Add("@ranges", SqlDbType.NVarChar, -1).Value = RangesJson(ranges),
            async (command, ct) =>
            {
                var rows = new List<SearchRow>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(SearchSql.ReadRow(reader, 0)!);
                }

                return (IReadOnlyList<SearchRow>)rows;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<LastSeqRead> ReadLastSeqsAsync(IReadOnlyList<Guid> conversationIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversationIds);
        return ChatSql.RunAsync(
            connections,
            LastSeqsSql,
            command => ChatSql.AddIdArray(command, "@ids", conversationIds),
            async (command, ct) =>
            {
                var lastSeqs = new Dictionary<Guid, long>(conversationIds.Count);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    lastSeqs[reader.GetGuid(0)] = reader.GetInt64(1);
                }

                await reader.NextResultAsync(ct);
                await reader.ReadAsync(ct);
                return new LastSeqRead(lastSeqs, SearchSql.Utc(reader, 0));
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<long> ReadChangeStartAsync(TimeSpan age, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ChangeStartSql,
            command => ChatSql.AddInt32(command, "@age_ms", (int)Math.Clamp(age.TotalMilliseconds, 0, int.MaxValue)),
            async (command, ct) => Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture),
            cancellationToken);

    /// <inheritdoc />
    public Task<RetentionState> ReadRetentionStateAsync(string nodeId, long changeId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        return ChatSql.RunAsync(
            connections,
            RetentionSql,
            command =>
            {
                command.Parameters.Add("@node_id", SqlDbType.NVarChar, 128).Value = nodeId;
                ChatSql.AddInt64(command, "@change_id", Math.Max(changeId, 0));
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                await reader.ReadAsync(ct);
                return new RetentionState(SearchSql.Utc(reader, 0), SearchSql.UtcOrNull(reader, 1), SearchSql.UtcOrNull(reader, 2));
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> SweepChangesAsync(TimeSpan retention, int batchSize, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            SweepSql,
            command =>
            {
                ChatSql.AddInt32(command, "@retention_s", (int)Math.Clamp(retention.TotalSeconds, 1, int.MaxValue));
                ChatSql.AddInt32(command, "@batch", Math.Clamp(batchSize, 1, 4_000));
            },
            async (command, ct) => Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture),
            cancellationToken);

    /// <inheritdoc />
    public Task<DateTime> ReadClockAsync(CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            "SELECT SYSUTCDATETIME();",
            static _ => { },
            async (command, ct) => DateTime.SpecifyKind((DateTime)(await command.ExecuteScalarAsync(ct))!, DateTimeKind.Utc),
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteStatusAsync(string nodeId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeId);
        return ChatSql.RunAsync(
            connections,
            "DELETE FROM dbo.search_nodes WHERE node_id = @node_id;",
            command => command.Parameters.Add("@node_id", SqlDbType.NVarChar, 128).Value = nodeId,
            async (command, ct) => await command.ExecuteNonQueryAsync(ct) > 0,
            cancellationToken);
    }

    private static string RangesJson(IReadOnlyList<SeqRange> ranges)
    {
        var json = new StringBuilder("[");
        for (int i = 0; i < ranges.Count; i++)
        {
            SeqRange range = ranges[i];
            if (i > 0)
            {
                json.Append(',');
            }

            json.Append(CultureInfo.InvariantCulture, $"{{\"i\":{i},\"c\":\"{range.ConversationId:D}\",\"f\":{range.FromSeq},\"t\":{range.ThroughSeq}}}");
        }

        return json.Append(']').ToString();
    }
}
