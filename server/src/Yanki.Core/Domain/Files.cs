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

    /// <summary>Validated at open (T10): <c>FileContract.IsValidName</c>.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>Validated at open (T10): <c>FileContract.IsValidMediaType</c>.</summary>
    public string MediaType { get; set; } = string.Empty;

    /// <summary>Declared size in bytes; complete requires the recorded parts to add up to it.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Size of every part but the last (<c>FileContract.PartBytes</c>, 8 MiB in M4); kept per session so a later change does not break an open upload.</summary>
    public int PartSize { get; set; }

    /// <summary>Number of parts: <c>ceil(SizeBytes / PartSize)</c>, at least 1.</summary>
    public int PartCount { get; set; }

    /// <summary>Blurhash placeholder given at open (T10); copied to the attachment.</summary>
    public string? Placeholder { get; set; }

    /// <summary>An image's width in pixels, 1 to <c>FileContract.MaxImageDimension</c>; with <see cref="Height"/> or not at all.</summary>
    public int? Width { get; set; }

    /// <summary>An image's height in pixels, 1 to <c>FileContract.MaxImageDimension</c>; with <see cref="Width"/> or not at all.</summary>
    public int? Height { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Created plus <c>FileContract.UploadSessionLifetime</c> (24 h); an open session past it is expired (T8).</summary>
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

    /// <summary>Part number as the wire numbers it, from 1 (docs/protocol.md "Yükleme (T8)"); its offset is <c>(PartNumber - 1) * UploadSession.PartSize</c>.</summary>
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
/// A published desktop package (T5, T6). Table <c>desktop_releases</c>, one row per version: only what belongs to the
/// package. What is offered is not read here but from the signed envelopes (<see cref="DesktopUpdateEnvelope"/>). The
/// package lives in SQL (every node sees the same row, it is in the database backup, it does not depend on the share).
/// </summary>
public sealed class DesktopRelease
{
    /// <summary>
    /// The version, <c>MAJOR.MINOR.BUILD</c> in decimal without leading zeros (MSI bounds 0-255, 0-255, 0-65,535; at most
    /// 13 characters); the key, and the path segment of the package GET.
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>The package's bytes (the Authenticode-signed MSI, served as <c>yanki-desktop-&lt;version&gt;.bin</c>).</summary>
    public byte[] Package { get; set; } = [];

    /// <summary>Size of <see cref="Package"/> in bytes (the signed manifest's <c>package.size</c>).</summary>
    public long PackageSize { get; set; }

    /// <summary>SHA-256 of <see cref="Package"/> (32 bytes; the manifest's <c>package.sha256</c> and the ETag).</summary>
    public byte[] PackageSha256 { get; set; } = [];

    /// <summary>
    /// The signed manifest's <c>publishedAt</c> (the time of signing, not when <c>yanki updates publish</c> stored it); a
    /// withdrawal's manifest that falls back to this release repeats it byte for byte.
    /// </summary>
    public DateTime PublishedAt { get; set; }

    /// <summary>Set by <c>yanki updates withdraw</c>; a withdrawn version's package GET answers 404 and no later envelope may name it.</summary>
    public DateTime? WithdrawnAt { get; set; }
}

/// <summary>
/// One signed update envelope (docs/protocol.md "Güncellemeler (M4; T5, T6)"). Table <c>desktop_update_envelopes</c>, one
/// row per envelope, never changed: a publish and a withdrawal each add one with a higher <see cref="Sequence"/>, and
/// the manifest route serves the row with the highest sequence.
/// </summary>
public sealed class DesktopUpdateEnvelope
{
    /// <summary>The manifest's <c>sequence</c>: 1 to 2^63-1, greater than every stored envelope's. The key.</summary>
    public long Sequence { get; set; }

    /// <summary>The envelope's <c>keyId</c>: 16 lower-case hexadecimal digits.</summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>The manifest's UTF-8 JSON bytes exactly as signed (the envelope carries their base64).</summary>
    public byte[] Manifest { get; set; } = [];

    /// <summary>The ECDSA P-256 / SHA-256 signature over <see cref="Manifest"/>, IEEE P1363 (<c>r || s</c>), 64 bytes.</summary>
    public byte[] Signature { get; set; } = [];

    /// <summary>The version the manifest offers (a <see cref="DesktopRelease"/>); null when it offers none (a withdrawal may).</summary>
    public string? Version { get; set; }

    /// <summary>When the envelope was stored.</summary>
    public DateTime StoredAt { get; set; }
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
