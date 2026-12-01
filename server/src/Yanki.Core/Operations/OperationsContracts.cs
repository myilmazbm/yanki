using Yanki.Core.Domain;

namespace Yanki.Core.Operations;

/// <summary>
/// M3 (T11, K10, K11 c): the operational reads of the admin panel. Implemented by m3-ops in
/// <c>Yanki.Data/Operations</c>; called by the admin endpoints (<c>Yanki.Server/Endpoints/Admin</c>, m3-admin-api), which
/// check the <c>AuthzAction</c> first. Nodes come from <c>IClusterNodeRegistry</c>, search status from
/// <c>Yanki.Core.Search.ISearchNodeStatusStore</c>. Singleton, thread-safe; every read is bounded and keyset-paged.
/// Transient failures throw <c>Yanki.Core.Data.DataUnavailableException</c>.
/// </summary>
public interface IOperationsReader
{
    /// <summary>Minute rows (<c>metrics_1m</c>) of the named series in <c>[fromUtc, toUtc)</c>, by bucket then node; at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<MetricRow>> ReadMetricsAsync(IReadOnlyCollection<string> names, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken cancellationToken) =>
        throw Pending();

    /// <summary>The series names that have rows in <c>[fromUtc, toUtc)</c>.</summary>
    Task<IReadOnlyList<string>> ReadMetricNamesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken) => throw Pending();

    /// <summary>Client error reports, newest received first, before the opaque position; at most <paramref name="limit"/>.</summary>
    Task<ClientErrorPage> ReadClientErrorsAsync(ClientErrorFilter filter, int limit, CancellationToken cancellationToken) => throw Pending();

    /// <summary>
    /// One page of the loss audit rows of a UTC day (one per session), by session id, after <paramref name="after"/>
    /// (P20 a): a keyset page along the table's clustered key <c>(day, session_id)</c>, so a day of any size is read
    /// page by page and never whole.
    /// </summary>
    Task<LossAuditPage> ReadLossAuditAsync(DateOnly day, LossAuditPosition? after, int limit, CancellationToken cancellationToken) => throw Pending();

    /// <summary>Audit log rows, newest first, optionally of one action prefix or one target; keyset-paged.</summary>
    Task<AuditLogPage> ReadAuditLogAsync(AuditLogFilter filter, int limit, CancellationToken cancellationToken) => throw Pending();

    /// <summary>Jobs, newest first, optionally of one state; keyset-paged.</summary>
    Task<JobPage> ReadJobsAsync(JobState? state, Guid? beforeId, int limit, CancellationToken cancellationToken) => throw Pending();

    /// <summary>The refusal of a member m3-ops has not written yet.</summary>
    private static NotSupportedException Pending() => new("The operations reads are not implemented yet (m3-ops).");
}

/// <summary>
/// M3 (T11): where accepted client error reports go. Implemented by m3-ops; called by the intake endpoint (m3-ops) after
/// it scrubbed the report (no token, message body or personal data is stored). Only enqueues; the writer batches.
/// </summary>
public interface IClientErrorSink
{
    /// <summary>Accepts one scrubbed report; false when the node's queue is full (the endpoint answers 503).</summary>
    bool TryAccept(ClientErrorReport report);
}

/// <summary>One scrubbed client error report as it is stored (<c>client_errors</c>).</summary>
/// <param name="UserId">The session's user.</param>
/// <param name="SessionId">The session (not stored when the schema has no column; used for the loss audit).</param>
/// <param name="OccurredAt">The client's clock: never trusted for order.</param>
/// <param name="ReceivedAt">The server clock.</param>
/// <param name="Platform">The client platform.</param>
/// <param name="AppVersion">The client version.</param>
/// <param name="Kind">A classifier from the closed set of the intake (<c>ClientErrorKinds</c>).</param>
/// <param name="Message">The scrubbed message text.</param>
/// <param name="Stack">The scrubbed stack, when any.</param>
/// <param name="Context">A scrubbed JSON object, when any.</param>
public sealed record ClientErrorReport(
    Guid UserId,
    Guid SessionId,
    DateTime OccurredAt,
    DateTime ReceivedAt,
    DevicePlatform Platform,
    string? AppVersion,
    string Kind,
    string Message,
    string? Stack,
    string? Context)
{
    /// <summary>Never the message, the stack or the context.</summary>
    public override string ToString() => $"ClientErrorReport {{ Kind = {Kind}, Platform = {Platform} }}";
}

/// <summary>One stored minute row (<c>metrics_1m</c>).</summary>
public sealed record MetricRow(DateTime Bucket, string NodeId, string Name, long Count, double Sum, double Min, double Max, double? P50, double? P95, double? P99);

/// <summary>Which client errors to read.</summary>
/// <param name="Kind">Only this kind; null = all.</param>
/// <param name="From">Received at or after; null = no bound.</param>
/// <param name="To">Received before; null = no bound.</param>
/// <param name="Before">The opaque position of the previous page; null for the first.</param>
public sealed record ClientErrorFilter(string? Kind, DateTime? From, DateTime? To, ClientErrorPosition? Before);

/// <summary>A keyset position in the client error list (received time, then id).</summary>
public readonly record struct ClientErrorPosition(DateTime ReceivedAt, Guid Id);

/// <summary>One stored client error.</summary>
public sealed record ClientErrorRecord(
    Guid Id,
    Guid? UserId,
    DateTime OccurredAt,
    DateTime ReceivedAt,
    DevicePlatform Platform,
    string? AppVersion,
    string Kind,
    string Message,
    string? Stack,
    string? Context)
{
    /// <summary>Never the message, the stack or the context.</summary>
    public override string ToString() => $"ClientErrorRecord {{ Id = {Id}, Kind = {Kind} }}";
}

/// <summary>A page of client errors.</summary>
public sealed record ClientErrorPage(IReadOnlyList<ClientErrorRecord> Errors, ClientErrorPosition? Next);

/// <summary>
/// One loss audit row (P17 c, P18 a, P20). <see cref="LastSeenAtLeast"/> is the later of the first sighting and the last
/// completion report (no column keeps the time of a digest request): a lower bound of the session's last sighting that
/// day, not a separate column.
/// </summary>
public sealed record LossAuditDayRow(
    DateOnly Day,
    Guid SessionId,
    Guid UserId,
    DevicePlatform Platform,
    string? AppVersion,
    DateTime FirstSeenAt,
    DateTime LastSeenAtLeast,
    int Requests,
    int AuditsCompleted,
    DateTime? LastCompletedAt,
    int ConversationsChecked,
    int Mismatches,
    int FailedOperations)
{
    /// <summary>A day row counts toward exit criterion 8 only with at least one completed audit and no mismatch.</summary>
    public bool Complete => AuditsCompleted > 0 && Mismatches == 0;
}

/// <summary>A keyset position in one day's loss audit rows: the last session listed.</summary>
public readonly record struct LossAuditPosition(Guid SessionId);

/// <summary>A page of one day's loss audit rows.</summary>
/// <param name="Rows">By session id.</param>
/// <param name="Next">Where the next page starts; null on the last page.</param>
public sealed record LossAuditPage(IReadOnlyList<LossAuditDayRow> Rows, LossAuditPosition? Next);

/// <summary>Which audit log rows to read.</summary>
/// <param name="ActionPrefix">Only actions starting with this (<c>message.</c>, <c>team.</c>); null = all.</param>
/// <param name="TargetType">Only this target type; null = all.</param>
/// <param name="TargetId">Only this target id (with <paramref name="TargetType"/>); null = all.</param>
/// <param name="Before">The previous page's position; null for the first.</param>
public sealed record AuditLogFilter(string? ActionPrefix, string? TargetType, string? TargetId, AuditLogPosition? Before);

/// <summary>A keyset position in the audit log (time, then id).</summary>
public readonly record struct AuditLogPosition(DateTime At, Guid Id);

/// <summary>One audit log row (append only).</summary>
public sealed record AuditLogRecord(Guid Id, DateTime At, Guid? ActorId, string? ActorName, string Action, string? TargetType, string? TargetId, string? Data)
{
    /// <summary>Never the actor name or the data.</summary>
    public override string ToString() => $"AuditLogRecord {{ Id = {Id}, Action = {Action} }}";
}

/// <summary>A page of the audit log.</summary>
public sealed record AuditLogPage(IReadOnlyList<AuditLogRecord> Rows, AuditLogPosition? Next);

/// <summary>One job as the admin panel lists it (never its payload).</summary>
public sealed record JobRecord(Guid Id, string Type, JobState State, int Attempts, int MaxAttempts, DateTime RunAt, DateTime CreatedAt, DateTime? CompletedAt, string? LastError);

/// <summary>A page of jobs.</summary>
public sealed record JobPage(IReadOnlyList<JobRecord> Jobs, Guid? NextBeforeId);

/// <summary>
/// The closed set of client error report kinds the intake accepts (T11; also the tag set of
/// <c>yanki.ops.client_errors</c>). Anything else is <c>400 bad_request</c>.
/// </summary>
public static class ClientErrorKinds
{
    /// <summary>An unhandled exception in the client.</summary>
    public const string Unhandled = "unhandled";

    /// <summary>The WebSocket closed with an unexpected code.</summary>
    public const string WebSocketClose = "ws_close";

    /// <summary>An operation of the queue fell into a permanent failure (T14 rule 5).</summary>
    public const string OperationFailed = "operation_failed";

    /// <summary>A loss audit digest still differed after the one refill (T12).</summary>
    public const string AuditMismatch = "audit_mismatch";

    /// <summary>The client finished a loss audit: the completion report (T12, P17 c); carries the counts.</summary>
    public const string AuditCompleted = "audit_completed";

    /// <summary>A browser Content-Security-Policy violation.</summary>
    public const string CspViolation = "csp_violation";

    /// <summary>A lazily loaded chunk could not be loaded (P17 f).</summary>
    public const string ChunkLoad = "chunk_load";

    /// <summary>Every kind, for validation.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Unhandled, WebSocketClose, OperationFailed, AuditMismatch, AuditCompleted, CspViolation, ChunkLoad];
}
