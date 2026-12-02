using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Data.Modeling;

namespace Yanki.Data.Chat;

/// <summary>
/// The reads behind delivery to other users (T2 gap fill, T3 i catch-up, T8 replay). Each is one statement, so the
/// rows and <c>members_rev</c> (and for replay, membership and the visibility frontier) share one RCSI snapshot.
/// </summary>
public sealed class SqlDeliveryReader(SqlConnectionSource connections) : IDeliveryReader
{
    // The stored message columns of a replay stream (alias a or b), in the order of the stream-0 row above.
    private static string StreamColumns(string alias) =>
        ("m.id, m.conversation_id, m.seq, m.rev, m.sender_id, m.client_msg_id, m.body, m.metadata, m.created_at, " +
         "m.deleted_at, m.parent_id, m.kind, m.edited_at, m.mentions, m.reaction_summary, m.deleted_by")
            .Replace("m.", alias + ".", StringComparison.Ordinal);

    private const string ForwardSql = $"""
        SET NOCOUNT ON;
        SELECT c.last_seq, c.members_rev, {ChatSql.MessageColumns}
        FROM dbo.conversations AS c
        OUTER APPLY (SELECT TOP (@limit) m.*
                     FROM dbo.messages AS m
                     WHERE m.conversation_id = c.id
                       AND m.seq > @after_seq
                       AND m.seq <= COALESCE(@through_seq, c.last_seq)
                     ORDER BY m.seq) AS m
        {ChatSql.ThreadJoin}
        WHERE c.id = @conversation_id
        ORDER BY m.seq;
        """;

    // A range seek on the time-ordered unique index of messages.id (plan T13), never a scan: FORCESEEK pins the
    // index; the key lookup and the conversation seek are per returned row. "After an id" is "at or after the next
    // id", so one statement serves both pages.
    private const string RecentSql = $"""
        SET NOCOUNT ON;
        SELECT c.members_rev, {ChatSql.MessageColumns}
        FROM (SELECT TOP (@take) i.conversation_id, i.seq
              FROM dbo.messages AS i WITH (FORCESEEK (IX_messages_id (id)))
              WHERE i.id >= @bound
              ORDER BY i.id) AS k
        JOIN dbo.messages AS m ON m.conversation_id = k.conversation_id AND m.seq = k.seq
        JOIN dbo.conversations AS c ON c.id = m.conversation_id
        {ChatSql.ThreadJoin}
        ORDER BY m.id;
        """;

    // One statement for every conversation of a replay: the bounds row (stream 0) and up to limit + 1 rows of each
    // requested stream, ordered by request then stream then seq/rev. The member join applies membership; the seq
    // stream starts at max(after_seq, V - 1) and the rev stream keeps seq >= V (K7).
    // Access paths are pinned (P20 (fu), docs/data-model.md "Erişim yolları"): the requests drive nested loops with one
    // seek on the caller's member row (a request the caller is not a member of stops there) and one clustered seek on
    // conversations each; the seq stream is a range seek on the clustered key; the rev stream is a range seek on the
    // filtered (conversation_id, rev) index with one key lookup per returned row. Left to the optimizer the rev stream
    // read the whole conversation along the clustered key and sorted it by rev (121,000 reads for one row of a
    // 4.4M-message channel), on every compile.
    private static readonly string ReplaySql = $"""
        SET NOCOUNT ON;
        WITH r AS (
            SELECT j.i, j.cid, j.after_seq, j.through_seq, j.after_rev, j.through_rev, j.lim
            FROM OPENJSON(@reads) WITH (
                i int '$.i', cid uniqueidentifier '$.c', after_seq bigint '$.as', through_seq bigint '$.ts',
                after_rev bigint '$.ar', through_rev bigint '$.tr', lim int '$.l') AS j),
        s AS (
            SELECT r.i, r.cid, r.after_seq, r.after_rev, r.lim,
                   c.last_seq, c.last_rev, c.members_rev, cm.visible_from_seq,
                   COALESCE(r.through_seq, c.last_seq) AS through_seq,
                   COALESCE(r.through_rev, c.last_rev) AS through_rev,
                   CASE WHEN r.after_seq > cm.visible_from_seq - 1 THEN r.after_seq ELSE cm.visible_from_seq - 1 END AS from_seq
            FROM r
            INNER LOOP JOIN dbo.conversation_members AS cm WITH (FORCESEEK) ON cm.conversation_id = r.cid AND cm.user_id = @user_id
            INNER LOOP JOIN dbo.conversations AS c WITH (FORCESEEK) ON c.id = r.cid)
        SELECT s.i, s.cid, s.through_seq, s.through_rev, s.last_seq, s.last_rev, s.visible_from_seq, s.members_rev,
               m.stream, {ChatSql.MessageColumns}
        FROM s
        CROSS APPLY (
            SELECT 0 AS stream, CONVERT(bigint, NULL) AS ord, CONVERT(binary(16), NULL) AS id,
                   CONVERT(uniqueidentifier, NULL) AS conversation_id, CONVERT(bigint, NULL) AS seq,
                   CONVERT(bigint, NULL) AS rev, CONVERT(uniqueidentifier, NULL) AS sender_id,
                   CONVERT(uniqueidentifier, NULL) AS client_msg_id, CONVERT(nvarchar(4000), NULL) AS body,
                   CONVERT(nvarchar(max), NULL) AS metadata, CONVERT(datetime2(3), NULL) AS created_at,
                   CONVERT(datetime2(3), NULL) AS deleted_at, CONVERT(binary(16), NULL) AS parent_id,
                   CONVERT(tinyint, NULL) AS kind, CONVERT(datetime2(3), NULL) AS edited_at,
                   CONVERT(varbinary(321), NULL) AS mentions, CONVERT(varchar(2000), NULL) AS reaction_summary,
                   CONVERT(uniqueidentifier, NULL) AS deleted_by
            UNION ALL
            SELECT 1, a.seq, {StreamColumns("a")}
            FROM (SELECT TOP (s.lim + 1) m.*
                  FROM dbo.messages AS m
                  WHERE s.after_seq IS NOT NULL AND s.lim > 0
                    AND m.conversation_id = s.cid AND m.seq > s.from_seq AND m.seq <= s.through_seq
                  ORDER BY m.seq) AS a
            UNION ALL
            SELECT 2, b.rev, {StreamColumns("b")}
            FROM (SELECT TOP (s.lim + 1) m.*
                  FROM dbo.messages AS m WITH (FORCESEEK ({ChatSql.RevIndex} (conversation_id, rev)))
                  WHERE s.after_rev IS NOT NULL AND s.lim > 0
                    AND m.conversation_id = s.cid AND m.rev IS NOT NULL
                    AND m.rev > s.after_rev AND m.rev <= s.through_rev
                    AND m.seq >= s.visible_from_seq
                  ORDER BY m.rev) AS b) AS m
        {ChatSql.ThreadJoin}
        ORDER BY s.i, m.stream, m.ord;
        """;

    /// <inheritdoc />
    public Task<ForwardPage?> ReadForwardAsync(Guid conversationId, long afterSeq, long? throughSeq, int limit, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ForwardSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddInt64(command, "@after_seq", afterSeq);
                ChatSql.AddInt64(command, "@through_seq", throughSeq);
                ChatSql.AddInt32(command, "@limit", Math.Max(limit, 0));
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                bool exists = false;
                long lastSeq = 0;
                long membersRev = 0;
                var rows = new List<ChatMessageRecord>();
                while (await reader.ReadAsync(ct))
                {
                    exists = true;
                    lastSeq = reader.GetInt64(0);
                    membersRev = reader.GetInt64(1);
                    if (ChatSql.ReadMessage(reader, 2) is { } message)
                    {
                        rows.Add(message);
                    }
                }

                return exists ? new ForwardPage(conversationId, rows, lastSeq, membersRev) : null;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<RecentPage> ReadRecentAsync(DateTime fromUtc, Guid? afterId, int limit, CancellationToken cancellationToken)
    {
        int take = Math.Max(limit, 1);

        return ChatSql.RunAsync(
            connections,
            RecentSql,
            command =>
            {
                ChatSql.AddInt32(command, "@take", take + 1);
                SqlParameter bound = command.Parameters.Add("@bound", SqlDbType.Binary, 16);
                bound.Value = afterId.HasValue ? Next(MessageIdStorage.ToBytes(afterId.Value)) : LowerBound(fromUtc);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                var rows = new List<RecentMessage>(take + 1);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(new RecentMessage(ChatSql.ReadMessage(reader, 1)!, reader.GetInt64(0)));
                }

                if (rows.Count <= take)
                {
                    return new RecentPage(rows, null);
                }

                rows.RemoveAt(rows.Count - 1);
                return new RecentPage(rows, rows[^1].Message.Id);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ReplayReadResult>> ReadReplayAsync(Guid userId, IReadOnlyList<ReplayRead> reads, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reads);
        if (reads.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<ReplayReadResult>>([]);
        }

        return ChatSql.RunAsync(
            connections,
            ReplaySql,
            command =>
            {
                ChatSql.AddGuid(command, "@user_id", userId);
                command.Parameters.Add("@reads", SqlDbType.NVarChar, -1).Value = ReadsJson(reads);
            },
            async (command, ct) =>
            {
                var results = new List<ReplayReadResult>(reads.Count);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);

                ReplayAccumulator? current = null;
                while (await reader.ReadAsync(ct))
                {
                    int index = reader.GetInt32(0);
                    if (current is null || current.Index != index)
                    {
                        if (current is not null)
                        {
                            results.Add(current.Build());
                        }

                        current = new ReplayAccumulator(index, reads[index], reader);
                    }

                    int stream = reader.GetInt32(8);
                    if (stream != 0 && ChatSql.ReadMessage(reader, 9) is { } message)
                    {
                        (stream == 1 ? current.Appended : current.Changed).Add(message);
                    }
                }

                if (current is not null)
                {
                    results.Add(current.Build());
                }

                return (IReadOnlyList<ReplayReadResult>)results;
            },
            cancellationToken);
    }

    /// <summary>The smallest stored id whose UUIDv7 time is at or after <paramref name="fromUtc"/>.</summary>
    internal static byte[] LowerBound(DateTime fromUtc)
    {
        long ms = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        ms = Math.Clamp(ms, 0, (1L << 48) - 1);
        byte[] bytes = new byte[16];
        bytes[0] = (byte)(ms >> 40);
        bytes[1] = (byte)(ms >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(2), (uint)ms);
        return bytes;
    }

    /// <summary>The next 128-bit big-endian value: the smallest stored id greater than <paramref name="bytes"/>.</summary>
    private static byte[] Next(byte[] bytes)
    {
        for (int i = bytes.Length - 1; i >= 0; i--)
        {
            if (++bytes[i] != 0)
            {
                return bytes;
            }
        }

        throw new InvalidOperationException("No message id follows the largest possible id.");
    }

    private static string ReadsJson(IReadOnlyList<ReplayRead> reads)
    {
        var json = new StringBuilder("[");
        for (int i = 0; i < reads.Count; i++)
        {
            ReplayRead read = reads[i];
            if (i > 0)
            {
                json.Append(',');
            }

            json.Append(CultureInfo.InvariantCulture, $"{{\"i\":{i},\"c\":\"{read.ConversationId:D}\"");
            AppendNumber(json, "as", read.AfterSeq is { } afterSeq ? Math.Max(afterSeq, 0) : null);
            AppendNumber(json, "ts", read.ThroughSeq);
            AppendNumber(json, "ar", read.AfterRev is { } afterRev ? Math.Max(afterRev, 0) : null);
            AppendNumber(json, "tr", read.ThroughRev);
            AppendNumber(json, "l", Math.Max(read.Limit, 0));
            json.Append('}');
        }

        return json.Append(']').ToString();
    }

    private static void AppendNumber(StringBuilder json, string name, long? value)
    {
        if (value.HasValue)
        {
            json.Append(CultureInfo.InvariantCulture, $",\"{name}\":{value.Value}");
        }
    }

    private sealed class ReplayAccumulator
    {
        private readonly ReplayRead _read;
        private readonly Guid _conversationId;
        private readonly long _throughSeq;
        private readonly long _throughRev;
        private readonly long _lastSeq;
        private readonly long _lastRev;
        private readonly long _visibleFrom;
        private readonly long _membersRev;

        public ReplayAccumulator(int index, ReplayRead read, SqlDataReader reader)
        {
            Index = index;
            _read = read;
            _conversationId = reader.GetGuid(1);
            _throughSeq = reader.GetInt64(2);
            _throughRev = reader.GetInt64(3);
            _lastSeq = reader.GetInt64(4);
            _lastRev = reader.GetInt64(5);
            _visibleFrom = reader.GetInt64(6);
            _membersRev = reader.GetInt64(7);
        }

        public int Index { get; }

        public List<ChatMessageRecord> Appended { get; } = [];

        public List<ChatMessageRecord> Changed { get; } = [];

        public ReplayReadResult Build()
        {
            int limit = Math.Max(_read.Limit, 0);
            bool appendedComplete = true;
            bool changedComplete = true;

            if (_read.AfterSeq is { } afterSeq)
            {
                if (limit == 0)
                {
                    // Bounds only: seq is gapless and every seq at or above V is visible.
                    appendedComplete = Math.Max(Math.Max(afterSeq, 0), _visibleFrom - 1) >= _throughSeq;
                }
                else if (Appended.Count > limit)
                {
                    Appended.RemoveAt(Appended.Count - 1);
                    appendedComplete = false;
                }
            }

            if (_read.AfterRev is { } afterRev)
            {
                if (limit == 0)
                {
                    changedComplete = Math.Max(afterRev, 0) >= _throughRev;
                }
                else if (Changed.Count > limit)
                {
                    Changed.RemoveAt(Changed.Count - 1);
                    changedComplete = false;
                }
            }

            return new ReplayReadResult(
                _conversationId,
                _throughSeq,
                _throughRev,
                _lastSeq,
                _lastRev,
                _visibleFrom,
                _membersRev,
                Appended,
                Changed,
                appendedComplete,
                changedComplete);
        }
    }
}
