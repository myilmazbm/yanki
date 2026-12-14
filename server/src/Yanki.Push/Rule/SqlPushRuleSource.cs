using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;
using Yanki.Data.Modeling;

namespace Yanki.Push.Rule;

/// <summary>A new message and one member it may reach (none when <see cref="RecipientId"/> is null).</summary>
internal sealed record MessageCandidate(
    Guid MessageId,
    Guid ConversationId,
    long Seq,
    Guid SenderId,
    ConversationType Type,
    byte[]? Mentions,
    Guid? RecipientId,
    NotifyLevel Level);

/// <summary>A page of the new-message read: the rows and where the next page starts.</summary>
/// <param name="Rows">Messages with their candidate recipients (a message without one appears once, recipient null).</param>
/// <param name="LastMessageId">The last message id read; null when the page was empty.</param>
/// <param name="MessageCount">Messages in the page.</param>
internal sealed record MessagePage(IReadOnlyList<MessageCandidate> Rows, Guid? LastMessageId, int MessageCount);

/// <summary>A participant row that rings, of a call in a conversation.</summary>
internal sealed record RingingRow(Guid CallId, Guid ConversationId, Guid UserId, DateTime RingDeadline, DateTime StartedAt);

/// <summary>Where a participant row stands now, with the member's notification settings in the call's conversation.</summary>
internal sealed record ParticipantNow(Guid CallId, Guid UserId, CallParticipantState State, Guid? ConversationId, bool Member, bool Muted, NotifyLevel Level);

/// <summary>
/// M5 (T15 a): the push rule's reads. Each is one statement under RCSI, reads committed rows only, holds nothing after
/// the statement and puts no work on the send path (the send path is not changed and knows nothing of push).
/// </summary>
internal interface IPushRuleSource
{
    /// <summary>The cursor to start from when there is none: SQL Server's clock less <paramref name="margin"/>, as a message id bound.</summary>
    Task<Guid> ReadStartCursorAsync(TimeSpan margin, CancellationToken cancellationToken);

    /// <summary>
    /// New messages after <paramref name="after"/> (and no older than <paramref name="maxAge"/>) up to SQL Server's clock
    /// less <paramref name="margin"/>, in id (time) order, at most <paramref name="limit"/>, each with the members it may
    /// reach: not the sender, not muted, not at <c>none</c>, the message visible to them, and with at least one web push
    /// subscription. Call cards, system notices, deleted messages and a channel message that mentions nobody have no
    /// candidate. When nobody at all has a subscription, no member is read.
    /// </summary>
    Task<MessagePage> ReadMessagesAsync(Guid? after, TimeSpan margin, TimeSpan maxAge, int limit, CancellationToken cancellationToken);

    /// <summary>Rows that ring now (calls in a conversation, before their deadline), of people with a subscription.</summary>
    Task<IReadOnlyList<RingingRow>> ReadRingingAsync(CancellationToken cancellationToken);

    /// <summary>The present state of these participant rows.</summary>
    Task<IReadOnlyList<ParticipantNow>> ReadParticipantsAsync(IReadOnlyCollection<(Guid CallId, Guid UserId)> rows, CancellationToken cancellationToken);

    /// <summary>The read positions of these memberships; a membership that no longer exists is absent.</summary>
    Task<IReadOnlyDictionary<(Guid ConversationId, Guid UserId), long>> ReadLastReadAsync(IReadOnlyCollection<(Guid ConversationId, Guid UserId)> memberships, CancellationToken cancellationToken);
}

/// <summary><see cref="IPushRuleSource"/> over ADO.NET.</summary>
internal sealed class SqlPushRuleSource(SqlConnectionSource connections) : IPushRuleSource
{
    private const int CommandTimeoutSeconds = 15;

    // SQL Server's clock less a margin, as the upper bound of a time-ordered message id (the search feed's bound: the
    // 48-bit millisecond time of a UUIDv7, every other byte at its maximum); and the floor, every other byte at zero.
    private const string DeclareBounds = """
        DECLARE @now datetime2(3) = SYSUTCDATETIME();
        DECLARE @bound binary(16) = CAST(
            SUBSTRING(CAST(DATEDIFF_BIG(millisecond, CONVERT(datetime2(3), '1970-01-01'), DATEADD(millisecond, -@margin_ms, @now)) AS binary(8)), 3, 6)
            + 0xFFFFFFFFFFFFFFFFFFFF AS binary(16));
        """;

    private const string StartSql = $"""
        SET NOCOUNT ON;
        {DeclareBounds}
        SELECT @bound;
        """;

    // The page is a range seek on the time-ordered unique index of messages.id (the search feed's pattern); the members
    // are read only when a subscription exists anywhere (a start-up filter: with none, no member row is touched), only for
    // messages that can reach anybody, and then one seek on the subscriptions' user index per member left.
    private const string MessagesSql = $"""
        SET NOCOUNT ON;
        {DeclareBounds}
        DECLARE @floor binary(16) = CAST(
            SUBSTRING(CAST(DATEDIFF_BIG(millisecond, CONVERT(datetime2(3), '1970-01-01'), DATEADD(millisecond, -@max_age_ms, @now)) AS binary(8)), 3, 6)
            + 0x00000000000000000000 AS binary(16));
        DECLARE @from binary(16) = CASE WHEN @after > @floor THEN @after ELSE @floor END;
        DECLARE @any bit = CASE WHEN EXISTS (SELECT 1 FROM dbo.web_push_subscriptions) THEN 1 ELSE 0 END;
        SELECT k.id, k.conversation_id, k.seq, m.sender_id, c.type, m.mentions, r.user_id, r.notify_level
        FROM (SELECT TOP (@limit) i.id, i.conversation_id, i.seq
              FROM dbo.messages AS i WITH (FORCESEEK (IX_messages_id (id)))
              WHERE i.id > @from AND i.id <= @bound
              ORDER BY i.id) AS k
        JOIN dbo.messages AS m ON m.conversation_id = k.conversation_id AND m.seq = k.seq
        JOIN dbo.conversations AS c ON c.id = k.conversation_id
        OUTER APPLY (
            SELECT cm.user_id, cm.notify_level
            FROM dbo.conversation_members AS cm
            WHERE @any = 1
              AND m.kind IN (0, 2) AND m.deleted_at IS NULL
              AND (c.type <> 2 OR m.mentions IS NOT NULL)
              AND cm.conversation_id = k.conversation_id
              AND cm.user_id <> m.sender_id
              AND cm.muted = 0 AND cm.notify_level <> 2
              AND cm.visible_from_seq <= k.seq
              AND EXISTS (SELECT 1 FROM dbo.web_push_subscriptions AS w WHERE w.user_id = cm.user_id)) AS r
        ORDER BY k.id;
        """;

    // IX_calls_ringing holds exactly the calls with a ringing row (state < 2 AND ring_deadline IS NOT NULL).
    private const string RingingSql = """
        SET NOCOUNT ON;
        SELECT c.id, c.conversation_id, p.user_id, c.ring_deadline, c.started_at
        FROM dbo.calls AS c WITH (INDEX (IX_calls_ringing))
        JOIN dbo.call_participants AS p ON p.call_id = c.id
        WHERE c.state < 2 AND c.ring_deadline IS NOT NULL AND c.ring_deadline > SYSUTCDATETIME()
          AND c.kind IN (0, 1) AND c.conversation_id IS NOT NULL
          AND p.state = 1
          AND EXISTS (SELECT 1 FROM dbo.web_push_subscriptions AS w WHERE w.user_id = p.user_id);
        """;

    private const string ParticipantsSql = """
        SET NOCOUNT ON;
        SELECT p.call_id, p.user_id, p.state, c.conversation_id,
               CAST(CASE WHEN cm.user_id IS NULL THEN 0 ELSE 1 END AS bit), ISNULL(cm.muted, 0), ISNULL(cm.notify_level, 0)
        FROM OPENJSON(@rows) WITH (c uniqueidentifier '$.c', u uniqueidentifier '$.u') AS j
        JOIN dbo.call_participants AS p ON p.call_id = j.c AND p.user_id = j.u
        JOIN dbo.calls AS c ON c.id = p.call_id
        LEFT JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.conversation_id AND cm.user_id = p.user_id;
        """;

    private const string LastReadSql = """
        SET NOCOUNT ON;
        SELECT cm.conversation_id, cm.user_id, cm.last_read_seq
        FROM OPENJSON(@rows) WITH (c uniqueidentifier '$.c', u uniqueidentifier '$.u') AS j
        JOIN dbo.conversation_members AS cm ON cm.conversation_id = j.c AND cm.user_id = j.u;
        """;

    public async Task<Guid> ReadStartCursorAsync(TimeSpan margin, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(StartSql, connection);
        AddMilliseconds(command, "@margin_ms", margin);
        object? bound = await command.ExecuteScalarAsync(cancellationToken);
        return MessageIdStorage.FromBytes((byte[])bound!);
    }

    public async Task<MessagePage> ReadMessagesAsync(Guid? after, TimeSpan margin, TimeSpan maxAge, int limit, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(MessagesSql, connection);
        command.Parameters.Add("@after", SqlDbType.Binary, 16).Value = after is { } id ? MessageIdStorage.ToBytes(id) : new byte[16];
        AddMilliseconds(command, "@margin_ms", margin);
        AddMilliseconds(command, "@max_age_ms", maxAge);
        command.Parameters.Add("@limit", SqlDbType.Int).Value = Math.Max(1, limit);

        var rows = new List<MessageCandidate>();
        Guid? last = null;
        int count = 0;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            Guid messageId = MessageIdStorage.FromBytes((byte[])reader[0]);
            if (messageId != last)
            {
                count++;
                last = messageId;
            }

            rows.Add(new MessageCandidate(
                messageId,
                reader.GetGuid(1),
                reader.GetInt64(2),
                reader.GetGuid(3),
                (ConversationType)reader.GetByte(4),
                await reader.IsDBNullAsync(5, cancellationToken) ? null : (byte[])reader[5],
                await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetGuid(6),
                await reader.IsDBNullAsync(7, cancellationToken) ? NotifyLevel.None : (NotifyLevel)reader.GetByte(7)));
        }

        return new MessagePage(rows, last, count);
    }

    public async Task<IReadOnlyList<RingingRow>> ReadRingingAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(RingingSql, connection);
        var rows = new List<RingingRow>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new RingingRow(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
                DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)));
        }

        return rows;
    }

    public async Task<IReadOnlyList<ParticipantNow>> ReadParticipantsAsync(IReadOnlyCollection<(Guid CallId, Guid UserId)> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return [];
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(ParticipantsSql, connection);
        command.Parameters.Add("@rows", SqlDbType.NVarChar, -1).Value = Pairs(rows);
        var result = new List<ParticipantNow>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ParticipantNow(
                reader.GetGuid(0),
                reader.GetGuid(1),
                (CallParticipantState)reader.GetByte(2),
                await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetGuid(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                (NotifyLevel)reader.GetByte(6)));
        }

        return result;
    }

    public async Task<IReadOnlyDictionary<(Guid ConversationId, Guid UserId), long>> ReadLastReadAsync(
        IReadOnlyCollection<(Guid ConversationId, Guid UserId)> memberships, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memberships);
        var result = new Dictionary<(Guid, Guid), long>();
        if (memberships.Count == 0)
        {
            return result;
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(LastReadSql, connection);
        command.Parameters.Add("@rows", SqlDbType.NVarChar, -1).Value = Pairs(memberships);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[(reader.GetGuid(0), reader.GetGuid(1))] = reader.GetInt64(2);
        }

        return result;
    }

    private static SqlCommand Command(string sql, SqlConnection connection) => new(sql, connection) { CommandTimeout = CommandTimeoutSeconds };

    private static void AddMilliseconds(SqlCommand command, string name, TimeSpan value) =>
        command.Parameters.Add(name, SqlDbType.Int).Value = (int)Math.Clamp(value.TotalMilliseconds, 0, TimeSpan.FromDays(1).TotalMilliseconds);

    /// <summary><c>[{"c": first, "u": second}, …]</c> for <c>OPENJSON</c>.</summary>
    private static string Pairs(IEnumerable<(Guid First, Guid Second)> pairs)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach ((Guid first, Guid second) in pairs)
            {
                writer.WriteStartObject();
                writer.WriteString("c", first);
                writer.WriteString("u", second);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
