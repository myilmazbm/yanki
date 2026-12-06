using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Data.Chat;
using Yanki.Data.Modeling;

namespace Yanki.Data.FileDownloads;

/// <summary>
/// The download's and the preview's authorization read (docs/protocol.md "İndirme ve önizleme (T11)", M4 plan T11): one
/// statement per request that answers every "not found" of the protocol at once. A row comes back only when the caller is a
/// member of the conversation, the attachment is a file of that conversation, bound to a message that is not deleted and
/// whose <c>seq</c> is at or above the member's visibility bound (K7); for the preview, also when the file has a clean or
/// not-scanned, stored thumbnail. No row is the one <c>404</c>: "no such conversation", "not a member", "not this conversation's", "not
/// bound", "message deleted", "below the bound" and "no preview" are the same answer and the same work for an outsider.
/// </summary>
/// <remarks>
/// <para>Access path (docs/data-model.md "Dosyalar (M4)"): the caller's member row by the clustered key, the attachment by
/// its clustered key, the message by <c>IX_messages_id</c> (plus the key lookup for <c>deleted_at</c>), the thumbnail by
/// <c>IX_attachments_thumbnail_of</c>. The joins are pinned to nested loops in the written order, so the member row
/// drives: for a caller who is not a member, the statement stops at the first seek whether or not the conversation or the
/// attachment exists. Read under RCSI like every chat read: no shared lock is taken, no writer is waited for.</para>
/// <para>The file's scan state, presence of content and digest come back for the caller to decide <c>409</c>; the policy
/// (K5) is not read here.</para>
/// </remarks>
public sealed class SqlAttachmentDownloadReader(SqlConnectionSource connections)
{
    private const string MemberAttachmentMessage = """
        FROM dbo.conversation_members AS cm WITH (FORCESEEK)
        INNER LOOP JOIN dbo.attachments AS a WITH (FORCESEEK) ON a.id = @attachment_id AND a.conversation_id = cm.conversation_id
        INNER LOOP JOIN dbo.messages AS m WITH (FORCESEEK (IX_messages_id (id))) ON m.id = a.message_id
        """;

    private const string MemberAttachmentMessageFilter = """
        WHERE cm.conversation_id = @conversation_id AND cm.user_id = @user_id
          AND a.kind = 0 AND a.deleted_at IS NULL
          AND m.conversation_id = cm.conversation_id AND m.deleted_at IS NULL AND m.seq >= cm.visible_from_seq
        """;

    // Columns, in the order Read reads them: state, content present (stored and not removed), key, type, size, digest,
    // name (the file's; NULL for the preview, which never names a file).
    private const string FileSql = $"""
        SET NOCOUNT ON;
        SELECT a.scan_status,
               CONVERT(bit, CASE WHEN a.stored_at IS NOT NULL AND a.content_deleted_at IS NULL THEN 1 ELSE 0 END),
               a.object_key, a.media_type, a.size_bytes, a.sha256, a.file_name
        {MemberAttachmentMessage}
        {MemberAttachmentMessageFilter};
        """;

    // The preview (T9): the file's flag, and the thumbnail row itself clean or not scanned (the endpoint applies K5 to a
    // not-scanned thumbnail as to a file; m4-files-integration B3). A harmful file or one that could not be scanned never
    // shows one (the verdict clears has_preview; the state test only holds that if the two writes ever diverged).
    private const string PreviewSql = $"""
        SET NOCOUNT ON;
        SELECT t.scan_status,
               CONVERT(bit, 1),
               t.object_key, t.media_type, t.size_bytes, t.sha256, CONVERT(nvarchar(100), NULL)
        {MemberAttachmentMessage}
        INNER LOOP JOIN dbo.attachments AS t WITH (FORCESEEK (IX_attachments_thumbnail_of (thumbnail_of))) ON t.thumbnail_of = a.id
        {MemberAttachmentMessageFilter}
          AND a.has_preview = 1 AND a.scan_status NOT IN (2, 3)
          AND t.thumbnail_of IS NOT NULL AND t.kind = 1 AND t.scan_status IN (1, 4) AND t.deleted_at IS NULL
          AND t.stored_at IS NOT NULL AND t.content_deleted_at IS NULL AND t.sha256 IS NOT NULL;
        """;

    private readonly SqlConnectionSource _connections = connections ?? throw new ArgumentNullException(nameof(connections));

    /// <summary>
    /// The file <paramref name="attachmentId"/> of conversation <paramref name="conversationId"/> as
    /// <paramref name="userId"/> may see it, or null (the protocol's <c>404</c>).
    /// </summary>
    /// <exception cref="DataUnavailableException">A transient SQL failure.</exception>
    public Task<AttachmentDownloadRow?> ReadFileAsync(Guid conversationId, Guid attachmentId, Guid userId, CancellationToken cancellationToken) =>
        ReadAsync(FileSql, conversationId, attachmentId, userId, cancellationToken);

    /// <summary>
    /// The clean or not-scanned thumbnail of the file <paramref name="attachmentId"/> as <paramref name="userId"/> may see it,
    /// or null (the protocol's <c>404</c>, also when the file has no such thumbnail); the caller applies K5 to a not-scanned one.
    /// </summary>
    /// <exception cref="DataUnavailableException">A transient SQL failure.</exception>
    public Task<AttachmentDownloadRow?> ReadPreviewAsync(Guid conversationId, Guid attachmentId, Guid userId, CancellationToken cancellationToken) =>
        ReadAsync(PreviewSql, conversationId, attachmentId, userId, cancellationToken);

    private Task<AttachmentDownloadRow?> ReadAsync(string sql, Guid conversationId, Guid attachmentId, Guid userId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            _connections,
            sql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                MessageIdStorage.AddParameter(command, "@attachment_id", attachmentId);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                return await reader.ReadAsync(ct) ? Read(reader) : null;
            },
            cancellationToken);

    private static AttachmentDownloadRow Read(SqlDataReader reader) => new(
        (ScanStatus)reader.GetByte(0),
        reader.GetBoolean(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetInt64(4),
        reader.IsDBNull(5) ? null : (byte[])reader[5],
        reader.IsDBNull(6) ? null : reader.GetString(6));
}

/// <summary>What <see cref="SqlAttachmentDownloadReader"/> found: the object to serve and what decides whether it may be.</summary>
/// <param name="State">The scan state (for the preview, the thumbnail's: clean or not scanned).</param>
/// <param name="ContentPresent">The object was stored (the move finished) and its content was not removed (K7).</param>
/// <param name="ObjectKey">The blob key (made from the id only).</param>
/// <param name="MediaType">The stored media type, as validated at open; not yet the response's type (an allow-list decides).</param>
/// <param name="SizeBytes">The size in bytes.</param>
/// <param name="Sha256">The content's SHA-256 (32 bytes), or null before the check job wrote it.</param>
/// <param name="FileName">The name the uploader gave (the file only; never logged, never part of a key).</param>
public sealed record AttachmentDownloadRow(
    ScanStatus State,
    bool ContentPresent,
    string ObjectKey,
    string MediaType,
    long SizeBytes,
    byte[]? Sha256,
    string? FileName);
