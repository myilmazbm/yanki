namespace Yanki.Core.Domain;

/// <summary>
/// An upload in progress (M4 plan T8). Table <c>upload_sessions</c>. Its id becomes the <see cref="Attachment"/>'s id when
/// the upload completes, so a repeated complete finds the attachment by the session id alone. The row and its parts stay
/// after complete until the job that checks the parts has run (it reads them); then that job, or the sweeper, deletes them.
/// </summary>
public sealed class UploadSession
{
    /// <summary>UUIDv7 from <see cref="Ids.UuidV7"/>, stored like a message id (<c>binary(16)</c>, RFC byte order).</summary>
    public Guid Id { get; set; }

    public AttachmentKind Kind { get; set; }

    /// <summary>For a thumbnail upload: the id of its file (the file's upload session id, which is its attachment id).</summary>
    public Guid? ThumbnailOf { get; set; }

    public Guid ConversationId { get; set; }

    public Guid UploaderId { get; set; }

    public UploadSessionState State { get; set; }

    /// <summary>Validated at open (T10): at most 100 UTF-16 units, no control characters.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>Validated at open (T10): <c>type/subtype</c>, RFC 6838 restricted-name characters, lower case.</summary>
    public string MediaType { get; set; } = string.Empty;

    /// <summary>Declared size in bytes; complete requires the recorded parts to add up to it.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Size of every part but the last (8 MiB in M4); kept per session so a later change does not break an open upload.</summary>
    public int PartSize { get; set; }

    /// <summary>Number of parts: <c>ceil(SizeBytes / PartSize)</c>, at least 1.</summary>
    public int PartCount { get; set; }

    /// <summary>Blurhash placeholder given at open (T10); copied to the attachment.</summary>
    public string? Placeholder { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Created plus <c>Yanki:Files:UploadSessionHours</c> (24 h); an open session past it is expired (T8).</summary>
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// One received part of an <see cref="UploadSession"/> (T8). Table <c>upload_parts</c>. The row is written only after the
/// part's bytes were written and flushed to the temporary object, and it is the only proof that its range is there: a
/// recorded part is never written again.
/// </summary>
public sealed class UploadPart
{
    /// <summary>The session (message id representation).</summary>
    public Guid SessionId { get; set; }

    /// <summary>Part number as the wire numbers it; its offset is <c>PartNumber * UploadSession.PartSize</c> for 0-based numbering.</summary>
    public int PartNumber { get; set; }

    public int SizeBytes { get; set; }

    /// <summary>SHA-256 of the part's bytes as received (32 bytes).</summary>
    public byte[] Sha256 { get; set; } = [];

    public DateTime ReceivedAt { get; set; }
}

/// <summary>
/// A node's proof of its virus scanner (T13 (b)): the test string was (or was not) detected at the end of an in-memory
/// buffer of <see cref="ProvenSizeBytes"/>. Table <c>scanner_proofs</c>, one row per node. "Clean" is given only by a node
/// whose row says <see cref="Detected"/>, names the provider it runs now and covers the policy's file limit.
/// </summary>
public sealed class ScannerProof
{
    /// <summary><c>cluster_nodes.node_id</c> of the node.</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>Provider identity as read from its registration (for AMSI: CLSID and display name).</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Provider (engine or platform) version the proof was made with.</summary>
    public string ProviderVersion { get; set; } = string.Empty;

    /// <summary>Size of the buffer the test string ended.</summary>
    public long ProvenSizeBytes { get; set; }

    /// <summary>True when the test string was detected (a valid proof); false records a failed attempt.</summary>
    public bool Detected { get; set; }

    public DateTime CheckedAt { get; set; }
}

/// <summary>
/// The file policy the administrator writes in the admin panel (K5, K7). Table <c>file_policy</c>, at most one row
/// (<see cref="Id"/> = 1), the same for every node. Without the row the contract's defaults apply (100 MiB, the default
/// block list, unscanned files not downloadable). The limit is 1 to 128 MiB whether scanning is on or off (a CHECK).
/// </summary>
public sealed class FilePolicy
{
    /// <summary>The single row's key; always 1.</summary>
    public byte Id { get; set; }

    public long MaxFileBytes { get; set; }

    /// <summary>Blocked file name extensions, lower case without the dot, separated by <c>,</c>: at most 200 of 1-32 characters.</summary>
    public string BlockedExtensions { get; set; } = string.Empty;

    /// <summary>K5: files that were not scanned may be downloaded (and are marked so).</summary>
    public bool AllowUnscannedDownload { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>The administrator who wrote it (the audit line names the same user).</summary>
    public Guid? UpdatedBy { get; set; }
}

/// <summary>
/// A published desktop release (T5, T6). Table <c>desktop_releases</c>: the package, its signed manifest and the manifest's
/// signature live in SQL (every node sees the same row, it is in the database backup, it does not depend on the share).
/// </summary>
/// <remarks>
/// Open, for the lead before m4-updates-server starts: this shape cannot hold the protocol's update envelopes (a
/// <c>sequence</c> and a <c>keyId</c> per envelope, the highest sequence served, a withdrawal as a new envelope that may name
/// no version). docs/data-model.md "desktop_releases" lists the two candidate shapes.
/// </remarks>
public sealed class DesktopRelease
{
    /// <summary>Identity key.</summary>
    public int Id { get; set; }

    /// <summary>The version as published (<c>major.minor.patch</c>).</summary>
    public string Version { get; set; } = string.Empty;

    public int Major { get; set; }

    public int Minor { get; set; }

    public int Patch { get; set; }

    /// <summary>File name the package is served under (made by the publish command, not by a user).</summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>The MSI bytes (Authenticode signed).</summary>
    public byte[] Package { get; set; } = [];

    public long PackageSize { get; set; }

    /// <summary>SHA-256 of <see cref="Package"/> (32 bytes).</summary>
    public byte[] PackageSha256 { get; set; } = [];

    /// <summary>The manifest exactly as it was signed.</summary>
    public byte[] Manifest { get; set; } = [];

    /// <summary>Signature over <see cref="Manifest"/> with the update key.</summary>
    public byte[] Signature { get; set; } = [];

    public DateTime PublishedAt { get; set; }

    /// <summary>Set by <c>yanki updates withdraw</c>; a withdrawn release is never offered again.</summary>
    public DateTime? WithdrawnAt { get; set; }
}

/// <summary>
/// The last share check a running node made with its own (service) identity. Table <c>file_share_checks</c>, one row per
/// node, written by the node's share probe when the result changes and at least once a minute; <c>yanki doctor</c> reads it
/// to report access with the service's identity (it runs under another account itself).
/// </summary>
public sealed class FileShareCheck
{
    /// <summary><c>cluster_nodes.node_id</c> of the node.</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>The Windows identity the node runs as (the service account).</summary>
    public string Identity { get; set; } = string.Empty;

    public bool Available { get; set; }

    /// <summary>The step that failed; null when the check passed.</summary>
    public ShareProbeStep? FailedStep { get; set; }

    /// <summary>HRESULT of the failure, when there was one.</summary>
    public int? ErrorCode { get; set; }

    /// <summary>Duration of a passing check.</summary>
    public int? LatencyMs { get; set; }

    public DateTime CheckedAt { get; set; }
}
