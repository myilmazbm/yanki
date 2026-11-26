using System.ComponentModel.DataAnnotations;

namespace Yanki.Identity.Directory;

/// <summary>
/// Directory sync and lookups, section <see cref="IdentityConfigurationSections.Directory"/>. Every
/// default lives here; per-source facts (servers, base DN, admin group, interval) live in the source's
/// <c>identity_sources.config</c>.
/// </summary>
internal sealed class DirectoryOptions
{
    /// <summary>Runs the scheduler and the sync worker on this node. Off only for diagnostics.</summary>
    public bool SyncEnabled { get; set; } = true;

    /// <summary>Interval of a source whose configuration does not name one (docs/plan-v1.md: 15 minutes).</summary>
    [Range(typeof(TimeSpan), "00:05:00", "1.00:00:00")]
    public TimeSpan DefaultSyncInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Delay before the worker first looks at SQL, so a starting node is not slowed down.</summary>
    [Range(typeof(TimeSpan), "00:00:00", "00:10:00")]
    public TimeSpan StartDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the worker claims sync jobs (manual triggers wait at most this long).</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:10:00")]
    public TimeSpan WorkerPollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often the scheduler checks which sources are due.</summary>
    [Range(typeof(TimeSpan), "00:00:05", "01:00:00")]
    public TimeSpan SchedulerInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Entries per page of a paged search (Active Directory's MaxPageSize is 1000).</summary>
    [Range(1, 1000)]
    public int PageSize { get; set; } = 500;

    /// <summary>Client-side limit of one bind or one search page.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:10:00")]
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Limit of the whole directory part of one sign-in (verification or lookup refresh).</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:01:00")]
    public TimeSpan SignInTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Limit of one whole sync run.</summary>
    [Range(typeof(TimeSpan), "00:01:00", "1.00:00:00")]
    public TimeSpan SyncTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A running sync job whose claim is older than this is handed back to the queue (its node died).
    /// Longer than <see cref="SyncTimeout"/>.
    /// </summary>
    [Range(typeof(TimeSpan), "00:05:00", "2.00:00:00")]
    public TimeSpan StaleJobTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Longest wait for the write lock that serializes user writes of one home domain.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:05:00")]
    public TimeSpan WriteLockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A sync that would disable more than this share of a source's active users because they
    /// vanished from the directory (a wrong base DN or filter looks exactly like that) disables none
    /// of them and reports an error instead.
    /// </summary>
    [Range(1, 100)]
    public int MaxVanishedPercent { get; set; } = 25;

    /// <summary>The vanish guard applies only to sources with at least this many active users.</summary>
    [Range(0, 1_000_000)]
    public int VanishGuardMinimumUsers { get; set; } = 20;

    /// <summary>Most per-user errors one sync report keeps (the counts are always complete).</summary>
    [Range(1, 10_000)]
    public int ReportErrorLimit { get; set; } = 200;
}
