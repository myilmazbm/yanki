using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Yanki.Core.Configuration;

/// <summary>
/// <c>Yanki:Files</c> (M4, m4-files-store): the share, the scan switch, the durations of plan T8 and T13 and the share probe.
/// Documented in docs/configuration.md "<c>Yanki:Files</c>". Bound by
/// <see cref="YankiOptionsRegistration.AddYankiFilesOptions"/>, validated by <see cref="ValidateFilesOptions"/>.
/// </summary>
/// <remarks>
/// The file policy (file limit, blocked extensions, unscanned download; K5, K7) is not configuration: it is one SQL row
/// every node reads (<c>file_policy</c>), and without the row the contract's defaults apply (docs/protocol.md "Dosya
/// yönetimi (M4)"; <c>Yanki.Files.FilePolicyReader</c>).
/// </remarks>
public sealed class FilesOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.FilesSection;

    /// <summary>Size of every part but the last (T8): 8 MiB.</summary>
    public const int PartSizeBytes = 8_388_608;

    /// <summary>
    /// The share (UNC path, e.g. <c>\\corp.example\dfs\yanki\files</c>) or, on a single node and in tests, a local folder.
    /// Fully qualified. Empty: files are off on this node (uploads and downloads answer 503, readiness stays healthy).
    /// The service account needs modify rights on it; the store never creates the root itself.
    /// </summary>
    public string ShareUnc { get; set; } = string.Empty;

    /// <summary>Scan every completed file with AMSI on <c>worker</c> nodes (T13). Off: files end "not scanned".</summary>
    public bool ScanWithAmsi { get; set; } = true;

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

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
