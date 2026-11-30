using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.Data.Modeling;

namespace Yanki.Data.Chat;

/// <summary>
/// The message write hot path (plan T4): one parameterized batch, one short transaction, ordered by the
/// conversation row lock.
/// </summary>
/// <remarks>
/// <para>
/// <b>Append.</b> A duplicate lookup on <c>(sender_id, client_msg_id)</c> runs first, outside any transaction
/// (protocol order: duplicate and conflict before membership). Then <c>UPDATE conversations SET @seq = last_seq =
/// last_seq + 1, @members_rev = members_rev</c> takes the conversation row lock (the total order) and reads
/// <c>members_rev</c> in the same statement, into variables. The batch creates no table variable: a tempdb object per
/// send made every send latch tempdb's allocation metadata, also while holding the conversation row lock (finding 3
/// of docs/m2-measurements.md). Inside that lock a single <c>UPDATE
/// conversation_members SET last_read_seq = @seq</c> both proves the sender is a member and moves the sender's read
/// cursor (the CursorUpdate shape measured in docs/m2-measurements.md 1.5: about 25 µs inside the lock). It is a
/// separate statement after the lock is granted, so under RCSI it sees every member change committed before the
/// lock (member writes update the conversation row first). No member row: rollback, no seq spent. A lost insert
/// race (unique violation) rolls back and re-reads the winner.
/// </para>
/// <para>
/// <b>Lock order</b> is <c>conversations</c> → <c>conversation_members</c> for every writer that touches both
/// (append, delete, member writes); the read cursor write takes only the member row.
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

    // Status codes shared by the batches and the reader below.
    private const byte StatusAppended = 0;
    private const byte StatusDuplicate = 1;
    private const byte StatusConflict = 2;
    private const byte StatusNotMember = 3;
    private const byte StatusWouldAppend = 4;

    // The result of an append or classification, always one row: status, seq, members_rev, sender_is_member, then
    // the stored message (duplicate only). @existing_* come from the duplicate lookup.
    private const string ResultSql = $"""
        IF @status IS NOT NULL
        BEGIN
            SELECT @status, @seq, @members_rev, CONVERT(bit, CASE WHEN @status = 0 THEN 1 ELSE 0 END),
                   NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL;
        END
        ELSE IF @existing_conversation <> @conversation_id
        BEGIN
            SELECT CONVERT(tinyint, 2), NULL, NULL, CONVERT(bit, 0), NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL;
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
            WHERE m.conversation_id = @conversation_id AND m.seq = @existing_seq;
        END;
        """;

    private const string DuplicateLookupSql = """
        SELECT @existing_conversation = m.conversation_id, @existing_seq = m.seq
        FROM dbo.messages AS m
        WHERE m.sender_id = @sender_id AND m.client_msg_id = @client_msg_id;
        """;

    private const string AppendSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @status tinyint, @seq bigint, @members_rev bigint;
        DECLARE @existing_conversation uniqueidentifier, @existing_seq bigint;

        {DuplicateLookupSql}

        IF @existing_seq IS NULL
        BEGIN
            BEGIN TRY
                BEGIN TRANSACTION;

                -- The new seq and members_rev into variables in the same statement (one row, by key): no table
                -- variable, so no tempdb object is created per send (finding 3, docs/m2-measurements.md).
                UPDATE dbo.conversations
                   SET @seq = last_seq = last_seq + 1,
                       @members_rev = members_rev,
                       last_message_at = @created_at,
                       updated_at = @created_at
                 WHERE id = @conversation_id;

                IF @seq IS NOT NULL
                BEGIN
                    UPDATE dbo.conversation_members
                       SET last_read_seq = @seq,
                           last_read_at = @created_at
                     WHERE conversation_id = @conversation_id AND user_id = @sender_id;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        SET @seq = NULL;
                    END;
                END;

                IF @seq IS NULL
                BEGIN
                    ROLLBACK TRANSACTION;
                    SELECT @status = 3, @members_rev = NULL;
                END
                ELSE
                BEGIN
                    INSERT INTO dbo.messages
                        (conversation_id, seq, id, sender_id, kind, parent_id, body, metadata,
                         client_msg_id, rev, edited_at, deleted_at, created_at)
                    VALUES
                        (@conversation_id, @seq, @id, @sender_id, 0, NULL, @body, @metadata,
                         @client_msg_id, NULL, NULL, NULL, @created_at);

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
                SELECT @status = NULL, @seq = NULL, @members_rev = NULL;
                {DuplicateLookupSql}

                IF @existing_seq IS NULL
                BEGIN
                    THROW;
                END;
            END CATCH;
        END;

        {ResultSql}
        """;

    private const string ClassifySql = $"""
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

    // Delete (K5): every check under the conversation row lock (UPDLOCK, released at commit), each check a fresh
    // statement after the lock is granted, so membership and the message state are those no writer can change
    // before the commit. Statuses: 0 deleted, 1 not member, 2 message not found, 3 not sender, 4 already deleted.
    private const string DeleteSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @status tinyint, @members_rev bigint, @rev bigint, @visible_from bigint;
        DECLARE @seq bigint, @sender uniqueidentifier, @deleted_at datetime2(3);
        DECLARE @alloc TABLE (last_rev bigint NOT NULL);

        BEGIN TRANSACTION;

        SELECT @members_rev = c.members_rev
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
            SELECT @seq = m.seq, @sender = m.sender_id, @deleted_at = m.deleted_at
            FROM dbo.messages AS m
            WHERE m.id = @message_id AND m.conversation_id = @conversation_id;

            SET @status = CASE
                WHEN @seq IS NULL OR @seq < @visible_from THEN 2
                WHEN @sender <> @actor_id THEN 3
                WHEN @deleted_at IS NOT NULL THEN 4
                ELSE 0 END;
        END;

        IF @status = 0
        BEGIN
            UPDATE dbo.conversations
               SET last_rev = last_rev + 1,
                   updated_at = @now
            OUTPUT inserted.last_rev INTO @alloc (last_rev)
             WHERE id = @conversation_id;

            SELECT @rev = last_rev FROM @alloc;

            UPDATE dbo.messages
               SET rev = @rev, body = NULL, metadata = NULL, deleted_at = @now
             WHERE conversation_id = @conversation_id AND seq = @seq;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @members_rev, {ChatSql.MessageColumns}
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN dbo.messages AS m
          ON @status IN (0, 4) AND m.conversation_id = @conversation_id AND m.seq = @seq;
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

        Guid id = ids.Next();
        DateTime createdAt = SqlTime.UtcNow(timeProvider);
        long started = Stopwatch.GetTimestamp();
        long opened = 0;

        return ChatSql.RunAsync(
            connections,
            AppendSql,
            command =>
            {
                opened = AppendDiagnostics.ConnectionOpened(started);
                AddKeyParameters(command, request);
                MessageIdStorage.AddParameter(command, "@id", id);
                command.Parameters.Add("@body", SqlDbType.NVarChar, MaxBodyLength).Value = request.Body;
                command.Parameters.Add("@metadata", SqlDbType.NVarChar, -1).Value = (object?)request.Metadata ?? DBNull.Value;
                SqlTime.AddTimestamp(command, "@created_at", createdAt);
            },
            async (command, ct) =>
            {
                AppendResult result = await ReadResultAsync(command, request, id, createdAt, ct);
                await _diagnostics.BatchFinishedAsync(command.Connection, started, opened, ct);
                return result;
            },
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
    public Task<DeleteResult> DeleteAsync(Guid conversationId, Guid messageId, Guid actorId, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            DeleteSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@actor_id", actorId);
                MessageIdStorage.AddParameter(command, "@message_id", messageId);
                SqlTime.AddTimestamp(command, "@now", now);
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

    private static void AddKeyParameters(SqlCommand command, ChatAppendRequest request)
    {
        ChatSql.AddGuid(command, "@conversation_id", request.ConversationId);
        ChatSql.AddGuid(command, "@sender_id", request.SenderId);
        ChatSql.AddGuid(command, "@client_msg_id", request.ClientMsgId);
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
                    null);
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

            default:
                throw new InvalidOperationException($"The message append batch returned an unknown status {status}.");
        }
    }
}
