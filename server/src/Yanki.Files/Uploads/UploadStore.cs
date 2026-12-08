using System.Collections.Frozen;
using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Data;
using Yanki.Data.Modeling;

namespace Yanki.Files.Uploads;

/// <summary>
/// The upload path's SQL (docs/data-model.md "Dosyalar (M4)": <c>upload_sessions</c>, <c>upload_parts</c>, <c>attachments</c>).
/// Every method is one short statement or one short transaction; none is held across share I/O (the caller touches the
/// share between calls). Lock order where a transaction writes an attachment: conversations, then upload sessions, then
/// attachments (T10: a path that writes an attachment locks its conversation first). Transient SQL failures surface as
/// <see cref="DataUnavailableException"/>.
/// </summary>
public sealed class UploadStore(SqlConnectionSource connections)
{
    // Errors after which the same request can succeed (the chat path's list; class >= 20 counts too).
    private static readonly FrozenSet<int> TransientNumbers = new[]
    {
        -2, -1, 2, 53, 64, 121, 233, 258, 1205, 1222, 4060, 4221, 976, 978, 983, 3960, 8628, 8645, 8651,
        10053, 10054, 10060, 10928, 10929, 11001, 40143, 40197, 40501, 40613, 49918, 49919, 49920,
    }.ToFrozenSet();

    private const string LoadSql = """
        SELECT s.kind, s.thumbnail_of, s.conversation_id, s.uploader_id, s.state, s.file_name, s.media_type, s.size_bytes,
               s.part_size, s.part_count, s.placeholder, s.width, s.height, s.expires_at,
               a.id, a.kind, a.thumbnail_of, a.conversation_id, a.uploader_id, a.message_id, a.stored_at,
               a.file_name, a.media_type, a.size_bytes, a.scan_status, a.has_preview, a.placeholder, a.width, a.height,
               a.created_at, a.deleted_at,
               fa.id, fa.message_id, fa.created_at, fa.deleted_at,
               fs.state, fs.expires_at,
               c.archived,
               p.sha256,
               a.content_deleted_at
          FROM (SELECT @id AS id) AS k
          LEFT JOIN dbo.upload_sessions AS s ON s.id = k.id
          LEFT JOIN dbo.attachments AS a ON a.id = k.id
          LEFT JOIN dbo.attachments AS fa ON fa.id = COALESCE(s.thumbnail_of, a.thumbnail_of)
          LEFT JOIN dbo.upload_sessions AS fs ON fs.id = COALESCE(s.thumbnail_of, a.thumbnail_of)
          LEFT JOIN dbo.conversations AS c ON c.id = COALESCE(s.conversation_id, a.conversation_id)
          LEFT JOIN dbo.upload_parts AS p ON p.session_id = k.id AND p.part_number = @part;
        IF @with_parts = 1
            SELECT part_number FROM dbo.upload_parts WHERE session_id = @id ORDER BY part_number;
        """;

    private const string ConversationSql = """
        SELECT c.archived, CASE WHEN cm.user_id IS NULL THEN CONVERT(bit, 0) ELSE CONVERT(bit, 1) END
          FROM dbo.conversations AS c
          LEFT JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user
         WHERE c.id = @conversation;
        """;

    // The per-user unbound limit (T8) and the open's insert, in one transaction serialized per user by an application
    // lock (two opens of one user cannot both take the last place). Open sessions come from IX_upload_sessions_uploader_open,
    // completed unbound files and thumbnails from IX_attachments_uploader_unbound (docs/data-model.md). A thumbnail, open or
    // completed, counts while its file is not bound and not expired (an open file session, or an unbound file attachment
    // younger than seven days).
    private const string OpenSql = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @locked int;
        EXEC @locked = sp_getapplock @Resource = @lock, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
        IF @locked < 0
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 2);
            RETURN;
        END;
        DECLARE @open_count int, @open_bytes bigint, @done_count int, @done_bytes bigint;
        SELECT @open_count = COUNT(*), @open_bytes = ISNULL(SUM(s.size_bytes), 0)
          FROM dbo.upload_sessions AS s
          LEFT JOIN dbo.attachments AS f ON s.kind = 1 AND f.id = s.thumbnail_of
          LEFT JOIN dbo.upload_sessions AS fs ON s.kind = 1 AND fs.id = s.thumbnail_of
         WHERE s.uploader_id = @user AND s.state = 0 AND s.expires_at > @now
           AND (s.kind = 0
             OR (f.id IS NOT NULL AND f.message_id IS NULL AND f.deleted_at IS NULL AND f.created_at > @unbound_start)
             OR (f.id IS NULL AND fs.state = 0 AND fs.expires_at > @now));
        SELECT @done_count = COUNT(*), @done_bytes = ISNULL(SUM(a.size_bytes), 0)
          FROM dbo.attachments AS a
          LEFT JOIN dbo.attachments AS f ON a.kind = 1 AND f.id = a.thumbnail_of
          LEFT JOIN dbo.upload_sessions AS fs ON a.kind = 1 AND fs.id = a.thumbnail_of
         WHERE a.uploader_id = @user AND a.message_id IS NULL AND a.created_at > @range_start AND a.deleted_at IS NULL
           AND ((a.kind = 0 AND a.created_at > @unbound_start)
             OR (a.kind = 1 AND ((f.id IS NOT NULL AND f.message_id IS NULL AND f.deleted_at IS NULL AND f.created_at > @unbound_start)
                              OR (f.id IS NULL AND fs.state = 0 AND fs.expires_at > @now))));
        IF @open_count + @done_count + 1 > @max_count OR @open_bytes + @done_bytes + @size > @max_bytes
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 1);
            RETURN;
        END;
        IF @insert = 0
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 0);
            RETURN;
        END;
        INSERT INTO dbo.upload_sessions
            (id, kind, thumbnail_of, conversation_id, uploader_id, state, file_name, media_type, size_bytes, part_size,
             part_count, placeholder, width, height, created_at, expires_at)
        VALUES
            (@id, @kind, @thumbnail_of, @conversation, @user, 0, @file_name, @media_type, @size, @part_size,
             @part_count, @placeholder, @width, @height, @now, @expires);
        COMMIT;
        SELECT CONVERT(tinyint, 0);
        """;

    private const string DeleteOpenSessionSql = "DELETE FROM dbo.upload_sessions WHERE id = @id AND state = 0;";

    // A part's row, written only after its bytes are written and flushed (T8), only into an open session of its uploader
    // that has not expired, and never over a recorded part (the key and the NOT EXISTS; a race ends at the key).
    private const string RecordPartSql = """
        INSERT INTO dbo.upload_parts (session_id, part_number, size_bytes, sha256, received_at)
        SELECT @id, @part, @size, @sha, @now
          FROM dbo.upload_sessions
         WHERE id = @id AND uploader_id = @user AND state = 0 AND expires_at > @now
           AND NOT EXISTS (SELECT 1 FROM dbo.upload_parts WHERE session_id = @id AND part_number = @part);
        SELECT @@ROWCOUNT;
        """;

    // The first half of a complete (T8): under the session's lock, the parts' completeness from SQL (count and sizes),
    // one completed thumbnail per file, then the attachment row with its final key and no stored_at, and the session
    // marked completed. A thumbnail whose file has neither a live attachment row nor an open session (cancelled,
    // expired and fenced or removed by the sweeper) is not found: it follows its file. Its file's rows are read with
    // shared locks held to the end (a cancel or a fence of the file waits, and is not missed), never update locks, so a
    // cancel of the file that holds them and waits for this session's lock lets this finish (see CancelApplySql).
    // Results: 0 started (or, with @insert = 0, would start), 1 not found, 2 expired, 3 parts missing, 4 a thumbnail of
    // the file is already completed, 5 already started (the attachment row exists).
    private const string BeginCompleteSql = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @state tinyint, @kind tinyint, @thumbnail_of binary(16), @expires datetime2(3), @part_count int,
                @size bigint, @uploader uniqueidentifier, @count int, @bytes bigint;
        SELECT @state = state, @kind = kind, @thumbnail_of = thumbnail_of, @expires = expires_at, @part_count = part_count,
               @size = size_bytes, @uploader = uploader_id
          FROM dbo.upload_sessions WITH (UPDLOCK, ROWLOCK)
         WHERE id = @id;
        IF EXISTS (SELECT 1 FROM dbo.attachments WHERE id = @id)
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 5);
            RETURN;
        END;
        IF @state IS NULL OR @state = 2 OR @uploader <> @user
           OR (@kind = 1
               AND NOT EXISTS (SELECT 1 FROM dbo.attachments WITH (HOLDLOCK) WHERE id = @thumbnail_of AND deleted_at IS NULL)
               AND NOT EXISTS (SELECT 1 FROM dbo.upload_sessions WITH (HOLDLOCK) WHERE id = @thumbnail_of AND state = 0))
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 1);
            RETURN;
        END;
        IF @expires <= @now
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 2);
            RETURN;
        END;
        SELECT @count = COUNT(*), @bytes = ISNULL(SUM(CONVERT(bigint, size_bytes)), 0)
          FROM dbo.upload_parts
         WHERE session_id = @id;
        IF @count <> @part_count OR @bytes <> @size
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 3);
            RETURN;
        END;
        IF @kind = 1 AND EXISTS (SELECT 1 FROM dbo.attachments WITH (UPDLOCK, HOLDLOCK) WHERE thumbnail_of = @thumbnail_of)
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 4);
            RETURN;
        END;
        IF @insert = 0
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 0);
            RETURN;
        END;
        INSERT INTO dbo.attachments
            (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key, stored_at, file_name,
             media_type, size_bytes, sha256, scan_status, scan_detail, scanned_at, scanned_by, has_preview, placeholder,
             width, height, created_at, deleted_at, content_deleted_at)
        SELECT id, kind, thumbnail_of, conversation_id, uploader_id, NULL, NULL, @object_key, NULL, file_name,
               media_type, size_bytes, NULL, 0, NULL, NULL, NULL, 0, placeholder,
               width, height, @now, NULL, NULL
          FROM dbo.upload_sessions
         WHERE id = @id;
        UPDATE dbo.upload_sessions SET state = 1 WHERE id = @id;
        COMMIT;
        SELECT CONVERT(tinyint, 0);
        """;

    private const string MarkStoredSql = "UPDATE dbo.attachments SET stored_at = @now WHERE id = @id AND stored_at IS NULL;";

    // Cancel, step 1 (in the transaction): the upload's conversation, then the conversation row's lock (T10: conversation
    // before attachment), then the session and the attachments under their locks. Results: 0 cancel, 1 not found (also
    // an upload already cancelled: its session says so, or its row is condemned), 2 conflict (the file is bound, or a
    // completed thumbnail's file is: the preview lives with the message), with the kind and the conversation.
    private const string CancelCheckSql = """
        DECLARE @conversation uniqueidentifier, @uploader uniqueidentifier, @kind tinyint, @thumbnail_of binary(16),
                @state tinyint, @attachment bit = 0, @message binary(16), @deleted datetime2(3),
                @file_message binary(16), @file_deleted datetime2(3), @held bit;
        SELECT @conversation = conversation_id, @uploader = uploader_id, @kind = kind, @thumbnail_of = thumbnail_of
          FROM dbo.upload_sessions WHERE id = @id;
        IF @conversation IS NULL
            SELECT @conversation = conversation_id, @uploader = uploader_id, @kind = kind, @thumbnail_of = thumbnail_of
              FROM dbo.attachments WHERE id = @id;
        IF @conversation IS NULL OR @uploader <> @user
        BEGIN
            SELECT CONVERT(tinyint, 1), @kind;
            RETURN;
        END;
        SELECT @held = 1 FROM dbo.conversations WITH (UPDLOCK, ROWLOCK) WHERE id = @conversation;
        SELECT @state = state FROM dbo.upload_sessions WITH (UPDLOCK, ROWLOCK) WHERE id = @id;
        SELECT @attachment = 1, @message = message_id, @deleted = deleted_at
          FROM dbo.attachments WITH (UPDLOCK, ROWLOCK) WHERE id = @id;
        IF @state = 2 OR (@state IS NULL AND @attachment = 0) OR @deleted IS NOT NULL
        BEGIN
            SELECT CONVERT(tinyint, 1), @kind;
            RETURN;
        END;
        IF @message IS NOT NULL
        BEGIN
            SELECT CONVERT(tinyint, 2), @kind;
            RETURN;
        END;
        IF @kind = 1 AND @attachment = 1
        BEGIN
            SELECT @file_message = message_id, @file_deleted = deleted_at
              FROM dbo.attachments WITH (UPDLOCK, ROWLOCK) WHERE id = @thumbnail_of;
            IF @file_deleted IS NOT NULL
            BEGIN
                SELECT CONVERT(tinyint, 1), @kind;
                RETURN;
            END;
            IF @file_message IS NOT NULL
            BEGIN
                SELECT CONVERT(tinyint, 2), @kind;
                RETURN;
            END;
        END;
        SELECT CONVERT(tinyint, 0), @kind, @conversation;
        """;

    // Cancel, step 2 (same transaction): what goes. A file takes its thumbnails with it (a thumbnail is never bound and
    // follows its file). Content first, then the row (the files module's rule): the sessions are marked cancelled and the
    // completed rows condemned (deleted_at), nothing is deleted yet; a send can no longer bind a condemned row, every later
    // request is 404, and the unbound limit no longer counts it. The caller deletes the objects after the commit and then
    // the rows whose objects are gone (FinishCancelRowSql); what the share refuses stays condemned for the sweeper's pass
    // over condemned rows (and its sessions pass). A cancelled completed thumbnail takes its unbound file's preview flag
    // with it. The thumbnails' sessions are taken before the upload's own session and before any attachment row: a
    // thumbnail's complete holds its session's lock while it reads its file's rows with shared locks, which the locks
    // this cancel holds on those rows (update locks) let through, so it finishes and this cancel then condemns its row too.
    // The rows and sessions are read last, so they include such a row.
    private const string CancelApplySql = """
        UPDATE dbo.upload_sessions SET state = 2 WHERE @kind = 0 AND thumbnail_of = @id AND state <> 2;
        UPDATE dbo.upload_sessions SET state = 2 WHERE id = @id AND state <> 2;
        IF @kind = 1 AND EXISTS (SELECT 1 FROM dbo.attachments WHERE id = @id)
            UPDATE dbo.attachments SET has_preview = 0
             WHERE id = (SELECT thumbnail_of FROM dbo.attachments WHERE id = @id) AND has_preview = 1 AND message_id IS NULL;
        UPDATE dbo.attachments SET deleted_at = @now WHERE id = @id AND deleted_at IS NULL;
        UPDATE dbo.attachments SET deleted_at = @now WHERE @kind = 0 AND thumbnail_of = @id AND deleted_at IS NULL;
        SELECT id, object_key FROM dbo.attachments
         WHERE id = @id OR (@kind = 0 AND thumbnail_of = @id)
         ORDER BY kind DESC;
        SELECT id FROM dbo.upload_sessions WHERE id = @id OR (@kind = 0 AND thumbnail_of = @id);
        """;

    // Cancel, last step (a short transaction after the objects are gone, under the conversation's lock, T10): a condemned
    // row whose content is deleted goes; a harmful one stays with its content marked gone (K7, as the sweeper and the
    // scan job leave it), but only once it has its file.harmful audit line: a harmful row without one (the process that
    // committed it ended before it wrote it) is left unmarked, so the sweeper's harmful pass meets it, writes the line
    // and then marks it (its objects are gone already, which counts as deleted there).
    private const string FinishCancelRowSql = """
        DELETE FROM dbo.attachments WHERE id = @id AND deleted_at IS NOT NULL AND scan_status <> 2;
        UPDATE dbo.attachments SET content_deleted_at = @now
         WHERE id = @id AND deleted_at IS NOT NULL AND scan_status = 2 AND content_deleted_at IS NULL
           AND EXISTS (SELECT 1 FROM dbo.audit_logs
                        WHERE target_type = N'attachment' AND target_id = @target AND action = N'file.harmful');
        """;

    // A cancelled session whose temporary object is gone, once no row that may still be deleted has its id (its parts go
    // with it). A harmful row does not hold it: that row stays without content.
    private const string FinishCancelSessionSql = """
        DELETE FROM dbo.upload_sessions
         WHERE id = @id AND state = 2
           AND NOT EXISTS (SELECT 1 FROM dbo.attachments WHERE id = @id AND scan_status <> 2);
        """;

    private const string LockConversationSql =
        "SELECT COUNT(*) FROM dbo.conversations WITH (UPDLOCK, ROWLOCK) WHERE id = @conversation;";

    // A file upload whose temporary object the file system refused as infected while it was still being uploaded (the
    // lead's decision on m4-files-av, F3): its attachment row is written at once in its final harmful state, so that the
    // harmful list, the sweeper's harmful pass and every other reader of rows sees it as any harmful file. Under the
    // conversation's lock, then the session's (the cancel's order, T10): only an open session of the caller that has no
    // row yet. The row: what the open declared (name, media type, size, sender, conversation), the final key its id makes
    // (the content never got there; the harmful pass deletes both keys), no stored_at and no message (a send binds only a
    // stored, not harmful row), no SHA-256 (the whole file never existed), scanned now by this node, no preview. A
    // thumbnail the file completed earlier is marked harmful with it, as the verdict writer does. The session and its
    // parts go: the row replaces it. Results: 0 written, 1 no open session of the caller, 2 the row already exists (a
    // complete began meanwhile: the caller ends that row).
    private const string RecordRefusedSql = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @conversation uniqueidentifier, @state tinyint, @kind tinyint, @uploader uniqueidentifier, @held int;
        SELECT @conversation = conversation_id FROM dbo.upload_sessions WHERE id = @id;
        IF @conversation IS NOT NULL
            SELECT @held = COUNT(*) FROM dbo.conversations WITH (UPDLOCK, ROWLOCK) WHERE id = @conversation;
        SELECT @state = state, @kind = kind, @uploader = uploader_id
          FROM dbo.upload_sessions WITH (UPDLOCK, ROWLOCK)
         WHERE id = @id;
        IF EXISTS (SELECT 1 FROM dbo.attachments WHERE id = @id)
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 2);
            RETURN;
        END;
        IF @state IS NULL OR @state <> 0 OR @kind <> 0 OR @uploader <> @user
        BEGIN
            ROLLBACK;
            SELECT CONVERT(tinyint, 1);
            RETURN;
        END;
        INSERT INTO dbo.attachments
            (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key, stored_at, file_name,
             media_type, size_bytes, sha256, scan_status, scan_detail, scanned_at, scanned_by, has_preview, placeholder,
             width, height, created_at, deleted_at, content_deleted_at)
        SELECT id, kind, NULL, conversation_id, uploader_id, NULL, NULL, @object_key, NULL, file_name,
               media_type, size_bytes, NULL, 2, NULL, @now, @node, 0, placeholder,
               width, height, @now, NULL, NULL
          FROM dbo.upload_sessions
         WHERE id = @id;
        UPDATE dbo.attachments
           SET scan_status = 2, scan_detail = NULL, scanned_at = @now, scanned_by = @node
         WHERE thumbnail_of = @id AND scan_status <> 2;
        DELETE FROM dbo.upload_sessions WHERE id = @id;
        COMMIT;
        SELECT CONVERT(tinyint, 0);
        """;

    /// <summary>
    /// Reads upload <paramref name="id"/>: its session and attachment rows (either may be gone: the check job deletes a
    /// completed session), a thumbnail's file, the conversation's archive flag, the recorded digest of
    /// <paramref name="part"/> when given, and with <paramref name="withParts"/> the recorded part numbers.
    /// </summary>
    public Task<UploadRecord?> LoadAsync(Guid id, int? part, bool withParts, CancellationToken cancellationToken) =>
        RunAsync(LoadSql, command =>
        {
            AddId(command, "@id", id);
            command.Parameters.Add("@part", SqlDbType.Int).Value = part.HasValue ? part.Value : DBNull.Value;
            command.Parameters.Add("@with_parts", SqlDbType.Bit).Value = withParts;
        }, async (command, ct) =>
        {
            await using SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            UploadRecord? record = ReadRecord(reader, id);
            if (record is null || !withParts)
            {
                return record;
            }

            var parts = new List<int>();
            if (await reader.NextResultAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    parts.Add(reader.GetInt32(0));
                }
            }

            return record with { RecordedParts = parts };
        }, cancellationToken);

    /// <summary>The open's facts about a file's conversation: null when it does not exist.</summary>
    public Task<(bool Archived, bool Member)?> ReadConversationAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken) =>
        RunAsync(ConversationSql, command =>
        {
            command.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = conversationId;
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        }, async (command, ct) =>
        {
            await using SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false)
                ? (reader.GetBoolean(0), reader.GetBoolean(1))
                : ((bool, bool)?)null;
        }, cancellationToken);

    /// <summary>
    /// Checks the per-user unbound limit and, with <paramref name="insert"/>, writes the session row in the same
    /// transaction. False when the limit would be exceeded.
    /// </summary>
    public Task<bool> TryOpenAsync(NewSession session, bool insert, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        return RunAsync(OpenSql, command =>
        {
            command.Parameters.Add("@lock", SqlDbType.NVarChar, 255).Value = "yanki:upload-open:" + session.UploaderId.ToString("N");
            AddId(command, "@id", session.Id);
            command.Parameters.Add("@kind", SqlDbType.TinyInt).Value = (byte)session.Kind;
            AddId(command, "@thumbnail_of", session.ThumbnailOf);
            command.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = session.ConversationId;
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = session.UploaderId;
            command.Parameters.Add("@file_name", SqlDbType.NVarChar, FileContract.MaxNameLength).Value = session.FileName;
            command.Parameters.Add("@media_type", SqlDbType.VarChar, FileContract.MaxMediaTypeLength).Value = session.MediaType;
            command.Parameters.Add("@size", SqlDbType.BigInt).Value = session.Size;
            command.Parameters.Add("@part_size", SqlDbType.Int).Value = session.PartSize;
            command.Parameters.Add("@part_count", SqlDbType.Int).Value = session.PartCount;
            command.Parameters.Add("@placeholder", SqlDbType.VarChar, FileContract.MaxPlaceholderLength).Value = (object?)session.Placeholder ?? DBNull.Value;
            command.Parameters.Add("@width", SqlDbType.Int).Value = (object?)session.Width ?? DBNull.Value;
            command.Parameters.Add("@height", SqlDbType.Int).Value = (object?)session.Height ?? DBNull.Value;
            AddTime(command, "@now", session.CreatedAt);
            AddTime(command, "@expires", session.ExpiresAt);
            AddTime(command, "@unbound_start", session.CreatedAt - FileContract.UnboundUploadLifetime);
            AddTime(command, "@range_start", session.CreatedAt - FileContract.UnboundUploadLifetime - FileContract.UploadSessionLifetime);
            command.Parameters.Add("@max_count", SqlDbType.Int).Value = FileContract.MaxUnboundUploadsPerUser;
            command.Parameters.Add("@max_bytes", SqlDbType.BigInt).Value = FileContract.MaxUnboundUploadBytesPerUser;
            command.Parameters.Add("@insert", SqlDbType.Bit).Value = insert;
        }, async (command, ct) =>
        {
            byte result = (byte)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            return result switch
            {
                0 => true,
                1 => false,
                _ => throw new DataUnavailableException("The per-user upload lock was not granted in time."),
            };
        }, cancellationToken);
    }

    /// <summary>Removes an open session whose temporary object could not be created (the open answered 503).</summary>
    public Task DeleteOpenSessionAsync(Guid id, CancellationToken cancellationToken) =>
        RunAsync(DeleteOpenSessionSql, command => AddId(command, "@id", id), async (command, ct) =>
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>
    /// Records part <paramref name="part"/> (its bytes are written and flushed). False when nothing was written: the
    /// part is already recorded, or the session is not an open, unexpired session of <paramref name="userId"/>; the
    /// caller reads again to tell which.
    /// </summary>
    public Task<bool> RecordPartAsync(Guid id, Guid userId, int part, int size, byte[] sha256, DateTime now, CancellationToken cancellationToken) =>
        RunAsync(RecordPartSql, command =>
        {
            AddId(command, "@id", id);
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
            command.Parameters.Add("@part", SqlDbType.Int).Value = part;
            command.Parameters.Add("@size", SqlDbType.Int).Value = size;
            command.Parameters.Add("@sha", SqlDbType.Binary, 32).Value = sha256;
            AddTime(command, "@now", now);
        }, async (command, ct) =>
        {
            try
            {
                return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) == 1;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                // Another request recorded the same part at the same moment.
                return false;
            }
        }, cancellationToken);

    /// <summary>The first half of a complete (see <see cref="BeginCompleteSql"/>); with <paramref name="insert"/> false only the checks.</summary>
    public Task<BeginComplete> BeginCompleteAsync(Guid id, Guid userId, string objectKey, DateTime now, bool insert, CancellationToken cancellationToken) =>
        RunAsync(BeginCompleteSql, command =>
        {
            AddId(command, "@id", id);
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
            command.Parameters.Add("@object_key", SqlDbType.VarChar, BlobKeys.MaxLength).Value = objectKey;
            AddTime(command, "@now", now);
            command.Parameters.Add("@insert", SqlDbType.Bit).Value = insert;
        }, async (command, ct) =>
        {
            try
            {
                return (BeginComplete)(byte)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                // UQ (thumbnail_of): another thumbnail of the same file completed at the same moment.
                return BeginComplete.ThumbnailExists;
            }
        }, cancellationToken);

    /// <summary>
    /// Writes the attachment row of a file upload refused as infected at a part, in its final harmful state (see
    /// <c>RecordRefusedSql</c>). The caller then ends it as every harmful file ends (audit line, events, content).
    /// </summary>
    public Task<RecordRefused> RecordRefusedAsync(Guid id, Guid userId, string objectKey, string nodeId, DateTime now, CancellationToken cancellationToken) =>
        RunAsync(RecordRefusedSql, command =>
        {
            AddId(command, "@id", id);
            command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
            command.Parameters.Add("@object_key", SqlDbType.VarChar, BlobKeys.MaxLength).Value = objectKey;
            command.Parameters.Add("@node", SqlDbType.NVarChar, 128).Value = nodeId;
            AddTime(command, "@now", now);
        }, async (command, ct) => (RecordRefused)(byte)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!, cancellationToken);

    /// <summary>Records that the move to the final key is done (the second half of a complete). Repeatable.</summary>
    public Task MarkStoredAsync(Guid id, DateTime now, CancellationToken cancellationToken) =>
        RunAsync(MarkStoredSql, command =>
        {
            AddId(command, "@id", id);
            AddTime(command, "@now", now);
        }, async (command, ct) =>
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>
    /// The SQL half of a cancel, in one transaction: the checks under the locks, then the sessions marked cancelled and
    /// the completed rows condemned. Returns the refusal, and on success what the caller removes from the share
    /// afterwards (every row of the upload, thumbnails first, and every session).
    /// </summary>
    public Task<CancelPlan> CancelAsync(Guid id, Guid userId, DateTime now, CancellationToken cancellationToken) =>
        RunWithConnectionAsync(async (connection, ct) =>
        {
            await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            byte status;
            byte kind;
            Guid conversation = Guid.Empty;
            await using (var check = new SqlCommand(CancelCheckSql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds })
            {
                AddId(check, "@id", id);
                check.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
                await using SqlDataReader reader = await check.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await reader.ReadAsync(ct).ConfigureAwait(false);
                status = reader.GetByte(0);
                kind = await reader.IsDBNullAsync(1, ct).ConfigureAwait(false) ? (byte)0 : reader.GetByte(1);
                if (status == 0)
                {
                    conversation = reader.GetGuid(2);
                }
            }

            if (status != 0)
            {
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                return new CancelPlan(status == 1 ? UploadRefusal.NotFound : UploadRefusal.Conflict, Guid.Empty, [], []);
            }

            var rows = new List<CancelledRow>();
            var sessions = new List<Guid>();
            await using (var apply = new SqlCommand(CancelApplySql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds })
            {
                AddId(apply, "@id", id);
                apply.Parameters.Add("@kind", SqlDbType.TinyInt).Value = kind;
                AddTime(apply, "@now", now);
                await using SqlDataReader reader = await apply.ExecuteReaderAsync(ct).ConfigureAwait(false);

                // The updates come first and return no result set; the two reads follow.
                while (reader.FieldCount == 0 && await reader.NextResultAsync(ct).ConfigureAwait(false))
                {
                }

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add(new CancelledRow(MessageIdStorage.FromBytes((byte[])reader.GetValue(0)), reader.GetString(1)));
                }

                await reader.NextResultAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    sessions.Add(MessageIdStorage.FromBytes((byte[])reader.GetValue(0)));
                }
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new CancelPlan(UploadRefusal.None, conversation, rows, sessions);
        }, cancellationToken);

    /// <summary>
    /// The last step of a cancel, after the share's objects are gone: in one short transaction under the conversation's
    /// lock, the condemned <paramref name="rows"/> whose content is deleted (a harmful one keeps its row, its content
    /// marked gone once its audit line exists), then the cancelled <paramref name="sessions"/> whose temporary object is deleted.
    /// </summary>
    public Task FinishCancelAsync(Guid conversationId, IReadOnlyList<Guid> rows, IReadOnlyList<Guid> sessions, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(sessions);
        return RunWithConnectionAsync(async (connection, ct) =>
        {
            await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            await using (var hold = new SqlCommand(LockConversationSql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds })
            {
                hold.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = conversationId;
                await hold.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }

            foreach (Guid row in rows)
            {
                await using var command = new SqlCommand(FinishCancelRowSql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds };
                AddId(command, "@id", row);
                AddTime(command, "@now", now);
                command.Parameters.Add("@target", SqlDbType.NVarChar, 128).Value = row.ToString("D", System.Globalization.CultureInfo.InvariantCulture);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (Guid session in sessions)
            {
                await using var command = new SqlCommand(FinishCancelSessionSql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds };
                AddId(command, "@id", session);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    private static UploadRecord? ReadRecord(SqlDataReader reader, Guid id)
    {
        bool hasSession = !reader.IsDBNull(0);
        bool hasAttachment = !reader.IsDBNull(14);
        if (!hasSession && !hasAttachment)
        {
            return null;
        }

        // Fields fixed at open are the same in both rows; the session's are read while it exists.
        var record = new UploadRecord
        {
            Id = id,
            Kind = (AttachmentKind)reader.GetByte(hasSession ? 0 : 15),
            ThumbnailOf = ReadId(reader, hasSession ? 1 : 16),
            ConversationId = reader.GetGuid(hasSession ? 2 : 17),
            UploaderId = reader.GetGuid(hasSession ? 3 : 18),
            SessionState = hasSession ? (UploadSessionState)reader.GetByte(4) : null,
            FileName = reader.GetString(hasSession ? 5 : 21),
            MediaType = reader.GetString(hasSession ? 6 : 22),
            Size = reader.GetInt64(hasSession ? 7 : 23),
            PartSize = hasSession ? reader.GetInt32(8) : FileContract.PartBytes,
            Placeholder = ReadString(reader, hasSession ? 10 : 26),
            Width = ReadInt(reader, hasSession ? 11 : 27),
            Height = ReadInt(reader, hasSession ? 12 : 28),
            SessionExpiresAt = hasSession ? Utc(reader.GetDateTime(13)) : null,
            ConversationArchived = !reader.IsDBNull(37) && reader.GetBoolean(37),
            RecordedPartSha256 = reader.IsDBNull(38) ? null : (byte[])reader.GetValue(38),
        };

        if (hasAttachment)
        {
            record = record with
            {
                Attachment = new AttachmentRecord(
                    MessageId: ReadId(reader, 19),
                    StoredAt: ReadTime(reader, 20),
                    ScanStatus: (ScanStatus)reader.GetByte(24),
                    HasPreview: reader.GetBoolean(25),
                    CreatedAt: Utc(reader.GetDateTime(29)),
                    DeletedAt: ReadTime(reader, 30),
                    ContentDeletedAt: ReadTime(reader, 39)),
            };
        }

        if (!reader.IsDBNull(31))
        {
            record = record with
            {
                FileAttachment = new AttachmentRecord(
                    MessageId: ReadId(reader, 32),
                    StoredAt: null,
                    ScanStatus: ScanStatus.Pending,
                    HasPreview: false,
                    CreatedAt: Utc(reader.GetDateTime(33)),
                    DeletedAt: ReadTime(reader, 34)),
            };
        }

        if (!reader.IsDBNull(35))
        {
            record = record with { FileSession = ((UploadSessionState)reader.GetByte(35), Utc(reader.GetDateTime(36))) };
        }

        return record;
    }

    private static Guid? ReadId(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : MessageIdStorage.FromBytes((byte[])reader.GetValue(ordinal));

    private static string? ReadString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static int? ReadInt(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

    private static DateTime? ReadTime(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : Utc(reader.GetDateTime(ordinal));

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static void AddId(SqlCommand command, string name, Guid? id)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.Binary, 16);
        parameter.Value = id.HasValue ? MessageIdStorage.ToBytes(id.Value) : DBNull.Value;
    }

    private static void AddTime(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }

    private Task<T> RunAsync<T>(string sql, Action<SqlCommand> parameters, Func<SqlCommand, CancellationToken, Task<T>> body, CancellationToken cancellationToken) =>
        RunWithConnectionAsync(async (connection, ct) =>
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
            parameters(command);
            return await body(command, ct).ConfigureAwait(false);
        }, cancellationToken);

    private async Task<T> RunWithConnectionAsync<T>(Func<SqlConnection, CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        try
        {
            await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
            return await body(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsDataFailure(ex, cancellationToken))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
    }

    /// <summary>
    /// True for a SQL failure after which the same request can succeed: a transient <see cref="SqlException"/>, or the
    /// pool's exhaustion (raised as <see cref="InvalidOperationException"/>), unless the request was cancelled. The
    /// upload path maps these to <see cref="DataUnavailableException"/> (503), also for SQL it reaches through other
    /// classes (the job queue, the policy reader).
    /// </summary>
    internal static bool IsDataFailure(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && exception switch
        {
            SqlException sql => IsTransient(sql),
            ObjectDisposedException => false,
            InvalidOperationException => true,
            _ => false,
        };

    private static bool IsTransient(SqlException exception)
    {
        if (exception.Class >= 20)
        {
            return true;
        }

        foreach (SqlError error in exception.Errors)
        {
            if (TransientNumbers.Contains(error.Number))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>What <see cref="UploadStore.RecordRefusedAsync"/> did.</summary>
public enum RecordRefused : byte
{
    /// <summary>The harmful row was written and the session removed.</summary>
    Written = 0,

    /// <summary>No open file session of the caller (cancelled, expired and fenced, or not a file).</summary>
    NoOpenSession = 1,

    /// <summary>The attachment row already exists: a complete began meanwhile.</summary>
    RowExists = 2,
}

/// <summary>The outcome of <see cref="UploadStore.BeginCompleteAsync"/>.</summary>
public enum BeginComplete : byte
{
    /// <summary>The attachment row was written (or, checks only, would be).</summary>
    Started = 0,

    /// <summary>No such open session of the caller.</summary>
    NotFound = 1,

    /// <summary>The session expired.</summary>
    Expired = 2,

    /// <summary>A part is not recorded, or the recorded sizes do not add up to the declared size.</summary>
    PartsMissing = 3,

    /// <summary>The file already has a completed thumbnail.</summary>
    ThumbnailExists = 4,

    /// <summary>The attachment row already exists (an earlier complete).</summary>
    AlreadyStarted = 5,
}

/// <summary>A session row to write at open.</summary>
public sealed record NewSession(
    Guid Id,
    AttachmentKind Kind,
    Guid? ThumbnailOf,
    Guid ConversationId,
    Guid UploaderId,
    string FileName,
    string MediaType,
    long Size,
    int PartSize,
    int PartCount,
    string? Placeholder,
    int? Width,
    int? Height,
    DateTime CreatedAt,
    DateTime ExpiresAt)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"NewSession {{ Id = {Id}, Size = {Size} }}";
}

/// <summary>An upload as SQL holds it: the session row, the attachment row, or both (see <see cref="UploadStore.LoadAsync"/>).</summary>
public sealed record UploadRecord
{
    public Guid Id { get; init; }

    public AttachmentKind Kind { get; init; }

    public Guid? ThumbnailOf { get; init; }

    public Guid ConversationId { get; init; }

    public Guid UploaderId { get; init; }

    /// <summary>The session's state; null once the check job deleted the completed session.</summary>
    public UploadSessionState? SessionState { get; init; }

    /// <summary>Empty for a thumbnail.</summary>
    public string FileName { get; init; } = string.Empty;

    public string MediaType { get; init; } = string.Empty;

    public long Size { get; init; }

    public int PartSize { get; init; }

    /// <summary>Number of parts of this upload.</summary>
    public int PartCount => (int)((Size + PartSize - 1) / PartSize);

    public string? Placeholder { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    /// <summary>The session's 24 hours; null once the session is gone.</summary>
    public DateTime? SessionExpiresAt { get; init; }

    /// <summary>The conversation is archived.</summary>
    public bool ConversationArchived { get; init; }

    /// <summary>The recorded digest of the part asked for, or null.</summary>
    public byte[]? RecordedPartSha256 { get; init; }

    /// <summary>The recorded part numbers, ascending, when asked for and the session exists.</summary>
    public IReadOnlyList<int>? RecordedParts { get; init; }

    /// <summary>The attachment row (a complete started).</summary>
    public AttachmentRecord? Attachment { get; init; }

    /// <summary>For a thumbnail: its file's attachment row, when the file completed.</summary>
    public AttachmentRecord? FileAttachment { get; init; }

    /// <summary>For a thumbnail: its file's session, while it exists.</summary>
    public (UploadSessionState State, DateTime ExpiresAt)? FileSession { get; init; }

    /// <summary>Never the name.</summary>
    public override string ToString() => $"UploadRecord {{ Id = {Id}, Size = {Size}, SessionState = {SessionState} }}";
}

/// <summary>The parts of an <c>attachments</c> row the upload path reads.</summary>
/// <remarks><c>ContentDeletedAt</c>: when the row's content left the share (harmful, or gone from a reachable share); always
/// null for a file's row read beside its thumbnail.</remarks>
public sealed record AttachmentRecord(
    Guid? MessageId,
    DateTime? StoredAt,
    ScanStatus ScanStatus,
    bool HasPreview,
    DateTime CreatedAt,
    DateTime? DeletedAt,
    DateTime? ContentDeletedAt = null);

/// <summary>
/// What a cancel removes from the share after its transaction: the upload's condemned rows (thumbnails first) and its
/// cancelled sessions, with the conversation whose lock the last step takes.
/// </summary>
public sealed record CancelPlan(UploadRefusal Refusal, Guid ConversationId, IReadOnlyList<CancelledRow> Rows, IReadOnlyList<Guid> Sessions);

/// <summary>A condemned attachment row of a cancel: its id and the final key the database recorded.</summary>
public sealed record CancelledRow(Guid Id, string ObjectKey);
