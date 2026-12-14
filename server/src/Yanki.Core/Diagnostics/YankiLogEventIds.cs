namespace Yanki.Core.Diagnostics;

/// <summary>
/// M3: the log event id range of each wave-1 server package (m3-contracts-seams); M4 and M5 added theirs (M5: 5000–5799,
/// the lead's P6; constants added by m5-schema). A package numbers its
/// <c>LoggerMessage</c> events inside its own range only, so that sixteen packages never collide and an operator can
/// tell the area of an event from its id. Ids below 3000 belong to M0–M2 code and stay where they are (M4 moved the few
/// that two areas shared: every id names one event, <c>EventLogEventIdTests</c> keeps it so). Logs carry no
/// token, password, personal data or message body, and no user–conversation pair (docs/m3-plan.md §4).
/// </summary>
public static class YankiLogEventIds
{
    /// <summary>m3-chat: business rules, the rule table, chat endpoint bodies (3000–3099).</summary>
    public const int ChatFirst = 3000;

    /// <summary>m3-teams: team and channel use cases and SQL (3100–3199).</summary>
    public const int TeamsFirst = 3100;

    /// <summary>m3-users: the user directory (3200–3299).</summary>
    public const int UsersFirst = 3200;

    /// <summary>m3-message-data: the message SQL paths (3300–3399).</summary>
    public const int MessageDataFirst = 3300;

    /// <summary>
    /// m3-hub: the hub's M3 requests, hints and resyncs (3400–3499; the large-gap Information line of P14 a is here). Since
    /// M4 (m4-event-ids) also the M2 inbound pipeline's lines 3401–3404, which shared 2101 and 2103–2105 with the sessions,
    /// and its removed-setting warning 3405, which was 2111 inside the sessions' range (2100–2199).
    /// </summary>
    public const int HubFirst = 3400;

    /// <summary>m3-search-index: the index (3500–3599).</summary>
    public const int SearchIndexFirst = 3500;

    /// <summary>m3-search-node: feed, rebuild, status, <c>yanki search</c> (3600–3699).</summary>
    public const int SearchNodeFirst = 3600;

    /// <summary>m3-search-query: the search service, its listener and the api node's search path (3700–3799).</summary>
    public const int SearchQueryFirst = 3700;

    /// <summary>m3-ops: metrics writer, client error intake, retention, loss audit (3800–3899).</summary>
    public const int OperationsFirst = 3800;

    /// <summary>
    /// M4 (m4-bind-refused): a listener's bind was refused (10013, 10048) and the node does not start; one line naming the
    /// address, the setting and the cure. Next to the node's other ends of the process (3851 a failed service, 3852 and 3853
    /// the fault drill) in the operations range.
    /// </summary>
    public const int ListenerBindRefused = OperationsFirst + 54;

    /// <summary>
    /// M4 (m4-lab2-findings): the node is not ready (<c>/readyz</c> answers 503), or the set of its failing readiness checks
    /// changed; written when the set changes, never per probe. Always a Warning: a node that should be ready is not (an
    /// expected not-ready state, a start inside its grace or a drain alone, is <see cref="ReadinessNotReadyExpected"/>).
    /// </summary>
    public const int ReadinessNotReady = OperationsFirst + 55;

    /// <summary>M4 (m4-lab2-findings): the node is still not ready; at most one reminder per ten minutes.</summary>
    public const int ReadinessStillNotReady = OperationsFirst + 56;

    /// <summary>
    /// M4 (m4-lab2-findings): the node is ready: at the process's first ready answer (once per start) and again after a
    /// <see cref="ReadinessNotReady"/> Warning. Information, and the one Information line of readiness the Application log
    /// admits (by this id): a 3855 of a node is closed by that node's next 3857, also across a restart.
    /// </summary>
    public const int ReadinessReady = OperationsFirst + 57;

    /// <summary>
    /// M4 (m4-lab2-findings, fix round): a failing readiness check threw; its exception, written once with the change line
    /// (<see cref="ReadinessNotReady"/>) at Information, so the JSON log keeps the message and the stack.
    /// </summary>
    public const int ReadinessCheckThrew = OperationsFirst + 58;

    /// <summary>
    /// M4 (m4-lab2-findings, the lead's decision): the node is not ready in a state that is expected (before it was first
    /// ready, inside the start's grace; or a requested stop's drain alone). Information: the JSON log only.
    /// </summary>
    public const int ReadinessNotReadyExpected = OperationsFirst + 59;

    /// <summary>
    /// M4 (m4-lab2-findings, the lead's decision): the node is ready after a not-ready stretch for which no
    /// <see cref="ReadinessNotReady"/> Warning was written, after the process's first ready answer (a drain that ended
    /// without a stop, a held minute of expected sets only). Information: the JSON log only; it closes nothing in the
    /// Application log.
    /// </summary>
    public const int ReadinessReadyUnwarned = OperationsFirst + 60;

    /// <summary>m3-admin-api: the admin endpoints (3900–3999).</summary>
    public const int AdminFirst = 3900;

    /// <summary>
    /// M4, the files module (4000–4099), split into sub-ranges: m4-files-store's share monitor 4000–4009 (this constant),
    /// m4-files-upload <see cref="FileUploadsFirst"/>, m4-files-download <see cref="FileDownloadsFirst"/>, m4-files-sweeper
    /// <see cref="FileSweeperFirst"/> (docs/operations.md §13.7). A sub-range is <see cref="FilesSubRangeSize"/> ids wide
    /// (the share monitor's 10), not <see cref="RangeSize"/>. 4100–4199 belong to the M1 directory code (Yanki.Identity)
    /// and stay where they are.
    /// </summary>
    public const int FilesStoreFirst = 4000;

    /// <summary>
    /// M4 (m4-lab2-findings, the lead's decision): the file share is available: at the process's first passing check (once
    /// per start) and again after the share monitor's Warning 4000. Information, and admitted into the Application log by
    /// this id: a 4000 of a node is closed by that node's next 4001, also across a restart.
    /// </summary>
    public const int FileShareAvailableAgain = FilesStoreFirst + 1;

    /// <summary>
    /// M4, m4-files-upload: the upload endpoints and protocol (4010–4039, <see cref="FilesSubRangeSize"/> ids): 4010 a share
    /// failure, 4011 a complete that found neither object, 4012 a part request ended for a stalled body (m4-upload-stall).
    /// </summary>
    public const int FileUploadsFirst = 4010;

    /// <summary>M4, m4-files-download: the download and preview endpoints (4040–4069, <see cref="FilesSubRangeSize"/> ids).</summary>
    public const int FileDownloadsFirst = 4040;

    /// <summary>M4, m4-files-sweeper: the file sweeper (4070–4099, <see cref="FilesSubRangeSize"/> ids).</summary>
    public const int FileSweeperFirst = 4070;

    /// <summary>
    /// Ids per sub-range of the files module's range (upload, download, sweeper); the share monitor's sub-range at
    /// <see cref="FilesStoreFirst"/> is 10 wide. <c>First + RangeSize</c> is not the bound of these sub-ranges.
    /// </summary>
    public const int FilesSubRangeSize = 30;

    /// <summary>
    /// M4, m4-files-scan: the check job, the scanner, its proof and Defender's status (4300–4399; in use 4300–4323, all in
    /// <c>FileScanTelemetry</c>). m4-files-av added 4319 (an automatic proof failed), 4320 (the file system refused content
    /// as infected), 4321 (content gone from a reachable share), 4322 (the automatic proof cannot run) and 4323 (the node's
    /// own proof call is stuck); docs/operations.md §13.7 and §14.6 list them.
    /// </summary>
    public const int FileScanFirst = 4300;

    /// <summary>M4, m4-files-message: the verdict's publication job and the file policy of <c>Welcome</c> (4700–4799).</summary>
    public const int FileMessagesFirst = 4700;

    /// <summary>M4, m4-updates-server: the desktop update store and routes (4900–4999).</summary>
    public const int DesktopUpdatesFirst = 4900;

    /// <summary>M5 (the lead's P6): calls: the state machine, the call endpoints, the hints (5000–5099; m5-calls).</summary>
    public const int CallsFirst = 5000;

    /// <summary>M5: the call jobs (ring deadline, re-announce, reconciliation) and the call card (5100–5199; m5-calls-jobs).</summary>
    public const int CallJobsFirst = 5100;

    /// <summary>M5: meetings: creation, joining, host controls, webinars (5200–5299; m5-meetings).</summary>
    public const int MeetingsFirst = 5200;

    /// <summary>M5: the LiveKit integration: token, room service, webhook, node registry and health (5300–5399; m5-livekit).</summary>
    public const int LiveKitFirst = 5300;

    /// <summary>M5: the signalling proxy (5400–5499; m5-media-proxy). No line carries a signalling address's query.</summary>
    public const int MediaProxyFirst = 5400;

    /// <summary>M5: push: registration, the rule, the sender (5500–5599; m5-push-core).</summary>
    public const int PushFirst = 5500;

    /// <summary>M5: the push relay (5600–5699; m5-push-relay).</summary>
    public const int PushRelayFirst = 5600;

    /// <summary>M5: the admin panel's media screens (5700–5799; m5-admin-media).</summary>
    public const int AdminMediaFirst = 5700;

    /// <summary>Ids per range of a package (every constant above except the files module's sub-ranges, see <see cref="FilesSubRangeSize"/>).</summary>
    public const int RangeSize = 100;
}
