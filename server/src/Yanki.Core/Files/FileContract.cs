using System.Collections.Frozen;

namespace Yanki.Core.Files;

/// <summary>
/// M4 (docs/protocol.md "M4: dosyalar"; docs/m4-plan.md T8, T10, T11, T13, K5, K7, K12): the constants of the file
/// contract and the pure checks of an attachment's fields, one home for the upload route (m4-files-upload),
/// the send (m4-files-message), the frame-size formula (<see cref="Conversations.MessageStateSize"/>) and their tests.
/// The bounds are what keeps the largest file message inside one frame: <see cref="MaxNameLength"/> units of any
/// character but a control character, <see cref="MaxMediaTypeLength"/> characters of the RFC 6838 restricted-name
/// alphabet, <see cref="MaxPlaceholderLength"/> characters of the blurhash base83 alphabet. Widening an alphabet or a
/// length is a contract change (the frame-size term and its test change with it). Pure; no I/O.
/// </summary>
public static class FileContract
{
    /// <summary>Attachments per message (K7). Fixed by the contract, not an option: the frame-size term is computed for it.</summary>
    public const int MaxAttachmentsPerMessage = 10;

    /// <summary>Most UTF-16 units of an attachment's name (T10).</summary>
    public const int MaxNameLength = 100;

    /// <summary>Most characters of an attachment's media type (T10).</summary>
    public const int MaxMediaTypeLength = 100;

    /// <summary>Most characters of an attachment's placeholder (T10, K12).</summary>
    public const int MaxPlaceholderLength = 64;

    /// <summary>Largest width or height of an image attachment, in pixels.</summary>
    public const int MaxImageDimension = 65_535;

    /// <summary>Size of every part of an upload but the last (T8): 8 MiB.</summary>
    public const int PartBytes = 8 * 1024 * 1024;

    /// <summary>The default file limit (K7): 100 MiB.</summary>
    public const long DefaultMaxFileBytes = 100L * 1024 * 1024;

    /// <summary>
    /// The largest file limit the policy may hold in M4 (T13): 128 MiB (134,217,728), the size the scanner was shown to
    /// read. It holds whether scanning is on or off (scanning is node configuration, not part of the policy).
    /// </summary>
    public const long MaxFileBytesCeiling = 128L * 1024 * 1024;

    /// <summary>Largest thumbnail upload (T9, K12): 256 KiB, one part.</summary>
    public const int MaxThumbnailBytes = 256 * 1024;

    /// <summary>
    /// Uploads one user may hold that no message binds (T8): files and thumbnails, open or completed, not cancelled and
    /// not expired; a thumbnail counts until its file is bound. Opening one more is <c>422 limit_exceeded</c>.
    /// </summary>
    public const int MaxUnboundUploadsPerUser = 100;

    /// <summary>
    /// Declared size (the sum of <c>size</c>) one user's unbound uploads may reach together (T8): 4 GiB
    /// (4,294,967,296 B). An open that would take the sum above it is <c>422 limit_exceeded</c>.
    /// </summary>
    public const long MaxUnboundUploadBytesPerUser = 4L * 1024 * 1024 * 1024;

    /// <summary>An upload session that is not completed ends this long after it was opened (T8).</summary>
    public static readonly TimeSpan UploadSessionLifetime = TimeSpan.FromHours(24);

    /// <summary>A completed upload that no message bound ends this long after its completion (T8).</summary>
    public static readonly TimeSpan UnboundUploadLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// A part's request whose body brings no byte for this long, while the node waits for one, is ended by the node
    /// (docs/protocol.md "Yükleme (T8)", "Durgun parça"): the request is aborted, nothing of the part is recorded, and the
    /// part's gate on the node is free for the client's resend. The clock runs only while the node waits for the client
    /// (never while it writes to the share or hashes), so a slow share does not cut the client of the request it writes
    /// for and a line that trickles is alive. On HTTP/2 a stream may still be cut while its client is alive when its
    /// siblings on the connection hold the shared receive window (docs/protocol.md "HTTP/2'de sınır"). A constant of the
    /// contract, not a setting.
    /// </summary>
    public static readonly TimeSpan PartStallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The media types a thumbnail may have (T9): images every supported browser decodes.</summary>
    public static readonly FrozenSet<string> ThumbnailMediaTypes =
        new[] { "image/jpeg", "image/png", "image/webp" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The media types the download route serves as themselves (T11's allow-list); every other file is served as
    /// <c>application/octet-stream</c>. No type here is executed by a browser (no <c>text/html</c>, no <c>image/svg+xml</c>).
    /// </summary>
    public static readonly FrozenSet<string> ServedMediaTypes =
        new[] { "image/jpeg", "image/png", "image/gif", "image/webp", "application/pdf" }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The default list of blocked extensions (K7: executables and scripts), lower case without the dot. The
    /// administrator replaces it through the file policy.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultBlockedExtensions =
    [
        "appref-ms", "appx", "bat", "chm", "cmd", "com", "cpl", "dll", "exe", "gadget", "hta", "inf", "jar", "js", "jse",
        "lnk", "msi", "msix", "msp", "pif", "ps1", "psd1", "psm1", "reg", "scr", "settingcontent-ms", "sys", "vbe", "vbs",
        "wsf", "wsh",
    ];

    /// <summary>Longest entry of the block list.</summary>
    public const int MaxBlockedExtensionLength = 32;

    /// <summary>Most entries of the block list.</summary>
    public const int MaxBlockedExtensions = 200;

    /// <summary>
    /// The rule of one block-list entry (K7): 1 to <see cref="MaxBlockedExtensionLength"/> characters, a lower-case ASCII
    /// letter or digit first, then letters, digits, <c>-</c> and <c>_</c> (<c>appref-ms</c>, <c>settingcontent-ms</c>). No dot.
    /// </summary>
    public static bool IsValidBlockedExtension(string? extension)
    {
        if (string.IsNullOrEmpty(extension) || extension.Length > MaxBlockedExtensionLength || !IsLowerAlphaNumeric(extension[0]))
        {
            return false;
        }

        foreach (char c in extension)
        {
            if (!IsLowerAlphaNumeric(c) && c != '-' && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The name rule (T10): 1 to <see cref="MaxNameLength"/> UTF-16 units of well-formed UTF-16 (no unpaired surrogate:
    /// the wire's encoder cannot write one), no control character (Unicode category Cc: U+0000–U+001F, U+007F–U+009F).
    /// Anything else is allowed; the name is shown, never used as a path.
    /// </summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
        {
            return false;
        }

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsControl(c) || char.IsLowSurrogate(c))
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 == name.Length || !char.IsLowSurrogate(name[i + 1]))
                {
                    return false;
                }

                i++;
            }
        }

        return true;
    }

    /// <summary>
    /// The media type rule (T10): <c>type/subtype</c>, each a restricted name of RFC 6838 section 4.2 in lower case (a
    /// letter or digit, then letters, digits and <c>! # $ &amp; - ^ _ . +</c>), no parameters, at most
    /// <see cref="MaxMediaTypeLength"/> characters. No conversion: an upper-case letter fails.
    /// </summary>
    public static bool IsValidMediaType(string? mediaType)
    {
        if (string.IsNullOrEmpty(mediaType) || mediaType.Length > MaxMediaTypeLength)
        {
            return false;
        }

        int slash = mediaType.IndexOf('/', StringComparison.Ordinal);
        return slash > 0
            && IsRestrictedName(mediaType.AsSpan(0, slash))
            && IsRestrictedName(mediaType.AsSpan(slash + 1));
    }

    /// <summary>The placeholder rule (T10, K12): 1 to <see cref="MaxPlaceholderLength"/> characters of the blurhash base83 alphabet.</summary>
    public static bool IsValidPlaceholder(string? placeholder)
    {
        if (string.IsNullOrEmpty(placeholder) || placeholder.Length > MaxPlaceholderLength)
        {
            return false;
        }

        foreach (char c in placeholder)
        {
            if (!IsBase83(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The dimensions rule (T10): an attachment's width and height are both absent, or each 1 to
    /// <see cref="MaxImageDimension"/>. Checked when the upload session is opened (the wire's <c>uint32</c> is wider).
    /// </summary>
    public static bool AreValidImageDimensions(int? width, int? height) =>
        (width is null && height is null)
        || (width is >= 1 and <= MaxImageDimension && height is >= 1 and <= MaxImageDimension);

    /// <summary>
    /// The extension the block list is compared with (K7): the text after the name's last dot once trailing dots and
    /// spaces are removed, lower-cased with the invariant culture; empty when there is none (<c>a.EXE. </c> → <c>exe</c>).
    /// </summary>
    public static string Extension(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string trimmed = name.TrimEnd('.', ' ');
        int dot = trimmed.LastIndexOf('.');
        return dot < 0 ? string.Empty : trimmed[(dot + 1)..].ToLowerInvariant();
    }

    /// <summary>Number of parts of an upload of <paramref name="size"/> bytes (size ≥ 1): every part is <see cref="PartBytes"/> but the last.</summary>
    public static int PartCount(long size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        return (int)((size + PartBytes - 1) / PartBytes);
    }

    /// <summary>Length in bytes of part <paramref name="part"/> (1-based) of an upload of <paramref name="size"/> bytes.</summary>
    public static int PartLength(long size, int part)
    {
        int count = PartCount(size);
        ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(part, count);
        return part < count ? PartBytes : (int)(size - ((long)(count - 1) * PartBytes));
    }

    private static bool IsRestrictedName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name.Length > 127 || !IsLowerAlphaNumeric(name[0]))
        {
            return false;
        }

        foreach (char c in name[1..])
        {
            if (!IsLowerAlphaNumeric(c) && c is not ('!' or '#' or '$' or '&' or '-' or '^' or '_' or '.' or '+'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowerAlphaNumeric(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9');

    private static bool IsBase83(char c) =>
        c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
            or '#' or '$' or '%' or '*' or '+' or ',' or '-' or '.' or ':' or ';' or '=' or '?' or '@' or '[' or ']'
            or '^' or '_' or '{' or '|' or '}' or '~';
}
