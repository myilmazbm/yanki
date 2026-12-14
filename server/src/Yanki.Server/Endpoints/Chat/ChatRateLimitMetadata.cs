namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// The per-user bucket an endpoint draws from (docs/protocol.md "Sınırlar ve hız", K9; M3: "Sınırlar ve hız (M3)"). Endpoint metadata only: the buckets are not ASP.NET rate-limiter policies, because the protocol
/// orders the bucket after checks that must not spend it (an existing DM or the same group key answers
/// <c>200</c> without touching the bucket). The handler (m2-chat) reads this metadata, or knows its bucket,
/// and answers <c>429 rate_limited</c> with <c>Retry-After</c> at the documented step.
/// </summary>
/// <param name="Bucket">The bucket.</param>
public sealed record ChatRateLimitMetadata(ChatRateBucket Bucket);

/// <summary>Per-user HTTP buckets of the chat API (sizes in <c>ChatOptions</c>).</summary>
public enum ChatRateBucket
{
    /// <summary>New conversations (<c>201</c> only): <c>ChatOptions.ConversationCreatesPerMinute</c>.</summary>
    ConversationCreate = 0,

    /// <summary>Member-add requests: <c>ChatOptions.MemberAddsPerMinute</c>.</summary>
    MemberAdd = 1,

    /// <summary>
    /// M3 (P6): the management bucket, one per user, shared by every team and channel management write and
    /// <c>PUT …/settings</c>: <c>TeamsOptions.ManagementWritesPerMinute</c>, <c>ManagementBurst</c> (m3-teams). Team and
    /// channel creation draw from <see cref="ConversationCreate"/> instead.
    /// </summary>
    Management = 2,

    /// <summary>M3 (T3): reaction detail reads: <c>ChatOptions.ReactionDetailRequestsPerMinute</c>, <c>ReactionDetailBurst</c> (m3-chat).</summary>
    ReactionDetail = 3,

    /// <summary>M3 (T7): directory reads, resolve and search together: <c>UserDirectoryOptions</c> (m3-users).</summary>
    Directory = 4,

    /// <summary>M3 (T10): searches: <c>SearchOptions.RequestsPerSecond</c>, <c>Burst</c> (m3-search-query).</summary>
    Search = 5,

    /// <summary>M3 (T12): loss audit digests: <c>ChatOptions.LossAuditRequestsPerDay</c> (m3-chat).</summary>
    LossAudit = 6,

    /// <summary>M3 (T11): client error reports: <c>OperationsOptions.ClientErrorsPerMinute</c>, <c>ClientErrorBurst</c> (m3-ops).</summary>
    ClientError = 7,

    /// <summary>
    /// M5 (T3): call starts and link meeting creations (<c>201</c> only; an answer with a live call or a repeated
    /// request id does not draw): <c>MediaOptions.CallStartsPerMinute</c>, <c>CallStartBurst</c> (m5-calls; defaults in <c>CallContract</c>).
    /// </summary>
    CallStart = 8,

    /// <summary>
    /// M5 (T2): every other call write (accept, decline, cancel, leave, end, join, locate, the host controls):
    /// <c>MediaOptions.CallRequestsPerSecond</c>, <c>CallRequestBurst</c> (m5-calls; defaults in <c>CallContract</c>).
    /// </summary>
    CallRequest = 9,
}
