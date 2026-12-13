using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;
using Yanki.Data.Modeling;

namespace Yanki.Files.Sweeping;

/// <summary>An upload session past its expiry, as the sweeper reads it.</summary>
/// <param name="Id">The session id (= the attachment id once completed).</param>
/// <param name="Kind">File or thumbnail.</param>
/// <param name="State">Open, completed or cancelled.</param>
/// <param name="ExpiresAt">Its expiry (the keyset's first column).</param>
/// <param name="AttachmentExists">An attachment row with the session's id exists.</param>
/// <param name="AttachmentPending">That row is still <see cref="ScanStatus.Pending"/> (its check job has not written a result).</param>
public sealed record ExpiredUploadSession(
    Guid Id,
    AttachmentKind Kind,
    UploadSessionState State,
    DateTime ExpiresAt,
    bool AttachmentExists,
    bool AttachmentPending);

/// <summary>A cancelled upload session not yet past its expiry, as the sweeper reads it.</summary>
/// <param name="Id">The session id (the keyset's column).</param>
/// <param name="Kind">File or thumbnail.</param>
public sealed record CancelledUploadSession(Guid Id, AttachmentKind Kind);

/// <summary>An attachment row one of the sweeper's passes looks at; every key it deletes comes from here.</summary>
/// <param name="Id">The attachment id (= its upload session id).</param>
/// <param name="Kind">File or thumbnail.</param>
/// <param name="ConversationId">Its conversation: the lock taken before the row is written (T10's lock order).</param>
/// <param name="ObjectKey">The final key the database recorded.</param>
/// <param name="ScanStatus">Its scan state.</param>
/// <param name="StoredAt">When the move to <paramref name="ObjectKey"/> was confirmed; null when not known.</param>
/// <param name="DeletedAt">When the row was condemned; null when it is not.</param>
/// <param name="OrderAt">The keyset's time column of the pass that read it.</param>
public sealed record SweepAttachment(
    Guid Id,
    AttachmentKind Kind,
    Guid ConversationId,
    string ObjectKey,
    ScanStatus ScanStatus,
    DateTime? StoredAt,
    DateTime? DeletedAt,
    DateTime OrderAt);

/// <summary>A keyset position: the last row a batch returned (time column, then id).</summary>
/// <param name="At">The time column.</param>
/// <param name="Id">The id.</param>
public readonly record struct SweepCursor(DateTime At, Guid Id)
{
    /// <summary>Before every row.</summary>
    public static SweepCursor Start { get; } = new(DateTime.MinValue, Guid.Empty);
}

/// <summary>
/// The sweeper's SQL (m4-files-sweeper; docs/data-model.md "Dosyalar (M4)"). Reads are bounded batches on the filtered
/// index each pass names, in keyset order; every write is a short statement or a short transaction that locks the
/// conversation row before the attachment row (T10) and re-checks the condition that made the row a candidate (the fence),
/// so a row that changed since the read (bound, completed, already removed) is left alone. Nothing here touches the share,
/// and no transaction is open while the sweeper does.
/// </summary>
public sealed class FileSweepStore(SqlConnectionSource connections)
{
    /// <summary>Most ids or keys one look-up statement takes (padded to this size so one plan serves every batch).</summary>
    public const int LookupBatch = 500;

    private const string AttachmentColumns =
        "a.id, a.kind, a.conversation_id, a.object_key, a.scan_status, a.stored_at, a.deleted_at";

    private const string ReadExpiredSessionsSql = """
        SELECT TOP (@limit) s.id, s.kind, s.state, s.expires_at,
               CASE WHEN a.id IS NULL THEN 0 ELSE 1 END,
               CASE WHEN a.scan_status = 0 THEN 1 ELSE 0 END
          FROM dbo.upload_sessions AS s
          LEFT JOIN dbo.attachments AS a ON a.id = s.id
         WHERE s.expires_at < @cutoff
           AND (s.expires_at > @afterAt OR (s.expires_at = @afterAt AND s.id > @afterId))
         ORDER BY s.expires_at, s.id;
        """;

    // Cancelled sessions not yet past the expired read's cutoff (m4-share-outage-polish, the lead's decision 3): a cancel
    // that could not remove its content (the share unavailable at that moment, a writer still holding the object, the
    // node stopping) leaves its session cancelled, and the sessions pass takes it at its next run instead of at its expiry.
    // A cancelled session stays cancelled (no statement turns state 2 back, and a complete needs an open one), so neither a
    // fence nor an age is needed. upload_sessions has no index on state, so the read walks the clustered key from @from:
    // ids are UUIDv7 stored big-endian (time-ordered); @from is the larger of the id-time of the oldest session that can
    // still be before its expiry (older ones are the expired read's) and the id just after the page cursor (SeekFrom). One
    // lower bound, so the seek starts there: with two (the floor and the cursor) the plan seeks on one and filters on the
    // other, and every page after the first read again from the floor.
    private const string ReadCancelledSessionsSql = """
        SELECT TOP (@limit) s.id, s.kind
          FROM dbo.upload_sessions AS s
         WHERE s.id >= @from AND s.state = 2 AND s.expires_at >= @cutoff
         ORDER BY s.id;
        """;

    // The fence of an open or cancelled session: once it reads cancelled, a complete (which needs an open session) can no
    // longer turn it into an attachment, so its temporary object is nobody's.
    private const string FenceSessionSql = """
        UPDATE dbo.upload_sessions SET state = 2
         WHERE id = @id AND state IN (0, 2) AND expires_at < @cutoff;
        SELECT @@ROWCOUNT;
        """;

    private const string DeleteFencedSessionSql = """
        DELETE FROM dbo.upload_sessions WHERE id = @id AND state = 2;
        """;

    private const string DeleteCompletedSessionSql = """
        DELETE FROM dbo.upload_sessions
         WHERE id = @id AND state = 1 AND expires_at < @cutoff
           AND NOT EXISTS (SELECT 1 FROM dbo.attachments WHERE id = @id AND scan_status = 0);
        SELECT @@ROWCOUNT;
        """;

    private const string ReadThumbnailsSql = $"""
        SELECT {AttachmentColumns}, a.created_at
          FROM dbo.attachments AS a
         WHERE a.thumbnail_of = @file;
        """;

    private const string AttachmentExistsSql = """
        SELECT COUNT(*) FROM dbo.attachments WHERE id = @id;
        """;

    private const string ReadUnboundSql = $"""
        SELECT TOP (@limit) {AttachmentColumns}, a.created_at
          FROM dbo.attachments AS a
         WHERE a.message_id IS NULL AND a.kind = 0 AND a.created_at < @cutoff
           AND a.deleted_at IS NULL AND a.scan_status <> 2
           AND (a.created_at > @afterAt OR (a.created_at = @afterAt AND a.id > @afterId))
         ORDER BY a.created_at, a.id;
        """;

    // A bind before the condemnation makes it fail (message_id is no longer NULL). A bind after it is refused only if the
    // send's binding rule also requires deleted_at IS NULL; with the 1 h clock margin that bind needs a node more than an
    // hour behind this one. That rule belongs to the message path; this statement depends on it.
    private const string CondemnUnboundSql = """
        UPDATE dbo.attachments SET deleted_at = @now
         WHERE id = @id AND message_id IS NULL AND kind = 0 AND deleted_at IS NULL AND scan_status <> 2
           AND created_at < @cutoff;
        SELECT @@ROWCOUNT;
        """;

    // The grace is for rows bound to a message only (a restored older backup brings the message back, and its file must
    // still be there); a condemned row no message bound (a cancelled upload, an unbound file past its lifetime, their
    // thumbnails) goes at the next pass. IX (deleted_at) gives the condemned rows in order; message_id is one lookup each.
    private const string ReadCondemnedSql = $"""
        SELECT TOP (@limit) {AttachmentColumns}, a.deleted_at
          FROM dbo.attachments AS a
         WHERE a.deleted_at IS NOT NULL AND (a.deleted_at <= @cutoff OR a.message_id IS NULL) AND a.scan_status <> 2
           AND (a.deleted_at > @afterAt OR (a.deleted_at = @afterAt AND a.id > @afterId))
         ORDER BY a.deleted_at, a.id;
        """;

    private const string ReadHarmfulSql = $"""
        SELECT TOP (@limit) {AttachmentColumns}, a.created_at
          FROM dbo.attachments AS a
         WHERE a.scan_status = 2 AND a.content_deleted_at IS NULL
           AND (a.created_at > @afterAt OR (a.created_at = @afterAt AND a.id > @afterId))
         ORDER BY a.created_at, a.id;
        """;

    // The thumbnails of harmful files whose content is not marked gone: the verdict deletes a harmful file's thumbnail too
    // (docs/protocol.md "Küçük resim"), and once the file's own content is marked gone ReadHarmfulSql no longer names it.
    // Harmful rows are few and stay (K7): one range of IX_attachments_by_state, one seek each on UQ (thumbnail_of).
    private const string ReadHarmfulThumbnailsSql = $"""
        SELECT TOP (@limit) {AttachmentColumns}, a.created_at
          FROM dbo.attachments AS f
          JOIN dbo.attachments AS a ON a.thumbnail_of = f.id
         WHERE f.scan_status = 2 AND f.kind = 0
           AND a.content_deleted_at IS NULL AND a.scan_status <> 2
           AND (a.created_at > @afterAt OR (a.created_at = @afterAt AND a.id > @afterId))
         ORDER BY a.created_at, a.id;
        """;

    private const string ReadUnstoredSql = $"""
        SELECT TOP (@limit) {AttachmentColumns}, a.created_at
          FROM dbo.attachments AS a
         WHERE a.stored_at IS NULL AND a.created_at < @cutoff AND a.deleted_at IS NULL AND a.content_deleted_at IS NULL
           AND a.scan_status <> 2
           AND (a.created_at > @afterAt OR (a.created_at = @afterAt AND a.id > @afterId))
         ORDER BY a.created_at, a.id;
        """;

    private const string LockConversationSql = """
        SELECT COUNT(*) FROM dbo.conversations WITH (UPDLOCK, ROWLOCK) WHERE id = @conversation;
        """;

    // A condemned row goes only while it is still condemned; a harmful row is never deleted (K7: it stays, its content goes).
    private const string DeleteCondemnedSql = """
        DELETE FROM dbo.attachments WHERE id = @id AND deleted_at IS NOT NULL AND scan_status <> 2;
        SELECT @@ROWCOUNT;
        """;

    // The thumbnails of a removed file (or of a file session that expired before its file completed) follow it; a harmful
    // thumbnail keeps its row with the content marked gone, but only once it has its file.harmful audit line: one without
    // it (the process that committed its verdict ended before the line) is left unmarked, so the harmful pass meets it,
    // writes the line and then marks it (its objects are gone already, which counts as deleted there), as the cancel does.
    private const string DeleteThumbnailSql = """
        DELETE FROM dbo.attachments WHERE id = @id AND thumbnail_of = @file AND scan_status <> 2;
        UPDATE dbo.attachments SET content_deleted_at = @now
         WHERE id = @id AND thumbnail_of = @file AND scan_status = 2 AND content_deleted_at IS NULL
           AND EXISTS (SELECT 1 FROM dbo.audit_logs
                        WHERE target_type = N'attachment' AND target_id = @target AND action = N'file.harmful');
        """;

    private const string MarkContentDeletedSql = """
        UPDATE dbo.attachments SET content_deleted_at = @now
         WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NULL;
        SELECT @@ROWCOUNT;
        """;

    private const string MarkHarmfulThumbnailContentDeletedSql = """
        UPDATE dbo.attachments SET content_deleted_at = @now
         WHERE id = @id AND kind = 1 AND content_deleted_at IS NULL
           AND thumbnail_of IN (SELECT id FROM dbo.attachments WHERE scan_status = 2 AND kind = 0);
        SELECT @@ROWCOUNT;
        """;

    private const string MarkStoredSql = """
        UPDATE dbo.attachments SET stored_at = @now
         WHERE id = @id AND stored_at IS NULL AND deleted_at IS NULL;
        SELECT @@ROWCOUNT;
        """;

    /// <summary>Upload sessions whose expiry is before <paramref name="cutoff"/>, after <paramref name="after"/>, oldest first (<c>IX (expires_at)</c>).</summary>
    public async Task<IReadOnlyList<ExpiredUploadSession>> ReadExpiredSessionsAsync(
        DateTime cutoff, SweepCursor after, int limit, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(ReadExpiredSessionsSql, connection);
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        AddTime(command, "@cutoff", cutoff);
        AddCursor(command, after);

        var sessions = new List<ExpiredUploadSession>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(new ExpiredUploadSession(
                ReadId(reader, 0),
                (AttachmentKind)reader.GetByte(1),
                (UploadSessionState)reader.GetByte(2),
                Utc(reader.GetDateTime(3)),
                reader.GetInt32(4) == 1,
                reader.GetInt32(5) == 1));
        }

        return sessions;
    }

    /// <summary>The statement of <see cref="ReadCancelledSessionsAsync"/> (its plan is pinned by a test).</summary>
    internal static string ReadCancelledSessionsStatement => ReadCancelledSessionsSql;

    /// <summary>
    /// Cancelled sessions whose expiry is at or after <paramref name="cutoff"/> (the expired read takes the others), opened
    /// at or after <paramref name="openedFrom"/> by their id's time, after <paramref name="after"/> (by id), in id order:
    /// one range seek of the clustered key from <see cref="SeekFrom"/>.
    /// </summary>
    public async Task<IReadOnlyList<CancelledUploadSession>> ReadCancelledSessionsAsync(
        DateTime cutoff, DateTime openedFrom, SweepCursor after, int limit, CancellationToken cancellationToken)
    {
        byte[]? from = SeekFrom(openedFrom, after.Id);
        if (from is null)
        {
            return [];
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(ReadCancelledSessionsSql, connection);
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        AddTime(command, "@cutoff", cutoff);
        command.Parameters.Add("@from", SqlDbType.Binary, 16).Value = from;

        var sessions = new List<CancelledUploadSession>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(new CancelledUploadSession(ReadId(reader, 0), (AttachmentKind)reader.GetByte(1)));
        }

        return sessions;
    }

    /// <summary>
    /// The one lower bound (inclusive, stored bytes) of the cancelled read's seek: the larger of <see cref="IdFloor"/> of
    /// <paramref name="openedFrom"/> and the stored id just after <paramref name="afterId"/> (the page cursor; the empty id
    /// on the first page). Null when no id follows <paramref name="afterId"/>.
    /// </summary>
    internal static byte[]? SeekFrom(DateTime openedFrom, Guid afterId)
    {
        byte[] floor = IdFloor(openedFrom);
        byte[] next = MessageIdStorage.ToBytes(afterId);
        int i = next.Length - 1;
        while (i >= 0 && ++next[i] == 0)
        {
            i--;
        }

        if (i < 0)
        {
            return null; // afterId was the largest id; its successor wrapped to zeros.
        }

        return next.AsSpan().SequenceCompareTo(floor) > 0 ? next : floor;
    }

    /// <summary>
    /// The smallest stored id (RFC 9562 byte order, as <see cref="MessageIdStorage"/> keeps it) of a UUIDv7 made at or after
    /// <paramref name="time"/>: its 48-bit millisecond timestamp, then zeros.
    /// </summary>
    internal static byte[] IdFloor(DateTime time)
    {
        long ms = Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)).ToUnixTimeMilliseconds());
        byte[] bytes = new byte[16];
        for (int i = 0; i < 6; i++)
        {
            bytes[i] = (byte)(ms >> (8 * (5 - i)));
        }

        return bytes;
    }

    /// <summary>
    /// Fences an open or cancelled session that expired before <paramref name="cutoff"/>: marks it cancelled, so no
    /// complete can still make it an attachment. False when it is completed, gone, or not expired by that cutoff.
    /// </summary>
    public async Task<bool> FenceExpiredSessionAsync(Guid sessionId, DateTime cutoff, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(FenceSessionSql, connection);
        AddId(command, "@id", sessionId);
        AddTime(command, "@cutoff", cutoff);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>Deletes a fenced (cancelled) session and its parts.</summary>
    public async Task DeleteFencedSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(DeleteFencedSessionSql, connection);
        AddId(command, "@id", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a completed session (and its parts) that expired before <paramref name="cutoff"/> once its attachment's
    /// check has written a result or the attachment is gone. False when the check is still to run.
    /// </summary>
    public async Task<bool> DeleteCompletedSessionAsync(Guid sessionId, DateTime cutoff, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(DeleteCompletedSessionSql, connection);
        AddId(command, "@id", sessionId);
        AddTime(command, "@cutoff", cutoff);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>True when an attachment row with <paramref name="id"/> exists.</summary>
    public async Task<bool> AttachmentExistsAsync(Guid id, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(AttachmentExistsSql, connection);
        AddId(command, "@id", id);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>The thumbnail rows of file <paramref name="fileId"/> (<c>UQ (thumbnail_of)</c>: at most one).</summary>
    public async Task<IReadOnlyList<SweepAttachment>> ReadThumbnailsAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(ReadThumbnailsSql, connection);
        AddId(command, "@file", fileId);
        return await ReadAttachmentsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Completed files no message bound, created before <paramref name="cutoff"/>, not condemned and not harmful (<c>IX_attachments_unbound</c>).</summary>
    public Task<IReadOnlyList<SweepAttachment>> ReadUnboundAsync(
        DateTime cutoff, SweepCursor after, int limit, CancellationToken cancellationToken) =>
        ReadPageAsync(ReadUnboundSql, cutoff, after, limit, cancellationToken);

    /// <summary>
    /// Condemned rows, not harmful (<c>IX (deleted_at)</c>): those bound to a message when condemned at or before
    /// <paramref name="cutoff"/> (the grace), those no message bound whenever they were condemned.
    /// </summary>
    public Task<IReadOnlyList<SweepAttachment>> ReadCondemnedAsync(
        DateTime cutoff, SweepCursor after, int limit, CancellationToken cancellationToken) =>
        ReadPageAsync(ReadCondemnedSql, cutoff, after, limit, cancellationToken);

    /// <summary>Harmful rows whose content is not marked deleted (<c>IX_attachments_by_state</c>).</summary>
    public Task<IReadOnlyList<SweepAttachment>> ReadHarmfulAsync(SweepCursor after, int limit, CancellationToken cancellationToken) =>
        ReadPageAsync(ReadHarmfulSql, cutoff: null, after, limit, cancellationToken);

    /// <summary>Thumbnails of harmful files whose content is not marked deleted (<c>IX_attachments_by_state</c>, <c>UQ (thumbnail_of)</c>).</summary>
    public Task<IReadOnlyList<SweepAttachment>> ReadHarmfulThumbnailsAsync(SweepCursor after, int limit, CancellationToken cancellationToken) =>
        ReadPageAsync(ReadHarmfulThumbnailsSql, cutoff: null, after, limit, cancellationToken);

    /// <summary>
    /// Rows whose move is not known to be done, created before <paramref name="cutoff"/>, not condemned and not harmful
    /// (<c>IX_attachments_unstored</c>; a harmful row's content, at either key, is the harmful pass's: it is never moved).
    /// </summary>
    public Task<IReadOnlyList<SweepAttachment>> ReadUnstoredAsync(
        DateTime cutoff, SweepCursor after, int limit, CancellationToken cancellationToken) =>
        ReadPageAsync(ReadUnstoredSql, cutoff, after, limit, cancellationToken);

    /// <summary>
    /// Condemns an unbound file past its lifetime (<c>deleted_at</c>), under its conversation's lock, only while it is
    /// still unbound, not condemned, not harmful and created before <paramref name="cutoff"/>. False when it changed
    /// (bound meanwhile, or another sweeper took it): then nothing of it may be deleted.
    /// </summary>
    public Task<bool> CondemnUnboundAsync(SweepAttachment file, DateTime cutoff, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        return InConversationAsync(file.ConversationId, async (connection, transaction) =>
        {
            await using SqlCommand command = Command(CondemnUnboundSql, connection, transaction);
            AddId(command, "@id", file.Id);
            AddTime(command, "@cutoff", cutoff);
            AddTime(command, "@now", now);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
        }, cancellationToken);
    }

    /// <summary>
    /// Deletes a condemned row and its thumbnails' rows, under the conversation's lock, after their content is gone. The
    /// row goes only while it is still condemned and not harmful; harmful thumbnails keep their row (content marked gone once
    /// their audit line exists; without it the harmful pass writes the line and then marks it).
    /// </summary>
    /// <returns>True when the row was deleted.</returns>
    public Task<bool> DeleteCondemnedAsync(
        SweepAttachment file, IReadOnlyList<SweepAttachment> thumbnails, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(thumbnails);
        return InConversationAsync(file.ConversationId, async (connection, transaction) =>
        {
            await DeleteThumbnailRowsAsync(connection, transaction, file.Id, thumbnails, now, cancellationToken).ConfigureAwait(false);
            await using SqlCommand command = Command(DeleteCondemnedSql, connection, transaction);
            AddId(command, "@id", file.Id);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
        }, cancellationToken);
    }

    /// <summary>
    /// Deletes the thumbnail rows of a file that never completed (its session expired), under their conversation's lock,
    /// after their content is gone.
    /// </summary>
    public async Task DeleteOrphanThumbnailsAsync(
        Guid fileId, IReadOnlyList<SweepAttachment> thumbnails, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(thumbnails);
        foreach (SweepAttachment thumbnail in thumbnails)
        {
            await InConversationAsync(thumbnail.ConversationId, async (connection, transaction) =>
            {
                await DeleteThumbnailRowsAsync(connection, transaction, fileId, [thumbnail], now, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Marks a harmful row's content deleted (K7), under its conversation's lock. False when it already was.</summary>
    public Task<bool> MarkContentDeletedAsync(SweepAttachment file, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        return InConversationAsync(file.ConversationId, async (connection, transaction) =>
        {
            await using SqlCommand command = Command(MarkContentDeletedSql, connection, transaction);
            AddId(command, "@id", file.Id);
            AddTime(command, "@now", now);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
        }, cancellationToken);
    }

    /// <summary>
    /// Marks the content of a harmful file's thumbnail deleted, under its conversation's lock, while its file is still
    /// harmful. False when it already was.
    /// </summary>
    public Task<bool> MarkHarmfulThumbnailContentDeletedAsync(SweepAttachment thumbnail, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(thumbnail);
        return InConversationAsync(thumbnail.ConversationId, async (connection, transaction) =>
        {
            await using SqlCommand command = Command(MarkHarmfulThumbnailContentDeletedSql, connection, transaction);
            AddId(command, "@id", thumbnail.Id);
            AddTime(command, "@now", now);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
        }, cancellationToken);
    }

    /// <summary>Records that a row's move is done (<c>stored_at</c>), under its conversation's lock, unless it was condemned meanwhile.</summary>
    public Task<bool> MarkStoredAsync(SweepAttachment file, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        return InConversationAsync(file.ConversationId, async (connection, transaction) =>
        {
            await using SqlCommand command = Command(MarkStoredSql, connection, transaction);
            AddId(command, "@id", file.Id);
            AddTime(command, "@now", now);
            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) == 1;
        }, cancellationToken);
    }

    /// <summary>
    /// Of <paramref name="ids"/> (at most <see cref="LookupBatch"/>), those an upload session or an attachment row names.
    /// </summary>
    public async Task<HashSet<Guid>> ReadKnownIdsAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var known = new HashSet<Guid>();
        if (ids.Count == 0)
        {
            return known;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(ids.Count, LookupBatch);
        string list = ParameterList("@i");
        string sql = $"""
            SELECT id FROM dbo.upload_sessions WHERE id IN ({list})
            UNION
            SELECT id FROM dbo.attachments WHERE id IN ({list});
            """;
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(sql, connection);
        for (int i = 0; i < LookupBatch; i++)
        {
            AddId(command, "@i" + i.ToString(CultureInfo.InvariantCulture), ids[Math.Min(i, ids.Count - 1)]);
        }

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            known.Add(ReadId(reader, 0));
        }

        return known;
    }

    /// <summary>Of <paramref name="keys"/> (at most <see cref="LookupBatch"/>), those an attachment row records (<c>UQ (object_key)</c>).</summary>
    public async Task<HashSet<string>> ReadKnownKeysAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (keys.Count == 0)
        {
            return known;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(keys.Count, LookupBatch);
        string sql = $"SELECT object_key FROM dbo.attachments WHERE object_key IN ({ParameterList("@k")});";
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(sql, connection);
        for (int i = 0; i < LookupBatch; i++)
        {
            command.Parameters.Add("@k" + i.ToString(CultureInfo.InvariantCulture), SqlDbType.VarChar, 200).Value =
                keys[Math.Min(i, keys.Count - 1)];
        }

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            known.Add(reader.GetString(0));
        }

        return known;
    }

    private async Task DeleteThumbnailRowsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid fileId,
        IReadOnlyList<SweepAttachment> thumbnails,
        DateTime now,
        CancellationToken cancellationToken)
    {
        foreach (SweepAttachment thumbnail in thumbnails)
        {
            await using SqlCommand command = Command(DeleteThumbnailSql, connection, transaction);
            AddId(command, "@id", thumbnail.Id);
            AddId(command, "@file", fileId);
            AddTime(command, "@now", now);
            command.Parameters.Add("@target", SqlDbType.NVarChar, 128).Value = thumbnail.Id.ToString("D", CultureInfo.InvariantCulture);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<SweepAttachment>> ReadPageAsync(
        string sql, DateTime? cutoff, SweepCursor after, int limit, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(sql, connection);
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        if (cutoff is { } value)
        {
            AddTime(command, "@cutoff", value);
        }

        AddCursor(command, after);
        return await ReadAttachmentsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<SweepAttachment>> ReadAttachmentsAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var rows = new List<SweepAttachment>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            bool noStoredAt = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false);
            bool noDeletedAt = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false);
            rows.Add(new SweepAttachment(
                ReadId(reader, 0),
                (AttachmentKind)reader.GetByte(1),
                reader.GetGuid(2),
                reader.GetString(3),
                (ScanStatus)reader.GetByte(4),
                noStoredAt ? null : Utc(reader.GetDateTime(5)),
                noDeletedAt ? null : Utc(reader.GetDateTime(6)),
                Utc(reader.GetDateTime(7))));
        }

        return rows;
    }

    /// <summary>Runs <paramref name="work"/> in a short transaction that first locks the conversation row (T10).</summary>
    private async Task<bool> InConversationAsync(
        Guid conversationId,
        Func<SqlConnection, SqlTransaction, Task<bool>> work,
        CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlTransaction transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await using (SqlCommand lockCommand = Command(LockConversationSql, connection, transaction))
        {
            lockCommand.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = conversationId;
            await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        bool result = await work(connection, transaction).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private SqlCommand Command(string sql, SqlConnection connection, SqlTransaction? transaction = null) =>
        new(sql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds };

    private static string ParameterList(string prefix)
    {
        var builder = new StringBuilder(LookupBatch * 7);
        for (int i = 0; i < LookupBatch; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(prefix).Append(i.ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static void AddCursor(SqlCommand command, SweepCursor after)
    {
        AddTime(command, "@afterAt", after.At);
        AddId(command, "@afterId", after.Id);
    }

    private static void AddId(SqlCommand command, string name, Guid id) =>
        command.Parameters.Add(name, SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(id);

    private static void AddTime(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }

    private static Guid ReadId(SqlDataReader reader, int ordinal)
    {
        byte[] bytes = new byte[16];
        return reader.GetBytes(ordinal, 0, bytes, 0, 16) == 16
            ? MessageIdStorage.FromBytes(bytes)
            : throw new InvalidOperationException("A stored id is not 16 bytes long.");
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
