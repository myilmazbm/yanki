using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Data.Modeling;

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
    /// the order <see cref="ReadSyncRow"/> reads them. Shared with the conversation writer. The last mention of everyone
    /// is NULL below the member's visibility bound (K7): the row does not tell which message below it mentioned everyone.
    /// M4 (T16): <c>cm.joined_at</c> is the row's <c>joinedAt</c>. <c>IX_conversation_members_user_id</c> does not include
    /// it, so <c>/sync</c> reads it with one key lookup per member row: on an M3-shaped LocalDB population (15,050 users,
    /// 4.49M memberships, warm cache) that is about +67 % logical reads and +50 % CPU per <c>/sync</c> read; with
    /// <c>joined_at</c> in the index's INCLUDE list the read costs what it did before. Adding it is the lead's decision
    /// (it needs a migration).
    /// </summary>
    internal const string SyncColumns =
        "c.id, c.type, c.title, d.user_a, d.user_b, c.last_seq, c.last_rev, cm.last_read_seq, cm.visible_from_seq, " +
        "c.members_rev, cm.role, c.last_message_at, " +
        "c.team_id, c.visibility, CONVERT(bit, CASE WHEN tm.general_conversation_id = c.id THEN 1 ELSE 0 END), c.topic, " +
        "c.archived, cm.mention_count, " +
        "CASE WHEN c.last_everyone_mention_seq >= cm.visible_from_seq THEN c.last_everyone_mention_seq END, " +
        "cm.muted, cm.notify_level, cm.joined_at";

    /// <summary>
    /// The joins behind <see cref="SyncColumns"/>, from <c>conversation_members AS cm</c>: one clustered seek per member
    /// row on <c>conversations</c>, on <c>dm_pairs</c> only for a DM and on <c>teams</c> only for a channel of a team (it
    /// tells the General channel). The joins are pinned to nested loops with seeks (P20 (fu)): left to the optimizer, a
    /// plan compiled for a caller with thousands of memberships scans <c>conversations</c> and <c>dm_pairs</c> for
    /// everyone, and one compiled while <c>teams</c> is small scans <c>teams</c> once per row. A join hint also fixes the
    /// written join order, which is the one wanted: the member rows drive.
    /// </summary>
    internal const string SyncJoins =
        "INNER LOOP JOIN dbo.conversations AS c WITH (FORCESEEK) ON c.id = cm.conversation_id " +
        "LEFT LOOP JOIN dbo.dm_pairs AS d WITH (FORCESEEK) ON d.conversation_id = cm.conversation_id AND c.type = 0 " +
        "LEFT LOOP JOIN dbo.teams AS tm WITH (FORCESEEK) ON c.team_id IS NOT NULL AND tm.id = c.team_id";

    // Touches no messages row: a seek on the member index on user_id (it includes the member columns, M3's counters and
    // settings too, but not M4's joined_at: one key lookup per member row, see SyncColumns) and the seeks of SyncJoins,
    // so the cost follows the caller's own memberships whoever compiled the plan (docs/data-model.md "Erişim yolları").
    private const string SyncSql = $"""
        SET NOCOUNT ON;
        SELECT {SyncColumns}
        FROM dbo.conversation_members AS cm WITH (FORCESEEK)
        {SyncJoins}
        WHERE cm.user_id = @user_id;
        """;

    // Newest first (Latest, Before): TOP (limit + 1) tells whether a visible message lies below the page.
    private const string HistoryBackwardSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_seq, s.visible_from_seq, {ChatSql.MessageColumns}, mr.emojis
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
        {ChatSql.ThreadJoin}
        {ChatSql.MyReactionsApply}
        ORDER BY m.seq DESC;
        """;

    // Oldest first (After): TOP (limit + 1) tells whether a message lies above the page.
    private const string HistoryForwardSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_seq, s.visible_from_seq, {ChatSql.MessageColumns}, mr.emojis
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
        {ChatSql.ThreadJoin}
        {ChatSql.MyReactionsApply}
        ORDER BY m.seq;
        """;

    // Changed messages along the filtered (conversation_id, rev) index; visibility by the message's seq. The index is
    // pinned like the replay's rev stream (P20 (fu), docs/data-model.md "Erişim yolları"): a compile that picked the
    // clustered key and a sort by rev would walk a large conversation's every message for each call.
    private const string ChangesSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_rev, s.visible_from_seq, {ChatSql.MessageColumns}, mr.emojis
        FROM (SELECT c.last_rev, cm.visible_from_seq
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              WHERE c.id = @conversation_id) AS s
        OUTER APPLY (SELECT TOP (@take) m.*
                     FROM dbo.messages AS m WITH (FORCESEEK ({ChatSql.RevIndex} (conversation_id, rev)))
                     WHERE m.conversation_id = @conversation_id
                       AND m.rev IS NOT NULL
                       AND m.rev > @since_rev
                       AND m.seq >= s.visible_from_seq
                     ORDER BY m.rev) AS m
        {ChatSql.ThreadJoin}
        {ChatSql.MyReactionsApply}
        ORDER BY m.rev;
        """;

    // The thread page (T1): the caller's member row, the root read once by its id (a root of this conversation, whatever
    // its visibility), then in one apply the root row when visible (part 0) and the page of visible replies along the
    // (parent_id, seq) index (part 1). The WHERE answers the 404 of an invisible root without one visible reply in the
    // whole thread.
    private const string ThreadBackwardSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_seq, s.visible_from_seq, m.part, {ChatSql.MessageColumns}, mr.emojis
        FROM (SELECT c.last_seq, cm.visible_from_seq
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              WHERE c.id = @conversation_id) AS s
        CROSS APPLY (SELECT r.*
                     FROM dbo.messages AS r
                     WHERE r.id = @root_id AND r.conversation_id = @conversation_id AND r.parent_id IS NULL) AS rt
        OUTER APPLY (SELECT 0 AS part, rt.*
                     WHERE rt.seq >= s.visible_from_seq
                     UNION ALL
                     SELECT 1, p.*
                     FROM (SELECT TOP (@take) q.*
                           FROM dbo.messages AS q
                           WHERE q.parent_id = @root_id
                             AND q.seq >= s.visible_from_seq
                             AND q.seq < @before
                           ORDER BY q.seq DESC) AS p) AS m
        {ChatSql.ThreadJoin}
        {ChatSql.MyReactionsApply}
        WHERE rt.seq >= s.visible_from_seq
           OR EXISTS (SELECT 1 FROM dbo.messages AS v WHERE v.parent_id = @root_id AND v.seq >= s.visible_from_seq)
        ORDER BY m.part, m.seq DESC;
        """;

    private const string ThreadForwardSql = $"""
        SET NOCOUNT ON;
        SELECT s.last_seq, s.visible_from_seq, m.part, {ChatSql.MessageColumns}, mr.emojis
        FROM (SELECT c.last_seq, cm.visible_from_seq
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              WHERE c.id = @conversation_id) AS s
        CROSS APPLY (SELECT r.*
                     FROM dbo.messages AS r
                     WHERE r.id = @root_id AND r.conversation_id = @conversation_id AND r.parent_id IS NULL) AS rt
        OUTER APPLY (SELECT 0 AS part, rt.*
                     WHERE rt.seq >= s.visible_from_seq
                     UNION ALL
                     SELECT 1, p.*
                     FROM (SELECT TOP (@take) q.*
                           FROM dbo.messages AS q
                           WHERE q.parent_id = @root_id
                             AND q.seq > @after
                             AND q.seq >= s.visible_from_seq
                           ORDER BY q.seq) AS p) AS m
        {ChatSql.ThreadJoin}
        {ChatSql.MyReactionsApply}
        WHERE rt.seq >= s.visible_from_seq
           OR EXISTS (SELECT 1 FROM dbo.messages AS v WHERE v.parent_id = @root_id AND v.seq >= s.visible_from_seq)
        ORDER BY m.part, m.seq;
        """;

    // The reaction detail (T3): membership, visibility and the page in one statement, in reaction order
    // (created_at, then user id) after the cursor; a deleted message has an empty page. The message is found by its id
    // on the unique IX_messages_id (P20 (fu), docs/data-model.md "Erişim yolları"): a plan compiled for a small
    // conversation otherwise seeks the conversation's prefix of the clustered key and filters on the id, and a large
    // conversation then pays a walk of its every message.
    private const string ReactionUsersSql = """
        SET NOCOUNT ON;
        SELECT x.deleted, r.user_id, r.created_at
        FROM (SELECT CONVERT(bit, CASE WHEN m.deleted_at IS NULL THEN 0 ELSE 1 END) AS deleted
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              JOIN dbo.messages AS m WITH (FORCESEEK (IX_messages_id (id))) ON m.conversation_id = c.id AND m.id = @message_id AND m.seq >= cm.visible_from_seq
              WHERE c.id = @conversation_id) AS x
        OUTER APPLY (SELECT TOP (@take) r.user_id, r.created_at
                     FROM dbo.reactions AS r
                     WHERE x.deleted = 0
                       AND r.message_id = @message_id
                       AND r.emoji = @emoji
                       AND (@after_at IS NULL
                            OR r.created_at > @after_at
                            OR (r.created_at = @after_at AND r.user_id > @after_user))
                     ORDER BY r.created_at, r.user_id) AS r
        ORDER BY r.created_at, r.user_id;
        """;

    // The loss-audit rows (T12): the one named aggregation over messages, a range of at most 1,000 seqs on the
    // clustered key; membership, visibility, last_seq and last_rev from the same statement.
    private const string AuditSql = """
        SET NOCOUNT ON;
        SELECT s.last_seq, s.last_rev, m.seq, m.id, m.rev
        FROM (SELECT c.last_seq, c.last_rev, cm.visible_from_seq
              FROM dbo.conversations AS c
              JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user_id
              WHERE c.id = @conversation_id) AS s
        OUTER APPLY (SELECT m.seq, m.id, m.rev
                     FROM dbo.messages AS m
                     WHERE m.conversation_id = @conversation_id
                       AND m.seq >= @from_seq
                       AND m.seq >= s.visible_from_seq
                       AND m.seq <= @to_seq
                       AND m.seq <= s.last_seq) AS m
        ORDER BY m.seq;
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
                PageRows? page = await ReadPageRowsAsync(reader, limit, ct);
                if (page is null)
                {
                    return null;
                }

                (long from, long to) = Range(query, cursor, page);
                return (HistoryPage?)new HistoryPage(page.Rows, from, to, page.HasMore, page.MyReactions);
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
                PageRows? page = await ReadPageRowsAsync(reader, take, ct);
                if (page is null)
                {
                    return null;
                }

                List<ChatMessageRecord> rows = page.Rows;
                return (ChangesPage?)new ChangesPage(rows, since + 1, page.HasMore ? rows[^1].Rev : page.Bound, page.HasMore, page.MyReactions);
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

    /// <inheritdoc />
    public Task<ThreadPage?> ReadThreadAsync(Guid conversationId, Guid userId, Guid rootId, HistoryQuery query, CancellationToken cancellationToken)
    {
        int limit = Math.Clamp(query.Limit, 1, 100);
        long cursor = Math.Max(query.Cursor, 0);
        bool forward = query.Direction == HistoryDirection.After;

        return ChatSql.RunAsync(
            connections,
            forward ? ThreadForwardSql : ThreadBackwardSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                MessageIdStorage.AddParameter(command, "@root_id", rootId);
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
                const int offset = 3;
                const int emojis = offset + ChatSql.MessageColumnCount;
                bool found = false;
                long lastSeq = 0;
                long visibleFrom = 0;
                ChatMessageRecord? root = null;
                string? rootEmojis = null;
                var rows = new List<ChatMessageRecord>(limit + 1);
                var rowEmojis = new List<string?>(limit + 1);
                while (await reader.ReadAsync(ct))
                {
                    found = true;
                    lastSeq = reader.GetInt64(0);
                    visibleFrom = reader.GetInt64(1);
                    if (ChatSql.ReadMessage(reader, offset) is not { } message)
                    {
                        continue;
                    }

                    string? mine = ChatSql.GetStringOrNull(reader, emojis);
                    if (reader.GetInt32(2) == 0)
                    {
                        root = message;
                        rootEmojis = mine;
                    }
                    else
                    {
                        rows.Add(message);
                        rowEmojis.Add(mine);
                    }
                }

                if (!found)
                {
                    return null;
                }

                var page = new PageRows(rows, rowEmojis, limit, lastSeq, visibleFrom);
                (long from, long to) = Range(query, cursor, page);
                Dictionary<Guid, IReadOnlyList<string>> envelope = page.MyReactions;
                if (root is not null)
                {
                    AddMyReactions(envelope, root, rootEmojis);
                }

                return (ThreadPage?)new ThreadPage(root, page.Rows, from, to, page.HasMore, envelope);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ReactionUsersPage?> ReadReactionUsersAsync(
        Guid conversationId,
        Guid userId,
        Guid messageId,
        string emoji,
        ReactionUsersCursor? after,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(emoji);
        int take = Math.Clamp(limit, 1, 200);

        return ChatSql.RunAsync(
            connections,
            ReactionUsersSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                MessageIdStorage.AddParameter(command, "@message_id", messageId);
                command.Parameters.Add("@emoji", SqlDbType.NVarChar, 32).Value = emoji;
                ChatSql.AddInt32(command, "@take", take + 1);
                SqlParameter afterAt = command.Parameters.Add("@after_at", SqlDbType.DateTime2);
                afterAt.Scale = 3;
                afterAt.Value = after.HasValue ? after.Value.CreatedAt : DBNull.Value;
                command.Parameters.Add("@after_user", SqlDbType.UniqueIdentifier).Value =
                    after.HasValue ? after.Value.UserId : DBNull.Value;
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                bool found = false;
                var users = new List<(Guid User, DateTime At)>(take + 1);
                while (await reader.ReadAsync(ct))
                {
                    found = true;
                    if (!ChatSql.IsNull(reader, 1))
                    {
                        users.Add((reader.GetGuid(1), ChatSql.ReadUtc(reader, 2)));
                    }
                }

                if (!found)
                {
                    return null;
                }

                ReactionUsersCursor? next = null;
                if (users.Count > take)
                {
                    users.RemoveAt(users.Count - 1);
                    next = new ReactionUsersCursor(users[^1].At, users[^1].User);
                }

                return (ReactionUsersPage?)new ReactionUsersPage(users.ConvertAll(u => u.User), next);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<AuditRange?> ReadAuditRangeAsync(Guid conversationId, Guid userId, long fromSeq, long toSeq, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            AuditSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                ChatSql.AddInt64(command, "@from_seq", fromSeq);
                ChatSql.AddInt64(command, "@to_seq", toSeq);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                bool found = false;
                long lastSeq = 0;
                long lastRev = 0;
                var rows = new List<AuditRow>();
                while (await reader.ReadAsync(ct))
                {
                    found = true;
                    lastSeq = reader.GetInt64(0);
                    lastRev = reader.GetInt64(1);
                    if (!ChatSql.IsNull(reader, 2))
                    {
                        rows.Add(new AuditRow(reader.GetInt64(2), MessageIdStorage.Read(reader, 3), ChatSql.GetInt64OrZero(reader, 4)));
                    }
                }

                return found ? new AuditRange(fromSeq, Math.Min(toSeq, lastSeq), lastRev, rows) : null;
            },
            cancellationToken);

    /// <summary>Reads the <see cref="SyncColumns"/> of the current row as <paramref name="userId"/>'s row.</summary>
    internal static SyncConversationRecord ReadSyncRow(SqlDataReader reader, Guid userId, int offset = 0)
    {
        var type = (ConversationType)reader.GetByte(offset + 1);
        Guid? teamId = ChatSql.GetGuidOrNull(reader, offset + 12);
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
            ChatSql.ReadUtcOrNull(reader, offset + 11),
            teamId,
            teamId is not null && type == ConversationType.Channel && !reader.IsDBNull(offset + 13)
                ? (ChannelVisibility)reader.GetByte(offset + 13)
                : null,
            teamId is not null && reader.GetBoolean(offset + 14),
            reader.IsDBNull(offset + 15) ? null : reader.GetString(offset + 15),
            reader.GetBoolean(offset + 16),
            reader.GetInt32(offset + 17),
            reader.IsDBNull(offset + 18) ? null : reader.GetInt64(offset + 18),
            reader.GetBoolean(offset + 19),
            (NotifyLevel)reader.GetByte(offset + 20),
            ChatSql.ReadUtc(reader, offset + 21));
    }

    /// <summary>
    /// Reads the rows of a history or change page: column 0 the bound (<c>last_seq</c> or <c>last_rev</c>), column 1
    /// the visibility frontier, the message from column 2 and the caller's emojis after it. Null when the statement
    /// returned no row (not a member, or no such conversation).
    /// </summary>
    private static async Task<PageRows?> ReadPageRowsAsync(SqlDataReader reader, int limit, CancellationToken cancellationToken)
    {
        const int emojis = 2 + ChatSql.MessageColumnCount;
        bool member = false;
        long bound = 0;
        long visibleFrom = 0;
        var rows = new List<ChatMessageRecord>(limit + 1);
        var rowEmojis = new List<string?>(limit + 1);
        while (await reader.ReadAsync(cancellationToken))
        {
            member = true;
            bound = reader.GetInt64(0);
            visibleFrom = reader.GetInt64(1);
            if (ChatSql.ReadMessage(reader, 2) is { } message)
            {
                rows.Add(message);
                rowEmojis.Add(ChatSql.GetStringOrNull(reader, emojis));
            }
        }

        return member ? new PageRows(rows, rowEmojis, limit, bound, visibleFrom) : null;
    }

    /// <summary>
    /// The authoritative range of a history or thread page (<see cref="HistoryPage"/>'s table), counting only the rows
    /// the page selects from; puts a backward page's rows (read newest first) in seq order.
    /// </summary>
    private static (long From, long To) Range(HistoryQuery query, long cursor, PageRows page)
    {
        List<ChatMessageRecord> rows = page.Rows;
        if (query.Direction == HistoryDirection.After)
        {
            return (Math.Max(cursor + 1, page.VisibleFrom), page.HasMore ? rows[^1].Seq : page.Bound);
        }

        rows.Reverse();
        long to = query.Direction == HistoryDirection.Before ? Math.Min(cursor - 1, page.Bound) : page.Bound;
        long from = page.HasMore ? rows[0].Seq : page.VisibleFrom;
        return (from, to);
    }

    private static void AddMyReactions(Dictionary<Guid, IReadOnlyList<string>> envelope, ChatMessageRecord message, string? emojis)
    {
        if (MessageStateCodec.IsIncomplete(message.Reactions))
        {
            envelope[message.Id] = MessageStateCodec.SplitEmojis(emojis);
        }
    }

    /// <summary>The rows of one page after the extra row (the "has more" probe) is dropped, with the envelope.</summary>
    private sealed class PageRows
    {
        public PageRows(List<ChatMessageRecord> rows, List<string?> emojis, int limit, long bound, long visibleFrom)
        {
            HasMore = rows.Count > limit;
            if (HasMore)
            {
                rows.RemoveAt(rows.Count - 1);
                emojis.RemoveAt(emojis.Count - 1);
            }

            Rows = rows;
            Bound = bound;
            VisibleFrom = visibleFrom;
            for (int i = 0; i < rows.Count; i++)
            {
                AddMyReactions(MyReactions, rows[i], emojis[i]);
            }
        }

        public List<ChatMessageRecord> Rows { get; }

        public bool HasMore { get; }

        public long Bound { get; }

        public long VisibleFrom { get; }

        public Dictionary<Guid, IReadOnlyList<string>> MyReactions { get; } = [];
    }
}
