using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Yanki.Core.Configuration;

/// <summary>
/// <c>Yanki:Files</c> (M4, m4-files-store): what is truly per node: the share, the scan switch, the scan job's own
/// durations and the scanner proof's maximum age (T13) and the share probe.
/// Documented in docs/configuration.md "<c>Yanki:Files</c>". Bound by
/// <see cref="YankiOptionsRegistration.AddYankiFilesOptions"/>, validated by <see cref="ValidateFilesOptions"/>.
/// </summary>
/// <remarks>
/// The file policy (file limit, blocked extensions, unscanned download; K5, K7) is not configuration: it is one SQL row
/// every node reads (<c>file_policy</c>), and without the row the contract's defaults apply (docs/protocol.md "Dosya
/// yönetimi (M4)"; <c>Yanki.Files.FilePolicyReader</c>). What the protocol fixes (the part size, the session and unbound
/// lifetimes) is not configuration either: it is <c>Yanki.Core.Files.FileContract</c>'s.
/// </remarks>
public sealed class FilesOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.FilesSection;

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

    /// <summary>
    /// T13: a scan job's claim older than this is stale and released (the scan job's own staleness). A live worker renews
    /// the claims of its running jobs every maintenance interval (30 s), so the lower bound leaves room for three of them.
    /// </summary>
    [Range(90, 86_400)]
    public int ScanJobStaleSeconds { get; set; } = 300;

    /// <summary>
    /// T13 (review F3): a scanner proof older than this many days is not valid; files whose scan detects nothing end "not
    /// scanned" until the proof is made again. Fails closed on purpose: a provider that silently stopped scanning
    /// (real-time protection off, an engine update) leaves the registration a proof is matched to unchanged. A worker node
    /// renews its proof by itself shortly before this age (<see cref="ScannerProofAutomatic"/>); with that off, doctor and
    /// event 4313 warn seven days before (docs/operations.md §14.3).
    /// </summary>
    [Range(1, 365)]
    public int ScannerProofMaxAgeDays { get; set; } = 30;

    /// <summary>
    /// m4-files-av: a <c>worker</c> node makes its scanner proof by itself when no stored proof matches the provider
    /// registered now or the stored one is near its maximum age (never merely because the service started). False: only
    /// <c>yanki doctor --prove-scanner</c> makes it. Unset: on, except in the Development environment, where a developer's
    /// machine never makes the antivirus test string by itself (set it true there to have it). Scanning itself is not
    /// switched by this (<see cref="ScanWithAmsi"/>).
    /// </summary>
    public bool? ScannerProofAutomatic { get; set; }

    /// <summary>How often <c>api</c> and <c>worker</c> nodes probe the share (write, flush, rename, read, delete).</summary>
    [Range(5, 3_600)]
    public int ShareProbeIntervalSeconds { get; set; } = 15;

    /// <summary>
    /// A probe that takes longer marks the share unavailable. Also every file share call's limit (m4-share-silence): a call
    /// that runs longer answers 503 at once and marks the share unavailable, and a request's call waits at most this long for
    /// a free worker (<see cref="ShareCallWorkers"/>).
    /// </summary>
    [Range(1, 120)]
    public int ShareProbeTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// m4-share-silence, m4-share-writes: the size of each of the file store's two lanes of threads: the one its request
    /// calls run on (create, open, information, move, delete, list, flush, close) and the one that issues reads and
    /// writes on open handles. A silent file server can therefore hold at most twice this number plus the share check's
    /// one thread in a storm (never a thread-pool thread of a request); it is not meant to throttle a healthy share. A
    /// call that finds no free thread on its lane waits without a thread at most <see cref="ShareProbeTimeoutSeconds"/>,
    /// then answers 503 without marking the share. Raise it when a busy, healthy share shows 503s for want of a worker
    /// (the gauge <c>yanki.files.share.workers_in_use</c> at the bound, lane <c>requests</c> or <c>io</c>);
    /// docs/operations.md §13.2.
    /// </summary>
    [Range(1, 256)]
    public int ShareCallWorkers { get; set; } = 64;

    /// <summary>
    /// m4-files-sweeper: the content of a deleted message's attachments stays on the share this many days after the
    /// delete before the sweeper removes it (then the row), so a restore of an older database backup finds the files of
    /// the messages it brings back. Longer than the longest gap between two database backups. 0: removed on the next
    /// sweep. Unbound uploads past their seven days and harmful files do not wait (docs/operations.md §13.6).
    /// </summary>
    [Range(0, 3_650)]
    public int DeletedContentGraceDays { get; set; } = 7;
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
