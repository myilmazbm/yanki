using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;

namespace Yanki.Data.Chat;

/// <summary>
/// The member's own reads (plan T4): every user-scoped read is one statement that joins the caller's member row,
/// so membership, the visibility frontier (K7), the counters and the rows come from one RCSI snapshot and "not a
/// member" is indistinguishable from "no such conversation".
/// </summary>
public sealed class SqlConversationReader(SqlConnectionSource connections) : IConversationReader
{
    /// <summary>
    /// The caller's <c>/sync</c> row columns (aliases <c>c</c> conversation, <c>cm</c> member, <c>d</c> dm pair), in
    /// the order <see cref="ReadSyncRow"/> reads them. Shared with the conversation writer.
    /// </summary>
    internal const string SyncColumns =
        "c.id, c.type, c.title, d.user_a, d.user_b, c.last_seq, c.last_rev, cm.last_read_seq, cm.visible_from_seq, " +
        "c.members_rev, cm.role, c.last_message_at";

    /// <summary>The joins behind <see cref="SyncColumns"/>, from <c>conversation_members AS cm</c>.</summary>
    internal const string SyncJoins =
        "JOIN dbo.conversations AS c ON c.id = cm.conversation_id " +
        "LEFT JOIN dbo.dm_pairs AS d ON d.conversation_id = cm.conversation_id AND c.type = 0";

    // Touches no messages row: the member index on user_id (it includes the member columns) and one seek per
    // conversation on its clustered key.
    private const string SyncSql = $"""
        SET NOCOUNT ON;
        SELECT {SyncColumns}
        FROM dbo.conversation_members AS cm
        {SyncJoins}
        WHERE cm.user_id = @user_id;
        """;

    // Newest first (Latest, Before): TOP (limit + 1) tells whether a visible message lies below the page.
    private const string HistoryBackwardSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_seq, s.visible_from_seq, {ChatSql.MessageColumns}
        FROM (SELECT c.last_seq, cm.visible_from_seq
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              WHERE c.id = @conversation_id) AS s
        OUTER APPLY (SELECT TOP (@take) m.*
                     FROM dbo.messages AS m
                     WHERE m.conversation_id = @conversation_id
                       AND m.seq >= s.visible_from_seq
                       AND m.seq < @before
                     ORDER BY m.seq DESC) AS m
        ORDER BY m.seq DESC;
        """;

    // Oldest first (After): TOP (limit + 1) tells whether a message lies above the page.
    private const string HistoryForwardSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_seq, s.visible_from_seq, {ChatSql.MessageColumns}
        FROM (SELECT c.last_seq, cm.visible_from_seq
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              WHERE c.id = @conversation_id) AS s
        OUTER APPLY (SELECT TOP (@take) m.*
                     FROM dbo.messages AS m
                     WHERE m.conversation_id = @conversation_id
                       AND m.seq > @after
                       AND m.seq >= s.visible_from_seq
                     ORDER BY m.seq) AS m
        ORDER BY m.seq;
        """;

    // Changed messages along the filtered (conversation_id, rev) index; visibility by the message's seq.
    private const string ChangesSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_rev, s.visible_from_seq, {ChatSql.MessageColumns}
        FROM (SELECT c.last_rev, cm.visible_from_seq
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              WHERE c.id = @conversation_id) AS s
        OUTER APPLY (SELECT TOP (@take) m.*
                     FROM dbo.messages AS m
                     WHERE m.conversation_id = @conversation_id
                       AND m.rev IS NOT NULL
                       AND m.rev > @since_rev
                       AND m.seq >= s.visible_from_seq
                     ORDER BY m.rev) AS m
        ORDER BY m.rev;
        """;

    private const string MembersSql = """
        SET NOCOUNT ON;
        SELECT c.type, c.members_rev, cm.user_id, cm.role, cm.visible_from_seq, cm.joined_at
        FROM dbo.conversations AS c
        LEFT JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id
        WHERE c.id = @conversation_id;
        """;

    private const string IsMemberSql = """
        SET NOCOUNT ON;
        SELECT CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM dbo.conversation_members
                                              WHERE conversation_id = @conversation_id AND user_id = @user_id)
                                 THEN 1 ELSE 0 END);
        """;

    /// <inheritdoc />
    public Task<IReadOnlyList<SyncConversationRecord>> ReadSyncAsync(Guid userId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            SyncSql,
            command => ChatSql.AddGuid(command, "@user_id", userId),
            async (command, ct) =>
            {
                var rows = new List<SyncConversationRecord>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(ReadSyncRow(reader, userId));
                }

                return (IReadOnlyList<SyncConversationRecord>)rows;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<HistoryPage?> ReadHistoryAsync(Guid conversationId, Guid userId, HistoryQuery query, CancellationToken cancellationToken)
    {
        int limit = Math.Clamp(query.Limit, 1, 100);
        long cursor = Math.Max(query.Cursor, 0);
        bool forward = query.Direction == HistoryDirection.After;

        return ChatSql.RunAsync(
            connections,
            forward ? HistoryForwardSql : HistoryBackwardSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                ChatSql.AddInt32(command, "@take", limit + 1);
                if (forward)
                {
                    ChatSql.AddInt64(command, "@after", cursor);
                }
                else
                {
                    ChatSql.AddInt64(command, "@before", query.Direction == HistoryDirection.Before ? cursor : long.MaxValue);
                }
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                long lastSeq = 0;
                long visibleFrom = 0;
                bool member = false;
                var rows = new List<ChatMessageRecord>(limit + 1);
                while (await reader.ReadAsync(ct))
                {
                    member = true;
                    lastSeq = reader.GetInt64(0);
                    visibleFrom = reader.GetInt64(1);
                    if (ChatSql.ReadMessage(reader, 2) is { } message)
                    {
                        rows.Add(message);
                    }
                }

                if (!member)
                {
                    return null;
                }

                bool hasMore = rows.Count > limit;
                if (hasMore)
                {
                    rows.RemoveAt(rows.Count - 1);
                }

                if (forward)
                {
                    long rangeFrom = Math.Max(cursor + 1, visibleFrom);
                    long rangeTo = hasMore ? rows[^1].Seq : lastSeq;
                    return new HistoryPage(rows, rangeFrom, rangeTo, hasMore);
                }

                // Rows came newest first; the page is seq ascending.
                rows.Reverse();
                long to = query.Direction == HistoryDirection.Before ? Math.Min(cursor - 1, lastSeq) : lastSeq;
                long from = hasMore ? rows[0].Seq : visibleFrom;
                return (HistoryPage?)new HistoryPage(rows, from, to, hasMore);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ChangesPage?> ReadChangesAsync(Guid conversationId, Guid userId, long sinceRev, int limit, CancellationToken cancellationToken)
    {
        int take = Math.Clamp(limit, 1, 100);
        long since = Math.Max(sinceRev, 0);

        return ChatSql.RunAsync(
            connections,
            ChangesSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                ChatSql.AddInt32(command, "@take", take + 1);
                ChatSql.AddInt64(command, "@since_rev", since);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                long lastRev = 0;
                bool member = false;
                var rows = new List<ChatMessageRecord>(take + 1);
                while (await reader.ReadAsync(ct))
                {
                    member = true;
                    lastRev = reader.GetInt64(0);
                    if (ChatSql.ReadMessage(reader, 2) is { } message)
                    {
                        rows.Add(message);
                    }
                }

                if (!member)
                {
                    return null;
                }

                bool hasMore = rows.Count > take;
                if (hasMore)
                {
                    rows.RemoveAt(rows.Count - 1);
                }

                return (ChangesPage?)new ChangesPage(rows, since + 1, hasMore ? rows[^1].Rev : lastRev, hasMore);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ConversationMembersSnapshot?> ReadMembersAsync(Guid conversationId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            MembersSql,
            command => ChatSql.AddGuid(command, "@conversation_id", conversationId),
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                ConversationType type = default;
                long membersRev = 0;
                bool exists = false;
                var members = new List<MemberRecord>();
                while (await reader.ReadAsync(ct))
                {
                    exists = true;
                    type = (ConversationType)reader.GetByte(0);
                    membersRev = reader.GetInt64(1);
                    if (ChatSql.GetGuidOrNull(reader, 2) is { } memberId)
                    {
                        members.Add(new MemberRecord(
                            memberId,
                            (ConversationRole)reader.GetByte(3),
                            reader.GetInt64(4),
                            ChatSql.ReadUtc(reader, 5)));
                    }
                }

                return exists ? new ConversationMembersSnapshot(conversationId, type, membersRev, members) : null;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            IsMemberSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
            },
            static async (command, ct) => await command.ExecuteScalarAsync(ct) is true,
            cancellationToken);

    /// <summary>Reads the <see cref="SyncColumns"/> of the current row as <paramref name="userId"/>'s row.</summary>
    internal static SyncConversationRecord ReadSyncRow(SqlDataReader reader, Guid userId, int offset = 0)
    {
        var type = (ConversationType)reader.GetByte(offset + 1);
        Guid? peer = null;
        if (type == ConversationType.Dm && !reader.IsDBNull(offset + 3))
        {
            Guid a = reader.GetGuid(offset + 3);
            Guid b = reader.GetGuid(offset + 4);
            peer = a == userId ? b : a;
        }

        return new SyncConversationRecord(
            reader.GetGuid(offset),
            type,
            type == ConversationType.Dm || reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2),
            peer,
            reader.GetInt64(offset + 5),
            reader.GetInt64(offset + 6),
            reader.GetInt64(offset + 7),
            reader.GetInt64(offset + 8),
            reader.GetInt64(offset + 9),
            (ConversationRole)reader.GetByte(offset + 10),
            ChatSql.ReadUtcOrNull(reader, offset + 11));
    }
}
