using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Data.Modeling;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Chat;

/// <summary>
/// M4 (T10, T13; docs/protocol.md "Tarama sonucunun yazımı"): writes a scan verdict in one short transaction on the
/// message write path's rules, and reads a written verdict's message back for its publication. Implements
/// <see cref="IAttachmentVerdictWriter"/> (called by m4-files-scan); registered by m4-files-message's one registration
/// method. Singleton, thread-safe.
/// </summary>
/// <remarks>
/// <para><b>Lock order</b> (T10): the attachment's conversation is read first without a lock (it never changes on the
/// row), then the conversation row is taken with <c>UPDLOCK</c>, then the file row and its thumbnail row (the file
/// first) with <c>UPDLOCK</c>, and only then is the binding read. A send binds its attachments under the same
/// conversation lock, so a verdict and a send of the same file serialize there: the verdict either finds the file
/// unbound (it writes the row; the send then reads the new state under its row lock into its event) or bound (it
/// spends a rev on the message and the change is published). No path locks a conversation after an attachment.</para>
/// <para><b>What a verdict writes.</b> The row's state moves only from Pending, or to harmful from any other state
/// (nothing turns a harmful file into another state; a repeated or late verdict changes nothing). A harmful file loses
/// its preview and its thumbnail is marked harmful too (its content goes with the file's), also a thumbnail completed
/// after its file was found harmful, whatever its own verdict; a thumbnail that ended clean or not scanned gives its file
/// the preview flag unless the file is harmful or could not be scanned (the preview route then applies K5 to a
/// not-scanned thumbnail as to a file; m4-files-integration B3), and when the thumbnail ended before its file was
/// completed, the file's own verdict gives the flag. A condemned row (<c>deleted_at</c>: a cancelled upload) never turns
/// the flag on, and a condemned thumbnail does not count for its file (B4). The whole file's SHA-256 is filled when the row has
/// none. A new rev is taken only when the file concerned is bound to a message that is not deleted and the write
/// changed what the message shows (the file's state or its preview flag); an unbound file, a deleted message and a
/// verdict that changes nothing spend no rev. The verdict does not change a message's size class: its attachments
/// were counted at their worst case when it was sent (<see cref="MessageStateSize.AttachmentUnits"/>).</para>
/// <para><b>The publication cannot be lost.</b> Whenever the batch takes a rev it also writes the
/// <see cref="FileJobs.VerdictPublishJobType"/> job row in the same transaction (the row <c>SqlJobQueue</c>'s enqueue
/// would write, with <see cref="FileJobs.VerdictPublishDedupeKey"/> and <see cref="FileJobs.VerdictPublishPayload"/>;
/// <see cref="IJobQueue"/> opens its own connection and cannot join this transaction). An <c>api</c> node's handler
/// publishes it. A caller that published directly completes this job by its key (<see cref="FileJobs.CompleteVerdictPublishAsync"/>)
/// unless a node has claimed it already; that claimed job's repeat of the same rev is harmless (rev rule).</para>
/// <para>No table variable, temporary table or <c>OUTPUT … INTO</c>; the rev is taken into a variable in the
/// <c>UPDATE</c> that allocates it, as every message batch does.</para>
/// </remarks>
public sealed class SqlAttachmentVerdictWriter(SqlConnectionSource connections, TimeProvider timeProvider) : IAttachmentVerdictWriter
{
    private const string WriteSql = """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @cid uniqueidentifier, @row_kind tinyint, @file binary(16), @last_rev bigint;
        DECLARE @f_status tinyint, @f_preview bit, @f_message binary(16), @t_id binary(16), @t_status tinyint;
        DECLARE @row_status tinyint, @new_status tinyint, @new_preview bit;
        DECLARE @f_deleted datetime2(3), @t_deleted datetime2(3), @own_condemned bit, @t_usable tinyint;
        DECLARE @seq bigint, @deleted_at datetime2(3), @rev bigint, @hex nvarchar(32);

        -- The conversation never changes on the row: read it without a lock, so its row is locked before any attachment.
        SELECT @cid = a.conversation_id, @row_kind = a.kind, @file = ISNULL(a.thumbnail_of, a.id)
        FROM dbo.attachments AS a
        WHERE a.id = @id;

        IF @cid IS NOT NULL
        BEGIN
            BEGIN TRANSACTION;

            SELECT @last_rev = c.last_rev
            FROM dbo.conversations AS c WITH (UPDLOCK, ROWLOCK)
            WHERE c.id = @cid;

            -- The file row, then its thumbnail row, under their own locks; the binding is read only now.
            SELECT @f_status = a.scan_status, @f_preview = a.has_preview, @f_message = a.message_id, @f_deleted = a.deleted_at
            FROM dbo.attachments AS a WITH (UPDLOCK, ROWLOCK)
            WHERE a.id = @file;

            SELECT @t_id = a.id, @t_status = a.scan_status, @t_deleted = a.deleted_at
            FROM dbo.attachments AS a WITH (UPDLOCK, ROWLOCK, FORCESEEK (IX_attachments_thumbnail_of (thumbnail_of)))
            WHERE a.thumbnail_of IS NOT NULL AND a.thumbnail_of = @file;

            SET @row_status = CASE WHEN @row_kind = 0 THEN @f_status ELSE @t_status END;

            -- A condemned row (a cancelled upload; deleted_at set, its content on its way out) gives no preview: its own
            -- verdict never turns the flag on, and a condemned thumbnail does not count for its file's verdict.
            SET @own_condemned = CASE WHEN (@row_kind = 0 AND @f_deleted IS NOT NULL) OR (@row_kind = 1 AND @t_deleted IS NOT NULL) THEN 1 ELSE 0 END;

            -- From Pending only; harmful replaces any other final state, nothing replaces harmful. A thumbnail of a file
            -- already found harmful is harmful whatever its own verdict says (it may complete after its file's verdict).
            SET @new_status = CASE
                WHEN @row_kind = 1 AND @f_status = 2 THEN 2
                WHEN @row_status = 0 OR (@state = 2 AND @row_status <> 2) THEN @state
                ELSE @row_status END;

            IF @new_status <> @row_status
            BEGIN
                UPDATE dbo.attachments
                   SET scan_status = @new_status,
                       scan_detail = CASE WHEN @new_status IN (3, 4) THEN @detail END,
                       scanned_at = @scanned_at,
                       scanned_by = @scanned_by,
                       sha256 = ISNULL(sha256, @sha256)
                 WHERE id = @id;
            END
            ELSE IF @sha256 IS NOT NULL
            BEGIN
                UPDATE dbo.attachments SET sha256 = @sha256 WHERE id = @id AND sha256 IS NULL;
            END;

            -- The file's preview flag: off when the file is harmful or could not be scanned; on when its thumbnail ended
            -- clean or not scanned (the preview route serves a not-scanned thumbnail only while the policy allows unscanned
            -- downloads, K5, as it does a file). A thumbnail may end before its file is completed (no row to mark then):
            -- the file's own verdict, which always comes after its completion, gives the preview from the thumbnail's
            -- stored state.
            SET @t_usable = CASE WHEN @t_deleted IS NULL AND @t_status IN (1, 4) THEN 1 ELSE 0 END;
            SET @new_preview = CASE
                WHEN @f_status IS NULL THEN NULL
                WHEN @row_kind = 0 AND @new_status IN (2, 3) THEN 0
                WHEN @own_condemned = 1 THEN @f_preview
                WHEN @row_kind = 0 AND @t_usable = 1 THEN 1
                WHEN @row_kind = 1 AND @new_status IN (2, 3) THEN 0
                WHEN @row_kind = 1 AND @new_status IN (1, 4) AND @f_status NOT IN (2, 3) AND @f_deleted IS NULL THEN 1
                ELSE @f_preview END;

            IF @new_preview <> @f_preview
            BEGIN
                UPDATE dbo.attachments SET has_preview = @new_preview WHERE id = @file;
            END;

            -- A harmful file's thumbnail is harmful too: it is never served and the sweeper removes its content.
            IF @row_kind = 0 AND @new_status = 2 AND @row_status <> 2 AND @t_id IS NOT NULL AND @t_status <> 2
            BEGIN
                UPDATE dbo.attachments
                   SET scan_status = 2, scan_detail = NULL, scanned_at = @scanned_at, scanned_by = @scanned_by
                 WHERE id = @t_id;
            END;

            -- A new rev only for a visible change of a file bound to a message that is not deleted.
            IF @f_message IS NOT NULL
               AND ((@row_kind = 0 AND @new_status <> @row_status) OR @new_preview <> @f_preview)
            BEGIN
                SELECT @seq = m.seq, @deleted_at = m.deleted_at
                FROM dbo.messages AS m WITH (FORCESEEK (IX_messages_id (id)))
                WHERE m.id = @f_message AND m.conversation_id = @cid;

                IF @seq IS NOT NULL AND @deleted_at IS NULL
                BEGIN
                    UPDATE dbo.conversations
                       SET @rev = last_rev = last_rev + 1,
                           updated_at = @now
                     WHERE id = @cid;

                    UPDATE dbo.messages
                       SET rev = @rev
                     WHERE conversation_id = @cid AND seq = @seq;

                    -- The publication's job in the same transaction: a rev is never committed without it. Written as
                    -- SqlJobQueue's enqueue writes a row; the key and payload are FileJobs' (message id and rev, so this
                    -- rev's key is new and no live row can hold it: no dedupe read is needed).
                    SET @hex = LOWER(CONVERT(nvarchar(32), @f_message, 2));
                    INSERT INTO dbo.jobs
                        (id, type, payload, state, attempts, max_attempts, run_at, locked_by, locked_at,
                         dedupe_key, last_error, created_at, updated_at, completed_at)
                    VALUES
                        (@job_id, @job_type,
                         CONCAT(N'{"conversationId":"', LOWER(REPLACE(CONVERT(nchar(36), @cid), N'-', N'')),
                                N'","messageId":"', @hex, N'","rev":"', @rev, N'"}'),
                         0, 0, @job_max_attempts, @now, NULL, NULL,
                         CONCAT(@job_type, N':', @hex, N':', @rev), NULL, @now, @now, NULL);
                END;
            END;

            COMMIT TRANSACTION;
        END;

        SELECT @cid, @f_message, @rev;
        """;

    // The message of a publication in its current state, with members_rev, in one statement (found by its id).
    private const string PublishedSql = $"""
        SET NOCOUNT ON;
        SELECT c.members_rev, {ChatSql.MessageColumns}
        FROM dbo.messages AS m WITH (FORCESEEK (IX_messages_id (id)))
        JOIN dbo.conversations AS c ON c.id = m.conversation_id
        {ChatSql.ThreadJoin}
        WHERE m.id = @message_id AND m.conversation_id = @conversation_id;
        """;

    /// <inheritdoc />
    public Task<VerdictPublication?> WriteAsync(AttachmentVerdict verdict, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        if (verdict.State == ScanStatus.Pending || !Enum.IsDefined(verdict.State))
        {
            throw new ArgumentException("A verdict is a final state, never Pending.", nameof(verdict));
        }

        if (verdict.Sha256 is { Length: not 32 })
        {
            throw new ArgumentException("A SHA-256 is 32 bytes.", nameof(verdict));
        }

        ArgumentException.ThrowIfNullOrEmpty(verdict.ScannedBy);
        DateTime now = SqlTime.UtcNow(timeProvider);
        DateTime scannedAt = ToMilliseconds(verdict.ScannedAt.UtcDateTime);

        return ChatSql.RunAsync(
            connections,
            WriteSql,
            command =>
            {
                MessageIdStorage.AddParameter(command, "@id", verdict.AttachmentId);
                command.Parameters.Add("@state", SqlDbType.TinyInt).Value = (byte)verdict.State;
                command.Parameters.Add("@detail", SqlDbType.TinyInt).Value =
                    verdict.Detail is { } detail ? (byte)detail : DBNull.Value;
                command.Parameters.Add("@sha256", SqlDbType.Binary, 32).Value =
                    verdict.Sha256 is { } sha ? sha.ToArray() : DBNull.Value;
                command.Parameters.Add("@scanned_by", SqlDbType.NVarChar, 128).Value = verdict.ScannedBy;
                SqlTime.AddTimestamp(command, "@scanned_at", scannedAt);
                SqlTime.AddTimestamp(command, "@now", now);
                command.Parameters.Add("@job_id", SqlDbType.UniqueIdentifier).Value = SequentialGuid.Next();
                command.Parameters.Add("@job_type", SqlDbType.NVarChar, 64).Value = FileJobs.VerdictPublishJobType;
                command.Parameters.Add("@job_max_attempts", SqlDbType.Int).Value = IJobQueue.DefaultMaxAttempts;
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The verdict batch returned no row.");
                }

                return ChatSql.IsNull(reader, 2)
                    ? null
                    : new VerdictPublication(reader.GetGuid(0), MessageIdStorage.Read(reader, 1), reader.GetInt64(2));
            },
            cancellationToken);
    }

    /// <summary>
    /// The message of <paramref name="publication"/> in its current state (its rev may be higher than the publication's:
    /// a later change), with the <c>members_rev</c> of the same statement; null when it no longer exists.
    /// </summary>
    public Task<(ChatMessageRecord Message, long MembersRev)?> ReadPublishedAsync(VerdictPublication publication, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return ChatSql.RunAsync(
            connections,
            PublishedSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", publication.ConversationId);
                MessageIdStorage.AddParameter(command, "@message_id", publication.MessageId);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct) || ChatSql.ReadMessage(reader, 1) is not { } message)
                {
                    return ((ChatMessageRecord, long)?)null;
                }

                return (message, reader.GetInt64(0));
            },
            cancellationToken);
    }

    private static DateTime ToMilliseconds(DateTime utc) =>
        new(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
}
