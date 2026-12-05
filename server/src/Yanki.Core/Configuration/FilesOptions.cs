using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Yanki.Core.Configuration;

/// <summary>
/// <c>Yanki:Files</c> (M4, m4-files-store): the share, the limits, the blocked types, the scan switches and the durations
/// of plan T8 and T13. Documented in docs/configuration.md "<c>Yanki:Files</c>". Bound by
/// <see cref="YankiOptionsRegistration.AddYankiFilesOptions"/>, validated by <see cref="ValidateFilesOptions"/>.
/// </summary>
/// <remarks>
/// <see cref="MaxFileBytes"/>, <see cref="BlockedExtensions"/> and <see cref="AllowUnscannedDownload"/> are the defaults of
/// the file policy: once the administrator writes the policy (table <c>file_policy</c>), its row applies on every node,
/// still within <see cref="MaxScannedFileBytes"/> while scanning is on.
/// </remarks>
public sealed class FilesOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.FilesSection;

    /// <summary>
    /// The largest file AMSI is known to scan (T13, the files study): above 128 MiB the provider answers "not detected"
    /// without scanning. While scanning is on, the file limit may not exceed it.
    /// </summary>
    public const long MaxScannedFileBytes = 134_217_728;

    /// <summary>Upper bound of <see cref="MaxFileBytes"/> while scanning is off (4 GiB, 512 parts of 8 MiB).</summary>
    public const long MaxUnscannedFileBytes = 4_294_967_296;

    /// <summary>Default file limit (K7): 100 MiB.</summary>
    public const long DefaultMaxFileBytes = 104_857_600;

    /// <summary>Size of every part but the last (T8): 8 MiB.</summary>
    public const int PartSizeBytes = 8_388_608;

    /// <summary>Most entries of <see cref="BlockedExtensions"/>.</summary>
    public const int MaxBlockedExtensions = 100;

    /// <summary>Longest entry of <see cref="BlockedExtensions"/>.</summary>
    public const int MaxExtensionLength = 16;

    /// <summary>The blocked extensions when <see cref="BlockedExtensions"/> is not set (K7: executable and script types).</summary>
    public static IReadOnlyList<string> DefaultBlockedExtensions { get; } =
    [
        "exe", "msi", "msp", "msix", "msixbundle", "appx", "appxbundle", "appinstaller", "bat", "cmd", "com", "cpl",
        "scr", "pif", "dll", "sys", "ocx", "ps1", "psm1", "psd1", "ps1xml", "psc1", "vb", "vbs", "vbe", "js", "jse",
        "ws", "wsf", "wsc", "wsh", "hta", "jar", "lnk", "url", "reg", "scf", "inf", "application", "gadget", "msc",
        "msh", "mshxml", "settingcontent-ms",
    ];

    /// <summary>
    /// The share (UNC path, e.g. <c>\\corp.example\dfs\yanki\files</c>) or, on a single node and in tests, a local folder.
    /// Fully qualified. Empty: files are off on this node (uploads and downloads answer 503, readiness stays healthy).
    /// The service account needs modify rights on it; the store never creates the root itself.
    /// </summary>
    public string ShareUnc { get; set; } = string.Empty;

    /// <summary>Default file limit in bytes (K7). At most <see cref="MaxScannedFileBytes"/> while <see cref="ScanWithAmsi"/> is on.</summary>
    [Range(1, MaxUnscannedFileBytes)]
    public long MaxFileBytes { get; set; } = DefaultMaxFileBytes;

    /// <summary>
    /// Blocked file name extensions (K7), without the dot, compared case-insensitively. Not set: <see cref="DefaultBlockedExtensions"/>.
    /// An empty list blocks nothing.
    /// </summary>
    public string[]? BlockedExtensions { get; set; }

    /// <summary>Scan every completed file with AMSI on <c>worker</c> nodes (T13). Off: files end "not scanned".</summary>
    public bool ScanWithAmsi { get; set; } = true;

    /// <summary>Default of K5: a file that was not scanned may be downloaded (and is marked so). Off by default.</summary>
    public bool AllowUnscannedDownload { get; set; }

    /// <summary>T13: a completed file still unchecked this long after complete ends "could not be scanned" (timed out).</summary>
    [Range(1, 1_440)]
    public int ScanDeadlineMinutes { get; set; } = 60;

    /// <summary>T13: a scan job's claim older than this is stale and released (the scan job's own staleness).</summary>
    [Range(30, 86_400)]
    public int ScanJobStaleSeconds { get; set; } = 300;

    /// <summary>T8: an open upload session expires this long after it was opened.</summary>
    [Range(1, 168)]
    public int UploadSessionHours { get; set; } = 24;

    /// <summary>T8: a completed upload that no message bound is kept this long, then swept.</summary>
    [Range(1, 90)]
    public int UnboundRetentionDays { get; set; } = 7;

    /// <summary>How often <c>api</c> and <c>worker</c> nodes probe the share (write, flush, rename, read, delete).</summary>
    [Range(5, 3_600)]
    public int ShareProbeIntervalSeconds { get; set; } = 15;

    /// <summary>A probe that takes longer marks the share unavailable.</summary>
    [Range(1, 120)]
    public int ShareProbeTimeoutSeconds { get; set; } = 5;

    /// <summary>The effective blocked extensions: <see cref="BlockedExtensions"/>, or the defaults when it is not set.</summary>
    public IReadOnlyList<string> EffectiveBlockedExtensions =>
        BlockedExtensions is null
            ? DefaultBlockedExtensions
            : [.. BlockedExtensions.Select(static e => e.Trim().ToLowerInvariant()).Where(static e => e.Length > 0).Distinct(StringComparer.Ordinal)];

    /// <summary>True when an extension is valid: 1-16 characters of <c>[a-z0-9-]</c> (case-insensitive), no dot.</summary>
    public static bool IsValidExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        string trimmed = extension.Trim();
        return trimmed.Length <= MaxExtensionLength && trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }
}

/// <summary>Validates <c>Yanki:Files</c> beyond its annotations.</summary>
public sealed class ValidateFilesOptions : IValidateOptions<FilesOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, FilesOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        DataAnnotationsValidation.Collect(options, failures);
        DataAnnotationsValidation.RequireFullyQualifiedPath(options.ShareUnc, "Yanki:Files:ShareUnc", failures);

        if (options.ScanWithAmsi && options.MaxFileBytes > FilesOptions.MaxScannedFileBytes)
        {
            failures.Add(
                $"Yanki:Files:MaxFileBytes is {options.MaxFileBytes} but may not exceed {FilesOptions.MaxScannedFileBytes} (128 MiB) " +
                "while Yanki:Files:ScanWithAmsi is on: AMSI does not scan a larger buffer and would report it clean.");
        }

        if (options.BlockedExtensions is { } blocked)
        {
            if (blocked.Length > FilesOptions.MaxBlockedExtensions)
            {
                failures.Add($"Yanki:Files:BlockedExtensions has {blocked.Length} entries; at most {FilesOptions.MaxBlockedExtensions} are allowed.");
            }

            foreach (string entry in blocked.Where(static e => !FilesOptions.IsValidExtension(e)))
            {
                failures.Add(
                    $"Yanki:Files:BlockedExtensions entry '{entry}' is invalid: give the extension without the dot, " +
                    $"1-{FilesOptions.MaxExtensionLength} letters, digits or '-'.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
