using System.ComponentModel.DataAnnotations;

namespace Yanki.Core.Configuration;

// The M3 option sections (m3-contracts-seams): declared once for every wave-1 package, with defaults and validation,
// and documented in docs/configuration.md "M3 seçenekleri". Names, defaults and ranges change only through the lead; a
// package that needs another key asks the lead. Rates are real numbers (P15 c); bucket sizes are integers. Bound by
// YankiOptionsRegistration.

/// <summary><c>Yanki:Teams</c>: teams and channels (T5, T6, K4, P5, P6). Read by m3-teams.</summary>
public sealed class TeamsOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.TeamsSection;

    /// <summary>K4 (a): when true only an org admin creates teams (<c>403 forbidden</c> for everyone else).</summary>
    public bool CreateRestrictedToAdmins { get; set; }

    /// <summary>P5: most channels per team, archived ones and General included; a creation at the cap is <c>422</c>.</summary>
    [Range(1, 100_000)]
    public int MaxChannelsPerTeam { get; set; } = 1_000;

    /// <summary>
    /// P6: the management bucket, one per user and node, shared by every team and channel management write (name,
    /// description, topic, archive, roles, member add and remove, join, leave, settings): writes per minute.
    /// </summary>
    [Range(0.001, 100_000d)]
    public double ManagementWritesPerMinute { get; set; } = 30;

    /// <summary>P6: burst of the management bucket.</summary>
    [Range(1, 100_000)]
    public int ManagementBurst { get; set; } = 10;

    /// <summary>Longest team name in Unicode code points (<c>422</c> above it).</summary>
    public const int MaxNameLength = 100;

    /// <summary>Longest team description and channel topic in code points.</summary>
    public const int MaxDescriptionLength = 1_000;

    /// <summary>Most distinct user ids in one team or channel member-add request (<c>422</c> above it).</summary>
    public const int MaxMembersPerRequest = 250;

    /// <summary>Default <c>limit</c> of the channel list.</summary>
    public const int ChannelPageDefaultLimit = 100;

    /// <summary>Largest <c>limit</c> of the channel list.</summary>
    public const int ChannelPageMaxLimit = 200;

    /// <summary>Default <c>limit</c> of the team member list.</summary>
    public const int MemberPageDefaultLimit = 500;

    /// <summary>Largest <c>limit</c> of the team member list.</summary>
    public const int MemberPageMaxLimit = 1_000;
}

/// <summary><c>Yanki:Users</c>: the user directory endpoints (T7, K11 b). Read by m3-users.</summary>
public sealed class UserDirectoryOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.UsersSection;

    /// <summary>The directory bucket, one per user and node, shared by <c>users/resolve</c> and <c>users/search</c>: requests per second.</summary>
    [Range(0.1, 100_000d)]
    public double RequestsPerSecond { get; set; } = 5;

    /// <summary>Burst of the directory bucket.</summary>
    [Range(1, 100_000)]
    public int Burst { get; set; } = 20;

    /// <summary>Most ids one resolve request may carry.</summary>
    public const int MaxResolveIds = 200;

    /// <summary>Longest search query in code points (after trimming).</summary>
    public const int MaxQueryLength = 100;

    /// <summary>Default <c>limit</c> of the search.</summary>
    public const int SearchDefaultLimit = 20;

    /// <summary>Largest <c>limit</c> of the search.</summary>
    public const int SearchMaxLimit = 50;
}

/// <summary>
/// <c>Yanki:Search</c>: the search role and the search endpoint (T9, T10, P10). The bucket and timeout are read by
/// m3-search-query on <c>api</c> nodes; the index location, feed and retention by m3-search-node on <c>search</c> nodes.
/// </summary>
public sealed class SearchOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.SearchSection;

    /// <summary>The search bucket, one per user and <c>api</c> node: requests per second.</summary>
    [Range(0.1, 100_000d)]
    public double RequestsPerSecond { get; set; } = 2;

    /// <summary>Burst of the search bucket.</summary>
    [Range(1, 100_000)]
    public int Burst { get; set; } = 10;

    /// <summary>
    /// Time an <c>api</c> node gives one search request, failover to the other ready search nodes included; when it runs
    /// out the answer is <c>503 unavailable</c>.
    /// </summary>
    [Range(100, 60_000)]
    public int QueryTimeoutMs { get; set; } = 2_000;

    /// <summary>
    /// The index directory of a <c>search</c> node. Environment variables are expanded; the result must be a fully
    /// qualified path the service account owns (T9: readable by the service and administrators only; <c>doctor</c>
    /// checks it). A rebuild writes a sibling directory and swaps.
    /// </summary>
    public string IndexDirectory { get; set; } = @"%ProgramData%\Yanki\search";

    /// <summary>How often the feed polls SQL for new messages and changes when it found none (milliseconds).</summary>
    [Range(10, 60_000)]
    public int FeedPollIntervalMs { get; set; } = 250;

    /// <summary>Most rows one feed read takes.</summary>
    [Range(1, 100_000)]
    public int FeedBatchSize { get; set; } = 1_000;

    /// <summary>
    /// The feed's window margin on SQL Server's clock (milliseconds): a new message is read once its id time is this far
    /// behind the clock, and a missing change id is taken as a rollback once it is this old (T9; M2's catch-up margin rule).
    /// </summary>
    [Range(100, 600_000)]
    public int FeedMarginMs { get; set; } = 10_000;

    /// <summary>
    /// P20 (et): the margin of the feed's recheck read (milliseconds). A new message whose row commits after a message with
    /// a later id was read is applied once its id time is this far behind SQL Server's clock, instead of after
    /// <see cref="FeedMarginMs"/>; a row that commits later still is left to the margin read. 0 turns the recheck read
    /// off. It must exceed <c>Yanki:Cluster:MaxClockSkewMs</c> plus the commit time (an api node whose clock is behind SQL
    /// Server's makes ids that look older by up to that skew) and stay below <see cref="FeedMarginMs"/> (otherwise the read
    /// is off); the search node warns at start and <c>doctor</c> (<c>search-feed</c>) flags it otherwise.
    /// </summary>
    [Range(0, 600_000)]
    public int FeedRecheckMarginMs { get; set; } = 1_000;

    /// <summary>
    /// How long <c>message_changes</c> rows are kept (hours). T9: longer than the longest measured rebuild plus the allowed
    /// outage; a node whose cursor is older is not ready and rebuilds. <c>doctor</c> checks it against the last rebuild.
    /// </summary>
    [Range(1, 87_600)]
    public int ChangeRetentionHours { get; set; } = 168;

    /// <summary>
    /// P20 (w): how long the old text of a deleted or edited message may stay in a search node's index files after the
    /// change reached the index (hours). The node rewrites the segments that hold deleted documents on that schedule
    /// (a deletes merge that keeps the time order); the schedule is stored with the index and survives a restart.
    /// </summary>
    [Range(1, 87_600)]
    public int DeletedTextMaxAgeHours { get; set; } = 168;

    /// <summary>
    /// P20 (ef): how often a search node makes what its feed applied searchable (milliseconds). Applying a batch does not
    /// reopen the index reader; a refresh happens when something was applied since the last one and this long has
    /// passed, and at every commit of the feed (at most once a second), so values above 1,000 change little under a
    /// steady feed. Part of the commit-to-searchable delay (target 2 s, docs/m3-plan.md §1.3 item 4).
    /// </summary>
    [Range(10, 60_000)]
    public int RefreshIntervalMs { get; set; } = 500;

    /// <summary>
    /// P20 (eh): most message rows a rebuild's scan reads per second, 0 for no limit. Paced on the process clock between
    /// pages of <see cref="FeedBatchSize"/> rows; a limit lengthens the rebuild, which <see cref="ChangeRetentionHours"/>
    /// must still cover.
    /// </summary>
    [Range(0, 10_000_000)]
    public int RebuildRowsPerSecond { get; set; }

    /// <summary>
    /// P20 (ee): how long a search node may spend reading its index's doc values and term dictionaries into memory before
    /// it reports ready, at start and before it switches to a rebuilt generation (seconds; 0 skips the reading). The
    /// per-segment time summaries are computed before ready whatever this says. When the limit runs out the node becomes
    /// ready anyway and logs how far it got.
    /// </summary>
    [Range(0, 3_600)]
    public int WarmUpLimitSeconds { get; set; } = 120;

    /// <summary>
    /// P20 (eb), a diagnostic: the filter form every query of a search node runs in, whatever the selection rule says.
    /// Empty (the default): the rule chooses; <c>term</c> or <c>conversation</c>: that form. For refitting the rule's
    /// constants on a real index (<c>m3-measure</c>), never for normal operation; read once at start.
    /// </summary>
    [RegularExpression("^(term|conversation)$")]
    public string? ForceFilterForm { get; set; }

    /// <summary>
    /// Most conversation scopes one request to a search node carries (P10, lowered by P20 (ec)); a user above it without
    /// <c>in</c> gets 422. The mesh's search messages are sized for it (mesh.proto, <c>SearchWire.MaxMessageBytes</c>).
    /// </summary>
    public const int MaxScopes = 20_000;

    /// <summary>Most terms in <c>q</c> (P10).</summary>
    public const int MaxTerms = 16;

    /// <summary>Longest <c>q</c> in UTF-16 units after trimming.</summary>
    public const int MaxQueryLength = 256;

    /// <summary>Most <c>from</c> values.</summary>
    public const int MaxSenders = 20;

    /// <summary>Longest cursor in characters (base64url, unpadded).</summary>
    public const int MaxCursorLength = 1_024;

    /// <summary>Default <c>limit</c>.</summary>
    public const int DefaultLimit = 20;

    /// <summary>Largest <c>limit</c>.</summary>
    public const int MaxLimit = 50;
}

/// <summary>
/// <c>Yanki:Operations</c>: minute metrics, client error intake, retention and the loss audit (T11, T12, K11 c). Read by
/// m3-ops (and by the <c>/sync</c> endpoint through <c>ILossAuditRecorder.Enabled</c>).
/// </summary>
public sealed class OperationsOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.OperationsSection;

    /// <summary>
    /// T12, P17 c: the loss audit. Off by default, on for the pilot; while off nothing is recorded and no path does any
    /// work for it. Read once at start.
    /// </summary>
    public bool LossAuditEnabled { get; set; }

    /// <summary>K11 (c): days <c>metrics_1m</c> rows are kept.</summary>
    [Range(1, 3_650)]
    public int MetricsRetentionDays { get; set; } = 30;

    /// <summary>K11 (c): days <c>client_errors</c> rows are kept.</summary>
    [Range(1, 3_650)]
    public int ClientErrorRetentionDays { get; set; } = 30;

    /// <summary>Days <c>loss_audits</c> rows are kept.</summary>
    [Range(1, 3_650)]
    public int LossAuditRetentionDays { get; set; } = 30;

    /// <summary>T11: days jobs that succeeded are kept.</summary>
    [Range(1, 3_650)]
    public int CompletedJobRetentionDays { get; set; } = 7;

    /// <summary>Days jobs that ended dead or cancelled are kept for the operator (P20), after <c>completed_at</c>.</summary>
    [Range(1, 3_650)]
    public int FailedJobRetentionDays { get; set; } = 30;

    /// <summary>How often the retention sweeper runs (minutes).</summary>
    [Range(1, 1_440)]
    public int RetentionSweepIntervalMinutes { get; set; } = 60;

    /// <summary>How often a node writes its minute metrics (seconds); rows are per minute whatever this says.</summary>
    [Range(10, 600)]
    public int MetricsFlushIntervalSeconds { get; set; } = 60;

    /// <summary>The client error bucket, one per user and node: reports per minute.</summary>
    [Range(0.1, 100_000d)]
    public double ClientErrorsPerMinute { get; set; } = 10;

    /// <summary>Burst of the client error bucket.</summary>
    [Range(1, 100_000)]
    public int ClientErrorBurst { get; set; } = 20;

    /// <summary>Largest client error report body in bytes (<c>413</c> above it); the stored text is cut further by the scrubber.</summary>
    [Range(1_024, 1_048_576)]
    public int MaxClientErrorBytes { get; set; } = 16_384;

    /// <summary>
    /// The fault drill, for the restart rehearsal only (never set in normal operation): when above 0, the node fails
    /// this many seconds after it started, through the path a failed background service takes (the host stops and the
    /// process ends with exit code 4, T11), once per process. 0, the default, registers nothing. A node with it set says
    /// so at start (Warning) and <c>yanki doctor</c> reports it as an error. Read once at start.
    /// </summary>
    [Range(0, 3_600)]
    public int FaultDrillAfterSeconds { get; set; }
}

/// <summary>Rules shared by the rate options (P15 c).</summary>
public static class RateAnnouncement
{
    /// <summary>
    /// The value a rate option is announced with in <c>Welcome.limits</c>: the rate rounded up to a whole number, at
    /// least 1. The announcement is an upper bound for the client's pace; the binding answer is <c>RATE_LIMITED</c> and
    /// its <c>retryAfterMs</c>.
    /// </summary>
    /// <param name="ratePerSecond">A positive rate.</param>
    public static uint ToWelcome(double ratePerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ratePerSecond);
        double rounded = Math.Ceiling(ratePerSecond);
        return rounded >= uint.MaxValue ? uint.MaxValue : Math.Max(1u, (uint)rounded);
    }
}
