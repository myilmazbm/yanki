using Yanki.Core.Domain;

namespace Yanki.Files.Uploads;

/// <summary>
/// Why an upload request was refused (docs/protocol.md "Yükleme (T8)" and "Dosya hata kodları (M4)"). The endpoint maps
/// each value to one status and code; <see cref="None"/> is success.
/// </summary>
public enum UploadRefusal
{
    /// <summary>Accepted.</summary>
    None,

    /// <summary><c>400 bad_request</c>: the body's form, the part number, the digest header or the body's length.</summary>
    BadRequest,

    /// <summary><c>413 limit_exceeded</c>: a body over the size the endpoint reads.</summary>
    BodyTooLarge,

    /// <summary><c>404 not_found</c>: no such upload or conversation, another user's, cancelled, or its message deleted.</summary>
    NotFound,

    /// <summary><c>410 upload_expired</c>.</summary>
    Expired,

    /// <summary><c>403 forbidden</c>: the conversation is archived.</summary>
    Forbidden,

    /// <summary><c>422 limit_exceeded</c>: the file limit, the thumbnail limit or the per-user unbound limit.</summary>
    LimitExceeded,

    /// <summary><c>422 file_type_blocked</c>.</summary>
    TypeBlocked,

    /// <summary><c>422 part_digest_mismatch</c>: the part's bytes do not match <c>Content-Digest</c>; nothing was recorded.</summary>
    DigestMismatch,

    /// <summary><c>409 conflict</c>: another digest for a recorded part, a bound file's cancel, a second thumbnail.</summary>
    Conflict,

    /// <summary><c>409 parts_missing</c>: complete before every part is recorded.</summary>
    PartsMissing,

    /// <summary><c>503 unavailable</c>: the file share (or the database) cannot be used now; the client retries with back-off.</summary>
    Unavailable,
}

/// <summary>An open request that passed the format checks (docs/protocol.md "Açma sırası", the 400 step).</summary>
/// <param name="MediaType">Valid by <c>FileContract.IsValidMediaType</c>; for a thumbnail one of <c>FileContract.ThumbnailMediaTypes</c>.</param>
/// <param name="Size">At least 1.</param>
/// <param name="ConversationId">File form: the conversation.</param>
/// <param name="Name">File form: valid by <c>FileContract.IsValidName</c>.</param>
/// <param name="Width">File form: with <paramref name="Height"/> or not at all, 1 to 65,535.</param>
/// <param name="Height">File form.</param>
/// <param name="Placeholder">File form: valid by <c>FileContract.IsValidPlaceholder</c>, or null.</param>
/// <param name="PreviewOf">Thumbnail form: the file.</param>
public sealed record OpenUpload(
    string MediaType,
    long Size,
    Guid? ConversationId,
    string? Name,
    int? Width,
    int? Height,
    string? Placeholder,
    Guid? PreviewOf)
{
    /// <summary>True for the thumbnail form.</summary>
    public bool IsThumbnail => PreviewOf.HasValue;

    /// <summary>Never the name.</summary>
    public override string ToString() => $"OpenUpload {{ ConversationId = {ConversationId}, Size = {Size}, PreviewOf = {PreviewOf} }}";
}

/// <summary>An upload as its uploader sees it (the wire's Yükleme object, docs/protocol.md "Yükleme (T8)").</summary>
/// <param name="Id">The upload's id, for a file also the attachment's.</param>
/// <param name="Kind">File or thumbnail.</param>
/// <param name="ConversationId">The conversation (a thumbnail's is its file's).</param>
/// <param name="MediaType">As opened.</param>
/// <param name="Size">Declared bytes.</param>
/// <param name="PartBytes">Size of every part but the last.</param>
/// <param name="ReceivedParts">The recorded part numbers, ascending.</param>
/// <param name="ExpiresAt">When the upload ends unless it moves on; null once a message binds it.</param>
/// <param name="Name">File form: the name.</param>
/// <param name="PreviewOf">Thumbnail form: the file.</param>
/// <param name="Completed">The complete was accepted and the file is in place.</param>
/// <param name="Bound">A message carries the file.</param>
/// <param name="Attachment">File form, once completed: what a message carries.</param>
/// <param name="Unavailable">The state read of an upload not completed, on a node whose share is out of reach by its known state.</param>
public sealed record UploadView(
    Guid Id,
    AttachmentKind Kind,
    Guid ConversationId,
    string MediaType,
    long Size,
    int PartBytes,
    IReadOnlyList<int> ReceivedParts,
    DateTimeOffset? ExpiresAt,
    string? Name,
    Guid? PreviewOf,
    bool Completed,
    bool Bound,
    AttachmentView? Attachment,
    bool Unavailable = false)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"UploadView {{ Id = {Id}, Size = {Size}, Completed = {Completed} }}";
}

/// <summary>The attachment of a completed file upload (the wire's Ek object).</summary>
/// <param name="Id">The attachment's id (the upload's).</param>
/// <param name="Name">The sender's name.</param>
/// <param name="MediaType">As opened.</param>
/// <param name="Size">Bytes.</param>
/// <param name="Width">An image's width, or null.</param>
/// <param name="Height">An image's height, or null.</param>
/// <param name="Placeholder">The sender's blurhash, or null.</param>
/// <param name="ScanStatus">The check's state.</param>
/// <param name="HasPreview">A thumbnail ended clean or not scanned, and the file is neither harmful nor failed.</param>
public sealed record AttachmentView(
    Guid Id,
    string Name,
    string MediaType,
    long Size,
    int? Width,
    int? Height,
    string? Placeholder,
    ScanStatus ScanStatus,
    bool HasPreview)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"AttachmentView {{ Id = {Id}, Size = {Size}, ScanStatus = {ScanStatus} }}";
}

/// <summary>The answer of an open, a state read or a complete: a refusal, or the upload.</summary>
/// <param name="Refusal">Why it was refused; <see cref="UploadRefusal.None"/> with <paramref name="Upload"/> set.</param>
/// <param name="Upload">The upload, when accepted.</param>
public readonly record struct UploadOutcome(UploadRefusal Refusal, UploadView? Upload)
{
    /// <summary>A refusal.</summary>
    public static UploadOutcome Refused(UploadRefusal refusal) => new(refusal, null);

    /// <summary>Success.</summary>
    public static UploadOutcome Accepted(UploadView upload) => new(UploadRefusal.None, upload);
}
