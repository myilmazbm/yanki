using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Identity;
using Yanki.Core.Ids;
using Yanki.Data.Modeling;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Chat;

/// <summary>
/// The message write hot path (plan T4; M3 T1–T4, T9): one parameterized batch, one short transaction, ordered by the
/// conversation row lock.
/// </summary>
/// <remarks>
/// <para>
/// <b>Append.</b> A duplicate lookup on <c>(sender_id, client_msg_id)</c> runs first, outside any transaction
/// (protocol order: duplicate and conflict before membership). Then <c>UPDATE conversations SET @seq = last_seq =
/// last_seq + 1, @members_rev = members_rev</c> takes the conversation row lock (the total order) and reads
/// <c>members_rev</c> in the same statement, into variables; its condition holds the archive check (M3, T6), so an
/// archived conversation takes no lock and spends no seq. The batch creates no table variable: a tempdb object per send
/// made every send latch tempdb's allocation metadata, also while holding the conversation row lock (finding 3 of
/// docs/m2-measurements.md). Inside that lock a single <c>UPDATE conversation_members SET last_read_seq = @seq,
/// mention_count = 0</c> both proves the sender is a member and moves the sender's read cursor (a reply instead reads
/// the member row and moves nothing, T1). It is a separate statement after the lock is granted, so under RCSI it sees
/// every member change committed before the lock (member writes update the conversation row first). No member row, a
/// root that is not one, or a mention of everyone the sender may not make: rollback, no seq spent. A lost insert race
/// (unique violation) rolls back and re-reads the winner.
/// </para>
/// <para>
/// The batch text is chosen per request shape (root or reply, mentioned users, mention of everyone), so a root send
/// without mentions runs exactly the M2 statements (plan §8 item 2): no extra statement and no extra branch.
/// </para>
/// <para>
/// <b>Edit, reaction, delete</b> take the conversation row with <c>UPDLOCK</c> first, run every check as a fresh
/// statement after the lock is granted, and allocate <c>last_rev + 1</c> into a variable in the <c>UPDATE</c> that
/// takes it (the send's form): no table variable, temporary table or <c>OUTPUT … INTO</c> in any of them (plan §3, after
/// T16). A change that changes nothing spends no rev. The <c>message_changes</c> row of an edit or delete (T9) is
/// written in the same transaction.
/// </para>
/// <para>
/// <b>Lock order</b> is <c>conversations</c> → <c>conversation_members</c> for every writer that touches both
/// (append, edit, reaction, delete, member writes); the read cursor write takes only the member row. No message batch
/// locks <c>teams</c>: a team owner's role is read without a lock under the conversation lock (P3).
/// </para>
/// <para>
/// <c>SET XACT_ABORT ON</c> makes a client timeout or cancellation (an attention, which TRY/CATCH cannot catch)
/// roll the transaction back on the server, so the row lock is never left behind on a pooled connection.
/// </para>
/// </remarks>
public sealed class SqlChatMessageWriter(
    SqlConnectionSource connections,
    UuidV7 ids,
    TimeProvider timeProvider,
    ILogger<SqlChatMessageWriter>? logger = null) : IChatMessageWriter
{
    private readonly AppendDiagnostics _diagnostics = new(logger, timeProvider);

    /// <summary>Length of <c>messages.body</c> (<c>nvarchar(4000)</c>, K10).</summary>
    private const int MaxBodyLength = 4000;

    /// <summary><c>audit_logs.action</c> of a moderator delete (docs/data-model.md, the audit table).</summary>
    private const string ModeratorDeleteAction = "message.moderator_delete";

    // Status codes of the append batch (AppendStatus values).
    private const byte StatusAppended = 0;
    private const byte StatusDuplicate = 1;
    private const byte StatusConflict = 2;
    private const byte StatusNotMember = 3;
    private const byte StatusWouldAppend = 4;
    private const byte StatusRootNotFound = 5;
    private const byte StatusEveryoneNotAllowed = 6;
    private const byte StatusArchived = 7;
    private const byte StatusAttachmentRejected = 8;

    // The numbers 0..19: the positions of the user ids in a stored mention list (docs/data-model.md "Mention listesi").
    private const string MentionPositions =
        "(VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12), (13), (14), (15), (16), (17), (18), (19))";

    // The result of an append or classification, always one row: status, seq, members_rev, sender_is_member, then
    // the stored message (duplicate only). @existing_* come from the duplicate lookup.
    private static readonly string ResultSql = BuildResultSql(attachments: false);

    // M4: the same, with the attachments the bind read (@attachments) after the message columns of the status row.
    private static readonly string AttachmentResultSql = BuildResultSql(attachments: true);

    private static string BuildResultSql(bool attachments) => $"""
        IF @status IS NOT NULL
        BEGIN
            SELECT @status, @seq, @members_rev, CONVERT(bit, CASE WHEN @status = 0 THEN 1 ELSE 0 END),
                   {ChatSql.NullMessageColumns}{(attachments ? ", @attachments" : string.Empty)};
        END
        ELSE IF @existing_conversation <> @conversation_id
        BEGIN
            SELECT CONVERT(tinyint, 2), NULL, NULL, CONVERT(bit, 0), {ChatSql.NullMessageColumns};
        END
        ELSE
        BEGIN
            SELECT CONVERT(tinyint, 1), m.seq, c.members_rev,
                   CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM dbo.conversation_members AS cm
                                                  WHERE cm.conversation_id = @conversation_id AND cm.user_id = @sender_id)
                                     THEN 1 ELSE 0 END),
                   {ChatSql.MessageColumns}
            FROM dbo.messages AS m
            JOIN dbo.conversations AS c ON c.id = m.conversation_id
            {ChatSql.ThreadJoin}
            WHERE m.conversation_id = @conversation_id AND m.seq = @existing_seq;
        END;
        """;

    private const string DuplicateLookupSql = """
        SELECT @existing_conversation = m.conversation_id, @existing_seq = m.seq
        FROM dbo.messages AS m
        WHERE m.sender_id = @sender_id AND m.client_msg_id = @client_msg_id;
        """;

    private static readonly string ClassifySql = $"""
        SET NOCOUNT ON;

        DECLARE @status tinyint, @seq bigint, @members_rev bigint;
        DECLARE @existing_conversation uniqueidentifier, @existing_seq bigint;

        {DuplicateLookupSql}

        IF @existing_seq IS NULL
        BEGIN
            SET @status = CASE WHEN EXISTS (SELECT 1 FROM dbo.conversation_members AS cm
                                            WHERE cm.conversation_id = @conversation_id AND cm.user_id = @sender_id)
                               THEN 4 ELSE 3 END;
        END;

        {ResultSql}
        """;

    // Every append shape: index (attachments ? 8 : 0) | (reply ? 4 : 0) | (users ? 2 : 0) | (everyone ? 1 : 0). Shape 0,
    // the root send without mentions, is the M2 statements plus the archive check in the condition of the UPDATE that
    // allocates the seq and the sender's mention counter in the statement that moves their cursor (T4, T6). The shapes
    // without attachments (0 to 7) run M3's statements (M4: "attachmentIds taşımayan gönderim M3'e göre hiçbir ek ifade
    // çalıştırmaz"); only a duplicate's read-back carries the guarded attachment column every message read has.
    private static readonly string[] AppendSqlByShape = BuildAppendShapes();

    // M4 (T10): the attachment units of a file message's n attachments (MessageStateSize.AttachmentUnits, the one
    // formula), as a T-SQL expression of @attachment_count; 0 for none.
    private static readonly string AttachmentUnitsSql = BuildAttachmentUnitsSql();

    // M4: the number of a message's attachments, for the fit checks of an edit and a reaction (a file message only): one
    // range on the index the reads use. A bound attachment never changes its binding, so no lock is needed.
    private const string AttachmentCountSql = $"""
        SELECT @attachment_count = COUNT(*)
        FROM dbo.attachments AS a WITH (FORCESEEK ({ChatSql.AttachmentIndex} (message_id)))
        WHERE a.message_id IS NOT NULL AND a.message_id = @message_id;
        """;

    // Edit (T2), in the protocol's order after the per-conversation budget. Statuses are MessageWriteStatus values.
    private static readonly string EditSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @status tinyint, @members_rev bigint, @rev bigint, @visible_from bigint, @role tinyint;
        DECLARE @type tinyint, @archived bit, @member_count int, @team_id uniqueidentifier, @required tinyint;
        DECLARE @seq bigint, @sender uniqueidentifier, @deleted_at datetime2(3), @created_at datetime2(3);
        DECLARE @same bit, @metadata_units int, @kind tinyint, @attachment_count int = 0;

        BEGIN TRANSACTION;

        SELECT @members_rev = c.members_rev, @type = c.type, @archived = c.archived,
               @member_count = c.member_count, @team_id = c.team_id
        FROM dbo.conversations AS c WITH (UPDLOCK, ROWLOCK)
        WHERE c.id = @conversation_id;

        IF @members_rev IS NOT NULL
        BEGIN
            SELECT @visible_from = cm.visible_from_seq, @role = cm.role
            FROM dbo.conversation_members AS cm
            WHERE cm.conversation_id = @conversation_id AND cm.user_id = @actor_id;
        END;

        IF @visible_from IS NULL
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            -- "No change": the body equal unit for unit (binary, with its length: a string comparison ignores trailing
            -- spaces) and the mention list equal as a set (same flag, same length, every new id stored).
            SELECT @seq = m.seq, @sender = m.sender_id, @deleted_at = m.deleted_at, @created_at = m.created_at,
                   @metadata_units = ISNULL(DATALENGTH(m.metadata), 0) / 2, @kind = m.kind,
                   @same = CASE
                       WHEN DATALENGTH(m.body) = DATALENGTH(@body)
                            AND CONVERT(varbinary(8000), m.body) = CONVERT(varbinary(8000), @body)
                            AND ((m.mentions IS NULL AND @mentions IS NULL)
                                 OR (DATALENGTH(m.mentions) = DATALENGTH(@mentions)
                                     AND SUBSTRING(m.mentions, 1, 1) = SUBSTRING(@mentions, 1, 1)
                                     AND NOT EXISTS (
                                         SELECT 1 FROM {MentionPositions} AS n (i)
                                         WHERE 1 + 16 * n.i < DATALENGTH(@mentions)
                                           AND NOT EXISTS (
                                               SELECT 1 FROM {MentionPositions} AS o (j)
                                               WHERE 1 + 16 * o.j < DATALENGTH(m.mentions)
                                                 AND SUBSTRING(m.mentions, 2 + 16 * o.j, 16) = SUBSTRING(@mentions, 2 + 16 * n.i, 16)))))
                       THEN 1 ELSE 0 END
            FROM dbo.messages AS m
            WHERE m.id = @message_id AND m.conversation_id = @conversation_id;

            -- M4 step 5b: an empty body only for a file message (its caption), right after the message step.
            -- M5 (T10): a call card is never edited (EditMessage -> FORBIDDEN, the sender's code), whoever asks.
            SET @status = CASE
                WHEN @seq IS NULL OR @seq < @visible_from OR @deleted_at IS NOT NULL THEN 2
                WHEN @kind = 3 THEN 3
                WHEN DATALENGTH(@body) = 0 AND @kind <> 2 THEN 10
                WHEN @sender <> @actor_id THEN 3
                WHEN @same = 1 THEN 4
                WHEN @archived = 1 THEN 5
                WHEN @edit_window > 0 AND @now > DATEADD(second, @edit_window, @created_at) THEN 6
                END;

            IF @status IS NULL AND @everyone = 1
            BEGIN
                {EveryoneCheckSql(statusCode: 7, actor: "@actor_id", writeCount: true)}
            END;

            -- M4: a file message's attachments count in the fit (MessageStateSize.AttachmentUnits).
            IF @status IS NULL AND @kind = 2
            BEGIN
                {AttachmentCountSql}
            END;

            IF @status IS NULL AND DATALENGTH(@body) / 2 + @metadata_units + {AttachmentUnitsSql} > @max_units
            BEGIN
                SET @status = 9;
            END;

            IF @status IS NULL
            BEGIN
                UPDATE dbo.conversations
                   SET @rev = last_rev = last_rev + 1,
                       updated_at = @now
                 WHERE id = @conversation_id;

                UPDATE dbo.messages
                   SET rev = @rev, body = @body, mentions = @mentions, edited_at = @now
                 WHERE conversation_id = @conversation_id AND seq = @seq;

                INSERT INTO dbo.message_changes (conversation_id, seq, message_id, rev, kind, changed_at)
                VALUES (@conversation_id, @seq, @message_id, @rev, 0, SYSUTCDATETIME());

                SET @status = 0;
            END;
        END;

        -- The result is read before COMMIT, under the lock this batch holds: after it, a concurrent edit or reaction
        -- could commit first and the row read would carry that writer's rev instead of @rev.
        {WriteResultSql}

        COMMIT TRANSACTION;
        """;

    // Reaction (T3, P7), in the protocol's order after the per-conversation budget. The summary is recomputed from the
    // stored summary and the change alone (never by counting reactions): entries in first-reaction order, ids in the
    // order they were added, at most 5 ids per entry and 20 over the summary, an entry leaves at count 0, an empty
    // summary is NULL. Strings are built unescaped (only STRING_ESCAPE's JSON escapes on the emoji, which a standard
    // emoji never needs); the nvarchar text reaches the UTF-8 column through SQL Server's own conversion.
    private static readonly string ReactSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @status tinyint, @members_rev bigint, @rev bigint, @visible_from bigint, @archived bit;
        DECLARE @seq bigint, @deleted_at datetime2(3), @text_units int, @summary nvarchar(4000), @has bit;
        DECLARE @kind tinyint, @attachment_count int = 0;
        DECLARE @idx int, @entry nvarchar(4000), @count int, @entry_ids int, @ids int, @listed nvarchar(4000);
        DECLARE @new_entry nvarchar(4000), @new_summary nvarchar(4000);

        BEGIN TRANSACTION;

        SELECT @members_rev = c.members_rev, @archived = c.archived
        FROM dbo.conversations AS c WITH (UPDLOCK, ROWLOCK)
        WHERE c.id = @conversation_id;

        IF @members_rev IS NOT NULL
        BEGIN
            SELECT @visible_from = cm.visible_from_seq
            FROM dbo.conversation_members AS cm
            WHERE cm.conversation_id = @conversation_id AND cm.user_id = @actor_id;
        END;

        IF @visible_from IS NULL
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            SELECT @seq = m.seq, @deleted_at = m.deleted_at, @summary = m.reaction_summary, @kind = m.kind,
                   @text_units = (ISNULL(DATALENGTH(m.body), 0) + ISNULL(DATALENGTH(m.metadata), 0)) / 2
            FROM dbo.messages AS m
            WHERE m.id = @message_id AND m.conversation_id = @conversation_id;

            -- M4: a file message's attachments count in the fit (MessageStateSize.AttachmentUnits).
            IF @kind = 2 AND @deleted_at IS NULL
            BEGIN
                {AttachmentCountSql}
                SET @text_units = @text_units + {AttachmentUnitsSql};
            END;

            IF @seq IS NULL OR @seq < @visible_from OR @deleted_at IS NOT NULL
            BEGIN
                SET @status = 2;
            END
            ELSE
            BEGIN
                SET @has = CASE WHEN EXISTS (SELECT 1 FROM dbo.reactions AS r
                                             WHERE r.message_id = @message_id AND r.user_id = @actor_id AND r.emoji = @emoji)
                                THEN 1 ELSE 0 END;

                SELECT @idx = CONVERT(int, e.[key]), @entry = e.value
                FROM OPENJSON(@summary) AS e
                WHERE JSON_VALUE(e.value, '$[0]') = @emoji COLLATE Latin1_General_100_BIN2;

                IF @has = @add
                BEGIN
                    SET @status = 4;
                END
                ELSE IF @archived = 1
                BEGIN
                    SET @status = 5;
                END
                ELSE IF @add = 1 AND @idx IS NULL AND (SELECT COUNT(*) FROM OPENJSON(@summary)) >= @max_reactions
                BEGIN
                    SET @status = 8;
                END
                ELSE IF @text_units > @max_units
                BEGIN
                    SET @status = 9;
                END
                ELSE
                BEGIN
                    SELECT @ids = ISNULL(SUM(k.n), 0)
                    FROM OPENJSON(@summary) AS e
                    CROSS APPLY (SELECT COUNT(*) - 2 AS n FROM OPENJSON(e.value)) AS k;

                    IF @idx IS NULL AND @add = 0
                    BEGIN
                        -- A removal always finds its entry while the summary agrees with reactions; should it not,
                        -- the summary is left as it is rather than invented.
                        SET @new_summary = @summary;
                    END
                    ELSE IF @idx IS NULL
                    BEGIN
                        -- A new emoji.
                        SET @new_entry = N'["' + STRING_ESCAPE(@emoji, 'json') + N'",1'
                                       + CASE WHEN @ids < 20 THEN N',"' + @actor_text + N'"' ELSE N'' END + N']';
                        SET @new_summary = CASE WHEN @summary IS NULL THEN N'[' + @new_entry + N']'
                                                ELSE SUBSTRING(@summary, 1, LEN(@summary) - 1) + N',' + @new_entry + N']' END;
                    END
                    ELSE
                    BEGIN
                        SELECT @count = CONVERT(int, JSON_VALUE(@entry, '$[1]'));
                        SELECT @entry_ids = COUNT(*) - 2 FROM OPENJSON(@entry);
                        SELECT @listed = STRING_AGG(CONVERT(nvarchar(max), N',"' + v.value + N'"'), N'')
                                         WITHIN GROUP (ORDER BY CONVERT(int, v.[key]))
                        FROM OPENJSON(@entry) AS v
                        WHERE CONVERT(int, v.[key]) >= 2 AND (@add = 1 OR v.value <> @actor_text);

                        IF @add = 1
                        BEGIN
                            SET @new_entry = N'["' + STRING_ESCAPE(@emoji, 'json') + N'",' + CONVERT(nvarchar(11), @count + 1)
                                           + ISNULL(@listed, N'')
                                           + CASE WHEN @entry_ids < 5 AND @ids < 20 THEN N',"' + @actor_text + N'"' ELSE N'' END
                                           + N']';
                        END
                        ELSE IF @count > 1
                        BEGIN
                            SET @new_entry = N'["' + STRING_ESCAPE(@emoji, 'json') + N'",' + CONVERT(nvarchar(11), @count - 1)
                                           + ISNULL(@listed, N'') + N']';
                        END;

                        -- NULL @new_entry drops the entry; no entry left makes the summary NULL.
                        SELECT @new_summary = N'[' + STRING_AGG(CONVERT(nvarchar(max), CASE WHEN CONVERT(int, e.[key]) = @idx THEN @new_entry ELSE e.value END), N',')
                                                     WITHIN GROUP (ORDER BY CONVERT(int, e.[key])) + N']'
                        FROM OPENJSON(@summary) AS e
                        WHERE CONVERT(int, e.[key]) <> @idx OR @new_entry IS NOT NULL;
                    END;

                    UPDATE dbo.conversations
                       SET @rev = last_rev = last_rev + 1,
                           updated_at = @now
                     WHERE id = @conversation_id;

                    IF @add = 1
                    BEGIN
                        INSERT INTO dbo.reactions (message_id, user_id, emoji, created_at)
                        VALUES (@message_id, @actor_id, @emoji, @now);
                    END
                    ELSE
                    BEGIN
                        DELETE FROM dbo.reactions
                        WHERE message_id = @message_id AND user_id = @actor_id AND emoji = @emoji;
                    END;

                    UPDATE dbo.messages
                       SET rev = @rev, reaction_summary = @new_summary
                     WHERE conversation_id = @conversation_id AND seq = @seq;

                    SET @status = 0;
                END;
            END;
        END;

        -- Read before COMMIT, under the lock (as the edit): the state and rev this batch wrote, not a later writer's.
        SELECT @status, @members_rev,
               (SELECT STRING_AGG(r.emoji, NCHAR(10)) FROM dbo.reactions AS r
                WHERE @status IN (0, 4) AND r.message_id = @message_id AND r.user_id = @actor_id),
               {ChatSql.MessageColumns}
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN dbo.messages AS m
          ON @status IN (0, 4) AND m.conversation_id = @conversation_id AND m.seq = @seq
        {ChatSql.ThreadJoin};

        COMMIT TRANSACTION;
        """;

    // Delete (K5; M3 "Silme (M3)"), in the protocol's order after the per-conversation budget. Statuses are DeleteStatus
    // values. The org admin's removal (@by_org_admin) skips membership, visibility, role and the archive (P20 l): it is a
    // moderator delete. The audit row carries the client address when the request has one (P20 d).
    private const string DeleteSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @status tinyint, @members_rev bigint, @rev bigint, @visible_from bigint, @role tinyint;
        DECLARE @type tinyint, @archived bit, @team_id uniqueidentifier, @required tinyint, @moderator bit;
        DECLARE @seq bigint, @sender uniqueidentifier, @deleted_at datetime2(3), @kind tinyint;

        BEGIN TRANSACTION;

        SELECT @members_rev = c.members_rev, @type = c.type, @archived = c.archived, @team_id = c.team_id
        FROM dbo.conversations AS c WITH (UPDLOCK, ROWLOCK)
        WHERE c.id = @conversation_id;

        IF @members_rev IS NOT NULL AND @by_org_admin = 0
        BEGIN
            SELECT @visible_from = cm.visible_from_seq, @role = cm.role
            FROM dbo.conversation_members AS cm
            WHERE cm.conversation_id = @conversation_id AND cm.user_id = @actor_id;
        END
        ELSE IF @members_rev IS NOT NULL
        BEGIN
            SET @visible_from = 1;
        END;

        IF @visible_from IS NULL
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            SELECT @seq = m.seq, @sender = m.sender_id, @deleted_at = m.deleted_at, @kind = m.kind
            FROM dbo.messages AS m
            WHERE m.id = @message_id AND m.conversation_id = @conversation_id;

            -- The effective role (a channel's team owner is owner; read without locking teams, P3) against the
            -- moderator requirement of this conversation type (null: nobody).
            IF @by_org_admin = 1
            BEGIN
                SET @moderator = 1;
            END
            ELSE
            BEGIN
                SET @required = CASE @type WHEN 0 THEN @required_dm WHEN 1 THEN @required_group WHEN 2 THEN @required_channel END;
                IF @required IS NOT NULL AND @role < @required AND @type = 2 AND @team_id IS NOT NULL
                   AND EXISTS (SELECT 1 FROM dbo.team_members AS tm
                               WHERE tm.team_id = @team_id AND tm.user_id = @actor_id AND tm.role = 1)
                BEGIN
                    SET @role = 2;
                END;

                SET @moderator = CASE WHEN @required IS NOT NULL AND @role >= @required THEN 1 ELSE 0 END;
            END;

            SET @status = CASE
                WHEN @seq IS NULL OR @seq < @visible_from THEN 2
                WHEN @sender <> @actor_id AND @moderator = 0 THEN 3
                WHEN @sender = @actor_id AND @allow_own = 0 AND @moderator = 0 THEN 6
                WHEN @deleted_at IS NOT NULL THEN 4
                -- P20 (l): the archive refuses every delete but the org admin's removal (compliance).
                WHEN @archived = 1 AND @by_org_admin = 0 THEN 5
                END;
        END;

        IF @status IS NULL
        BEGIN
            UPDATE dbo.conversations
               SET @rev = last_rev = last_rev + 1,
                   updated_at = @now
             WHERE id = @conversation_id;

            UPDATE dbo.messages
               SET rev = @rev, body = NULL, metadata = NULL, mentions = NULL, reaction_summary = NULL, edited_at = NULL,
                   deleted_at = @now, deleted_by = @actor_id
             WHERE conversation_id = @conversation_id AND seq = @seq;

            -- The summary is empty now; the rows go with it, so the summary and the reactions table agree.
            DELETE FROM dbo.reactions WHERE message_id = @message_id;

            -- M4 (T10): a deleted message carries no attachment; its files are condemned for the sweeper (the binding
            -- stays, so no other message can bind them). Under the conversation lock, after the message (lock order
            -- conversations, then attachments).
            IF @kind = 2
            BEGIN
                UPDATE a
                   SET deleted_at = @now
                  FROM dbo.attachments AS a WITH (FORCESEEK ({ChatSql.AttachmentIndex} (message_id)))
                 WHERE a.message_id IS NOT NULL AND a.message_id = @message_id AND a.deleted_at IS NULL;
            END;

            INSERT INTO dbo.message_changes (conversation_id, seq, message_id, rev, kind, changed_at)
            VALUES (@conversation_id, @seq, @message_id, @rev, 1, SYSUTCDATETIME());

            IF @sender <> @actor_id OR @by_org_admin = 1
            BEGIN
                INSERT INTO dbo.audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
                SELECT @audit_id, @now, @actor_id, u.display_name, @audit_action, N'message', @message_text, @audit_ip, @audit_data
                FROM (SELECT 1 AS one) AS x
                LEFT JOIN dbo.users AS u ON u.id = @actor_id;
            END;

            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        -- After COMMIT is safe here: nothing changes a deleted message, so no later writer can move its row.
        {WriteResultSql}
        """;

    // The result of an edit or a delete: status, members_rev, the message (written, no change, already deleted).
    private const string WriteResultSql = $"""
        SELECT @status, @members_rev, {ChatSql.MessageColumns}
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN dbo.messages AS m
          ON @status IN (0, 4) AND m.conversation_id = @conversation_id AND m.seq = @seq
        {ChatSql.ThreadJoin};
        """;

    /// <inheritdoc />
    public Task<AppendResult> AppendAsync(ChatAppendRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The column is nvarchar(4000) and SqlClient would truncate a longer parameter silently; the caller
        // validates against ChatOptions.MaxBodyLength (at most 4,000), so a longer body here is a bug.
        if (request.Body.Length > MaxBodyLength)
        {
            throw new ArgumentException($"The body exceeds {MaxBodyLength} UTF-16 units.", nameof(request));
        }

        byte[]? mentions = MessageStateCodec.EncodeMentions(request.Mentions);
        bool reply = request.ParentId.HasValue;
        bool users = mentions is { Length: > 1 };
        bool everyone = request.Mentions is { Everyone: true };
        if (everyone && request.Everyone is null)
        {
            throw new ArgumentException("A mention of everyone needs the rule (ChatAppendRequest.Everyone).", nameof(request));
        }

        // M4 (T10): the caller validated the list (1 to 10 distinct non-zero ids); an empty list is none.
        byte[]? attachmentIds = request.AttachmentIds is { Count: > 0 } listed ? MessageStateCodec.EncodeAttachmentIds(listed) : null;
        if (attachmentIds is { Length: > 16 * FileContract.MaxAttachmentsPerMessage })
        {
            throw new ArgumentException("A message binds at most 10 attachments.", nameof(request));
        }

        Guid id = ids.Next();
        DateTime createdAt = SqlTime.UtcNow(timeProvider);

        // The stage timing (finding 3) rides on ChatSql's own stamps; the body stays the plain result read.
        return ChatSql.RunAsync(
            connections,
            AppendSqlByShape[(attachmentIds is not null ? 8 : 0) | (reply ? 4 : 0) | (users ? 2 : 0) | (everyone ? 1 : 0)],
            command =>
            {
                AddKeyParameters(command, request);
                MessageIdStorage.AddParameter(command, "@id", id);
                command.Parameters.Add("@body", SqlDbType.NVarChar, MaxBodyLength).Value = request.Body;
                command.Parameters.Add("@metadata", SqlDbType.NVarChar, -1).Value = (object?)request.Metadata ?? DBNull.Value;
                SqlTime.AddTimestamp(command, "@created_at", createdAt);
                if (reply)
                {
                    MessageIdStorage.AddParameter(command, "@parent_id", request.ParentId);
                }

                if (mentions is not null)
                {
                    AddMentions(command, mentions);
                }

                if (everyone)
                {
                    AddEveryoneRule(command, request.Everyone!);
                }

                if (attachmentIds is not null)
                {
                    command.Parameters.Add("@attachment_ids", SqlDbType.VarBinary, 16 * FileContract.MaxAttachmentsPerMessage).Value = attachmentIds;

                    // Completed more than UnboundUploadLifetime ago: expired (T8), refused by the bind.
                    SqlTime.AddTimestamp(command, "@unbound_after", createdAt - FileContract.UnboundUploadLifetime);
                }
            },
            (command, ct) => ReadResultAsync(command, request, id, createdAt, ct),
            _diagnostics,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<AppendResult> ClassifyAppendAsync(ChatAppendRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return ChatSql.RunAsync(
            connections,
            ClassifySql,
            command => AddKeyParameters(command, request),
            (command, ct) => ReadResultAsync(command, request, Guid.Empty, default, ct),
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The M2 delete is the M3 delete with the M2 rule: only the sender deletes, always allowed.</remarks>
    public Task<DeleteResult> DeleteAsync(Guid conversationId, Guid messageId, Guid actorId, CancellationToken cancellationToken) =>
        DeleteAsync(
            new MessageDeleteRequest(conversationId, messageId, actorId, AllowOwn: true, ConversationRoleRequirement.Nobody),
            cancellationToken);

    /// <inheritdoc />
    public Task<DeleteResult> DeleteAsync(MessageDeleteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            DeleteSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", request.ConversationId);
                ChatSql.AddGuid(command, "@actor_id", request.ActorId);
                MessageIdStorage.AddParameter(command, "@message_id", request.MessageId);
                SqlTime.AddTimestamp(command, "@now", now);
                command.Parameters.Add("@allow_own", SqlDbType.Bit).Value = request.AllowOwn;
                command.Parameters.Add("@by_org_admin", SqlDbType.Bit).Value = request.ByOrgAdmin;
                AddRequirement(command, request.Moderator);
                ChatSql.AddGuid(command, "@audit_id", SequentialGuid.Next());
                command.Parameters.Add("@audit_action", SqlDbType.NVarChar, 64).Value = ModeratorDeleteAction;
                command.Parameters.Add("@message_text", SqlDbType.NVarChar, 128).Value = request.MessageId.ToString("D");
                command.Parameters.Add("@audit_data", SqlDbType.NVarChar, -1).Value =
                    $"{{\"conversationId\":\"{request.ConversationId:D}\"}}";
                command.Parameters.Add("@audit_ip", SqlDbType.NVarChar, ModerationActor.MaxIpAddressLength).Value =
                    request.ActorAddress is { Length: > 0 and <= ModerationActor.MaxIpAddressLength } address ? address : DBNull.Value;
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The message delete batch returned no row.");
                }

                var status = (DeleteStatus)reader.GetByte(0);
                return status switch
                {
                    DeleteStatus.Deleted => new DeleteResult(status, ChatSql.ReadMessage(reader, 2), reader.GetInt64(1)),
                    DeleteStatus.AlreadyDeleted => new DeleteResult(status, ChatSql.ReadMessage(reader, 2), 0),
                    _ => new DeleteResult(status, null, 0),
                };
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<MessageWriteResult> EditAsync(MessageEditRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Body.Length > MaxBodyLength)
        {
            throw new ArgumentException($"The body exceeds {MaxBodyLength} UTF-16 units.", nameof(request));
        }

        byte[]? mentions = MessageStateCodec.EncodeMentions(request.Mentions);

        return ChatSql.RunAsync(
            connections,
            EditSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", request.ConversationId);
                ChatSql.AddGuid(command, "@actor_id", request.EditorId);
                MessageIdStorage.AddParameter(command, "@message_id", request.MessageId);
                command.Parameters.Add("@body", SqlDbType.NVarChar, MaxBodyLength).Value = request.Body;
                AddMentions(command, mentions);
                SqlTime.AddTimestamp(command, "@now", ToMilliseconds(request.Now));
                ChatSql.AddInt32(command, "@edit_window", Math.Max(request.EditWindowSeconds, 0));
                command.Parameters.Add("@everyone", SqlDbType.Bit).Value = request.Mentions is { Everyone: true };
                AddEveryoneRule(command, request.Everyone);
                ChatSql.AddInt32(command, "@max_units", Math.Max(request.MaxTextUnits, 0));
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The message edit batch returned no row.");
                }

                var status = (MessageWriteStatus)reader.GetByte(0);
                return status switch
                {
                    MessageWriteStatus.Written => new MessageWriteResult(status, ChatSql.ReadMessage(reader, 2), reader.GetInt64(1)),
                    MessageWriteStatus.NoChange => new MessageWriteResult(status, ChatSql.ReadMessage(reader, 2), 0),
                    _ => new MessageWriteResult(status, null, 0),
                };
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<MessageWriteResult> ReactAsync(ReactionWriteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.Emoji);

        return ChatSql.RunAsync(
            connections,
            ReactSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", request.ConversationId);
                ChatSql.AddGuid(command, "@actor_id", request.UserId);
                command.Parameters.Add("@actor_text", SqlDbType.NVarChar, 36).Value = request.UserId.ToString("D");
                MessageIdStorage.AddParameter(command, "@message_id", request.MessageId);
                command.Parameters.Add("@emoji", SqlDbType.NVarChar, 32).Value = request.Emoji;
                command.Parameters.Add("@add", SqlDbType.Bit).Value = request.Add;
                ChatSql.AddInt32(command, "@max_reactions", Math.Clamp(request.MaxReactionsPerMessage, 0, 20));
                ChatSql.AddInt32(command, "@max_units", Math.Max(request.MaxTextUnits, 0));
                SqlTime.AddTimestamp(command, "@now", ToMilliseconds(request.Now));
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The reaction batch returned no row.");
                }

                var status = (MessageWriteStatus)reader.GetByte(0);
                if (status is not (MessageWriteStatus.Written or MessageWriteStatus.NoChange))
                {
                    return new MessageWriteResult(status, null, 0);
                }

                IReadOnlyList<string> own = MessageStateCodec.SplitEmojis(ChatSql.GetStringOrNull(reader, 2));
                return new MessageWriteResult(
                    status,
                    ChatSql.ReadMessage(reader, 3),
                    status == MessageWriteStatus.Written ? reader.GetInt64(1) : 0,
                    own);
            },
            cancellationToken);
    }

    /// <summary>
    /// The mention-of-everyone check (T4, K6, P9) under the conversation lock: the effective role first (a channel's
    /// team owner is owner, read without locking teams, P3); only when it does not suffice is the member count needed,
    /// counted once and stored when still NULL (<paramref name="writeCount"/>). Expects @type, @role, @team_id,
    /// @member_count, the actor and the rule's parameters; sets @status to <paramref name="statusCode"/> when refused.
    /// </summary>
    private static string EveryoneCheckSql(int statusCode, string actor, bool writeCount) => $"""
        SET @required = CASE @type WHEN 0 THEN @required_dm WHEN 1 THEN @required_group WHEN 2 THEN @required_channel END;
                IF @type = 2 AND @role < 2 AND @team_id IS NOT NULL
                   AND EXISTS (SELECT 1 FROM dbo.team_members AS tm
                               WHERE tm.team_id = @team_id AND tm.user_id = {actor} AND tm.role = 1)
                BEGIN
                    SET @role = 2;
                END;

                IF @required IS NULL OR @role < @required
                BEGIN
                    IF @member_count IS NULL
                    BEGIN
                        SELECT @member_count = COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @conversation_id;
                        {(writeCount ? "UPDATE dbo.conversations SET member_count = @member_count WHERE id = @conversation_id;" : string.Empty)}
                    END;

                    IF @member_count > @max_members_for_anyone
                    BEGIN
                        SET @status = {statusCode};
                    END;
                END;
        """;

    private static string[] BuildAppendShapes()
    {
        var shapes = new string[16];
        for (int shape = 0; shape < 16; shape++)
        {
            shapes[shape] = BuildAppendSql(
                attachments: (shape & 8) != 0,
                reply: (shape & 4) != 0,
                users: (shape & 2) != 0,
                everyone: (shape & 1) != 0);
        }

        return shapes;
    }

    /// <summary>M4: <see cref="MessageStateSize.AttachmentUnits"/> of <c>@attachment_count</c> (0 to 10), as T-SQL.</summary>
    private static string BuildAttachmentUnitsSql()
    {
        var sql = new StringBuilder("(CASE @attachment_count");
        for (int count = 1; count <= FileContract.MaxAttachmentsPerMessage; count++)
        {
            sql.Append(CultureInfo.InvariantCulture, $" WHEN {count} THEN {MessageStateSize.AttachmentUnits(count)}");
        }

        return sql.Append(" ELSE 0 END)").ToString();
    }

    /// <summary>
    /// The condition an attachment row <c>a</c> meets to be bound by this send (docs/protocol.md "Gönderim (M4)" step 8):
    /// the sender's file upload (not a thumbnail) of this conversation, stored (its move to the final key finished),
    /// bound to no message, not found harmful, not expired (completed less than <c>UnboundUploadLifetime</c> ago), and
    /// not condemned (<c>deleted_at</c> unset: the sweeper marks an expired unbound file before it removes its content).
    /// </summary>
    private const string BindableSql = """
        a.kind = 0 AND a.uploader_id = @sender_id AND a.conversation_id = @conversation_id
                                 AND a.stored_at IS NOT NULL AND a.message_id IS NULL AND a.scan_status <> 2
                                 AND a.created_at > @unbound_after AND a.deleted_at IS NULL
        """;

    // The positions 0..9 of the ids in @attachment_ids (16 bytes each, request order).
    private const string AttachmentPositions =
        "(VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9))";

    /// <summary>
    /// The append batch of one request shape. Statuses: 0 appended, 3 not member, 5 root not found, 6 mention of
    /// everyone not allowed, 7 archived, 8 attachment rejected (AppendStatus values); 1 and 2 come from the duplicate
    /// lookup.
    /// </summary>
    private static string BuildAppendSql(bool attachments, bool reply, bool users, bool everyone)
    {
        var sql = new StringBuilder();
        sql.Append("""
            SET XACT_ABORT ON;
            SET NOCOUNT ON;

            DECLARE @status tinyint, @seq bigint, @members_rev bigint, @locked bit;
            DECLARE @existing_conversation uniqueidentifier, @existing_seq bigint;

            """);
        if (attachments)
        {
            sql.Append("DECLARE @attachments nvarchar(max);\n");
        }

        if (reply)
        {
            sql.Append("DECLARE @visible_from bigint;\n");
        }

        if (everyone)
        {
            sql.Append("DECLARE @type tinyint, @member_count int, @team_id uniqueidentifier, @role tinyint, @required tinyint, @archived bit;\n");
        }

        sql.Append('\n').Append(DuplicateLookupSql).Append('\n');
        sql.Append("""

            IF @existing_seq IS NULL
            BEGIN
                BEGIN TRY
                    BEGIN TRANSACTION;

                    -- The new seq and members_rev into variables in the same statement (one row, by key): no table
                    -- variable, so no tempdb object is created per send (finding 3, docs/m2-measurements.md). An archived
                    -- conversation matches no row: no lock, no seq.
                    UPDATE dbo.conversations
                       SET @seq = last_seq = last_seq + 1,
                           @members_rev = members_rev,

            """);
        if (everyone)
        {
            sql.Append("""
                               @type = type, @member_count = member_count, @team_id = team_id,
                               last_everyone_mention_seq = last_seq + 1,

                """);
        }

        sql.Append("""
                           last_message_at = @created_at,
                           updated_at = @created_at
                     WHERE id = @conversation_id AND archived = 0;

                    IF @seq IS NOT NULL
                    BEGIN
                        SET @locked = 1;

            """);
        string roleAssignment = everyone ? ", @role = role" : string.Empty;
        if (reply)
        {
            // A reply moves neither the cursor nor the counter (T1); the root is checked under the lock.
            sql.Append(CultureInfo.InvariantCulture, $"""
                        SELECT @visible_from = visible_from_seq{roleAssignment}
                        FROM dbo.conversation_members
                        WHERE conversation_id = @conversation_id AND user_id = @sender_id;

                        IF @visible_from IS NULL
                        BEGIN
                            SET @seq = NULL;
                        END
                        ELSE IF NOT EXISTS (SELECT 1 FROM dbo.messages AS r
                                            WHERE r.id = @parent_id AND r.conversation_id = @conversation_id
                                              AND r.parent_id IS NULL AND r.seq >= @visible_from)
                        BEGIN
                            SET @status = 5;
                        END;

            """);
        }
        else
        {
            sql.Append(CultureInfo.InvariantCulture, $"""
                        UPDATE dbo.conversation_members
                           SET last_read_seq = @seq,
                               last_read_at = @created_at,
                               mention_count = 0{roleAssignment}
                         WHERE conversation_id = @conversation_id AND user_id = @sender_id;

                        IF @@ROWCOUNT = 0
                        BEGIN
                            SET @seq = NULL;
                        END;

            """);
        }

        if (everyone)
        {
            sql.Append(CultureInfo.InvariantCulture, $"""
                        IF @seq IS NOT NULL AND @status IS NULL
                        BEGIN
                            {EveryoneCheckSql(StatusEveryoneNotAllowed, actor: "@sender_id", writeCount: true)}
                        END;

            """);
        }

        if (attachments)
        {
            // M4 step 8, under the conversation lock: each attachment is read under its own row lock (the UPDATE's
            // update lock on a key seek, then the exclusive lock of the bind) and bound to the new message at its
            // position; one that fails the check leaves the count short and the whole send rolls back (no seq, no bind).
            // Its state is then read under that lock into @attachments: the state the event carries. A scan result
            // takes the conversation lock first, so it cannot change between the bind and the commit.
            sql.Append(CultureInfo.InvariantCulture, $"""
                        IF @seq IS NOT NULL AND @status IS NULL
                        BEGIN
                            UPDATE a
                               SET message_id = @id, position = n.i
                              FROM {AttachmentPositions} AS n (i)
                              INNER LOOP JOIN dbo.attachments AS a WITH (FORCESEEK, ROWLOCK)
                                ON a.id = CONVERT(binary(16), SUBSTRING(@attachment_ids, 1 + 16 * n.i, 16))
                             WHERE 16 * n.i < DATALENGTH(@attachment_ids)
                               AND {BindableSql};

                            IF @@ROWCOUNT <> DATALENGTH(@attachment_ids) / 16
                            BEGIN
                                SET @status = {StatusAttachmentRejected};
                            END
                            ELSE
                            BEGIN
                                SET @attachments = {ChatSql.AttachmentsJson("@id")};
                            END;
                        END;

            """);
        }

        sql.Append("""
                    END;

                    IF @seq IS NULL OR @status IS NOT NULL
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT @status = ISNULL(@status, 3), @members_rev = NULL;
                    END
                    ELSE
                    BEGIN

            """);
        if (users)
        {
            // The counters of the mentioned members (the sender excluded) rise in the send's transaction (T4).
            sql.Append(CultureInfo.InvariantCulture, $"""
                        UPDATE cm
                           SET mention_count = cm.mention_count + 1
                          FROM dbo.conversation_members AS cm
                         WHERE cm.conversation_id = @conversation_id
                           AND cm.user_id <> @sender_id
                           AND cm.user_id IN (SELECT CONVERT(uniqueidentifier, SUBSTRING(@mentions, 2 + 16 * n.i, 16))
                                              FROM {MentionPositions} AS n (i)
                                              WHERE 1 + 16 * n.i < DATALENGTH(@mentions));

            """);
        }

        if (reply)
        {
            // The root's summary under the conversation lock: every reply of this conversation serializes here.
            sql.Append("""
                        UPDATE dbo.thread_meta
                           SET reply_count = reply_count + 1,
                               last_reply_seq = @seq,
                               last_reply_at = @created_at
                         WHERE root_message_id = @parent_id;

                        IF @@ROWCOUNT = 0
                        BEGIN
                            INSERT INTO dbo.thread_meta
                                (root_message_id, conversation_id, reply_count, last_reply_seq, last_reply_at, participant_count)
                            VALUES (@parent_id, @conversation_id, 1, @seq, @created_at, 0);
                        END;

            """);
        }

        string mentionColumn = users || everyone ? ", mentions" : string.Empty;
        string mentionValue = users || everyone ? ", @mentions" : string.Empty;
        string parentValue = reply ? "@parent_id" : "NULL";
        int kind = attachments ? (int)MessageKind.File : (int)MessageKind.Text;
        sql.Append(CultureInfo.InvariantCulture, $"""
                        INSERT INTO dbo.messages
                            (conversation_id, seq, id, sender_id, kind, parent_id, body, metadata,
                             client_msg_id, rev, edited_at, deleted_at, created_at{mentionColumn})
                        VALUES
                            (@conversation_id, @seq, @id, @sender_id, {kind}, {parentValue}, @body, @metadata,
                             @client_msg_id, NULL, NULL, NULL, @created_at{mentionValue});

                        COMMIT TRANSACTION;
                        SET @status = 0;
                    END;
                END TRY
                BEGIN CATCH
                    IF XACT_STATE() <> 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                    END;

                    IF ERROR_NUMBER() NOT IN (2601, 2627)
                    BEGIN
                        THROW;
                    END;

                    -- Lost the race to a concurrent send with the same key: report the winner.
                    SELECT @status = NULL, @seq = NULL, @members_rev = NULL, @locked = NULL;
                    {DuplicateLookupSql}

                    IF @existing_seq IS NULL
                    BEGIN
                        THROW;
                    END;
                END CATCH;

            """);

        // No conversation row matched: it does not exist, or it is archived. Classify without locks in the protocol's
        // order (membership, root, mention of everyone, archive); only this failure path runs it.
        sql.Append("""
                IF @status = 3 AND @locked IS NULL
                BEGIN

            """);
        if (reply)
        {
            sql.Append("""
                    SELECT @visible_from = visible_from_seq
                    FROM dbo.conversation_members
                    WHERE conversation_id = @conversation_id AND user_id = @sender_id;

                    IF @visible_from IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM dbo.messages AS r
                                       WHERE r.id = @parent_id AND r.conversation_id = @conversation_id
                                         AND r.parent_id IS NULL AND r.seq >= @visible_from)
                    BEGIN
                        SET @status = 5;
                    END
                    ELSE IF @visible_from IS NOT NULL
                    BEGIN
                        SET @status = NULL;
                    END;

            """);
        }
        else
        {
            sql.Append("""
                    IF EXISTS (SELECT 1 FROM dbo.conversation_members
                               WHERE conversation_id = @conversation_id AND user_id = @sender_id)
                    BEGIN
                        SET @status = NULL;
                    END;

            """);
        }

        if (everyone)
        {
            sql.Append(CultureInfo.InvariantCulture, $"""
                    IF @status IS NULL
                    BEGIN
                        SELECT @type = c.type, @member_count = c.member_count, @team_id = c.team_id, @role = cm.role
                        FROM dbo.conversations AS c
                        JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @sender_id
                        WHERE c.id = @conversation_id;

                        {EveryoneCheckSql(StatusEveryoneNotAllowed, actor: "@sender_id", writeCount: false)}
                    END;

            """);
        }

        if (attachments)
        {
            // Step 8 before the archive (step 9): the same check without locks, as the rest of this path.
            sql.Append(CultureInfo.InvariantCulture, $"""
                    IF @status IS NULL
                       AND (SELECT COUNT(*)
                            FROM {AttachmentPositions} AS n (i)
                            INNER LOOP JOIN dbo.attachments AS a WITH (FORCESEEK)
                              ON a.id = CONVERT(binary(16), SUBSTRING(@attachment_ids, 1 + 16 * n.i, 16))
                            WHERE 16 * n.i < DATALENGTH(@attachment_ids)
                              AND {BindableSql}) <> DATALENGTH(@attachment_ids) / 16
                    BEGIN
                        SET @status = {StatusAttachmentRejected};
                    END;

            """);
        }

        sql.Append("""
                    IF @status IS NULL
                    BEGIN
                        SET @status = 7;
                    END;
                END;
            END;

            """);

        // M4: the appended row of a file message carries its attachments as the bind read them.
        sql.Append(attachments ? AttachmentResultSql : ResultSql);
        return sql.ToString();
    }

    private static void AddKeyParameters(SqlCommand command, ChatAppendRequest request)
    {
        ChatSql.AddGuid(command, "@conversation_id", request.ConversationId);
        ChatSql.AddGuid(command, "@sender_id", request.SenderId);
        ChatSql.AddGuid(command, "@client_msg_id", request.ClientMsgId);
    }

    private static void AddMentions(SqlCommand command, byte[]? mentions) =>
        command.Parameters.Add("@mentions", SqlDbType.VarBinary, MessageStateCodec.MaxMentionBytes).Value =
            (object?)mentions ?? DBNull.Value;

    private static void AddEveryoneRule(SqlCommand command, EveryoneMentionRule rule)
    {
        ChatSql.AddInt32(command, "@max_members_for_anyone", rule.MaxMembersForAnyone);
        AddRequirement(command, rule.AboveThreshold);
    }

    private static void AddRequirement(SqlCommand command, ConversationRoleRequirement requirement)
    {
        AddRole(command, "@required_dm", requirement.Dm);
        AddRole(command, "@required_group", requirement.Group);
        AddRole(command, "@required_channel", requirement.Channel);
    }

    private static void AddRole(SqlCommand command, string name, ConversationRole? role) =>
        command.Parameters.Add(name, SqlDbType.TinyInt).Value = role.HasValue ? (byte)role.Value : DBNull.Value;

    /// <summary>A caller's clock reading as the <c>datetime2(3)</c> the columns store (UTC).</summary>
    private static DateTime ToMilliseconds(DateTime value)
    {
        DateTime utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        return new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private static async Task<AppendResult> ReadResultAsync(
        SqlCommand command,
        ChatAppendRequest request,
        Guid id,
        DateTime createdAt,
        CancellationToken cancellationToken)
    {
        await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The message append batch returned no row.");
        }

        byte status = reader.GetByte(0);
        switch (status)
        {
            case StatusAppended:
                bool file = request.AttachmentIds is { Count: > 0 };
                var message = new ChatMessageRecord(
                    id,
                    request.ConversationId,
                    reader.GetInt64(1),
                    0,
                    request.SenderId,
                    request.ClientMsgId,
                    request.Body,
                    request.Metadata,
                    createdAt,
                    null,
                    request.ParentId,
                    file ? MessageKind.File : MessageKind.Text,
                    Mentions: request.Mentions is { IsEmpty: false } mentions ? mentions : null,
                    Attachments: file
                        ? MessageStateCodec.DecodeAttachments(ChatSql.GetStringOrNull(reader, 4 + ChatSql.MessageColumnCount))
                          ?? throw new InvalidOperationException("The append batch bound no attachment of a file message.")
                        : null);
                return new AppendResult(AppendStatus.Appended, message, reader.GetInt64(2), SenderIsMember: true);

            case StatusDuplicate:
                return new AppendResult(
                    AppendStatus.Duplicate,
                    ChatSql.ReadMessage(reader, 4),
                    reader.GetInt64(2),
                    reader.GetBoolean(3));

            case StatusConflict:
                return new AppendResult(AppendStatus.Conflict, null, 0, SenderIsMember: false);

            case StatusNotMember:
                return new AppendResult(AppendStatus.NotMember, null, 0, SenderIsMember: false);

            case StatusWouldAppend:
                return new AppendResult(AppendStatus.WouldAppend, null, 0, SenderIsMember: true);

            case StatusRootNotFound:
                return new AppendResult(AppendStatus.RootNotFound, null, 0, SenderIsMember: true);

            case StatusEveryoneNotAllowed:
                return new AppendResult(AppendStatus.EveryoneNotAllowed, null, 0, SenderIsMember: true);

            case StatusArchived:
                return new AppendResult(AppendStatus.Archived, null, 0, SenderIsMember: true);

            case StatusAttachmentRejected:
                return new AppendResult(AppendStatus.AttachmentRejected, null, 0, SenderIsMember: true);

            default:
                throw new InvalidOperationException($"The message append batch returned an unknown status {status}.");
        }
    }
}
