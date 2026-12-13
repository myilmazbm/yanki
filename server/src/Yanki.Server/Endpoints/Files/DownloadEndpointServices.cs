using Microsoft.AspNetCore.Http.HttpResults;
using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Data;
using Yanki.Data.FileDownloads;
using Yanki.Files;
using Yanki.Files.Scanning;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Files;

/// <summary>
/// Everything the download handler bodies depend on, injected as one parameter so that adding a dependency never
/// changes a frozen handler signature. m4-files-download owns this file. Singleton, registered by
/// <see cref="FileEndpoints.AddYankiFileEndpoints"/> (<c>ActivatorUtilities</c>): every parameter is a service the host
/// already has (SQL from <c>AddYankiData</c>, the store, the share status and the policy reader from <c>AddYankiFiles</c>),
/// so no registration of its own is needed; the authorization read is a stateless class over the connection source.
/// </summary>
public sealed partial class DownloadEndpointServices(
    TimeProvider time,
    ILogger<DownloadEndpointServices> logger,
    SqlConnectionSource connections,
    IBlobStore blobs,
    IFileShareStatus share,
    FilePolicyReader policy,
    FileContentLoss? loss = null)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of these endpoints (the reason of a 503 or 409 the client cannot explain; never a file name).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The one authorization read per request (membership, visibility bound, message, binding, thumbnail).</summary>
    public SqlAttachmentDownloadReader Reader { get; } = new(connections ?? throw new ArgumentNullException(nameof(connections)));

    /// <summary>Where the bytes are.</summary>
    public IBlobStore Blobs { get; } = blobs ?? throw new ArgumentNullException(nameof(blobs));

    /// <summary>This node's view of the share: <c>503</c> while it is down or not configured.</summary>
    public IFileShareStatus Share { get; } = share ?? throw new ArgumentNullException(nameof(share));

    /// <summary>
    /// Ends a file harmful when the file system refuses its stored object as infected at the open (m4-files-av (d) 1); null
    /// on a host without the scanning module (the open then answers 503 as any other share error).
    /// </summary>
    public FileContentLoss? Loss { get; } = loss;

    /// <summary>The file policy (K5: unscanned downloads), read on each request that needs it, through the reader's own cache.</summary>
    public FilePolicyReader Policy { get; } = policy ?? throw new ArgumentNullException(nameof(policy));

    /// <summary>One line per second for the SQL 503s of both endpoints together (<see cref="DataFailureLog"/>).</summary>
    public LogRateGate UnavailableGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>
    /// One line per second for the share 503s of both endpoints together, and for the responses cut because the store
    /// became unavailable after they started (event 4040).
    /// </summary>
    public LogRateGate ShareGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>One line per second for the content faults of both endpoints together (event 4041), apart from the 503s.</summary>
    public LogRateGate ContentGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>Answers a transient SQL failure: logs why (rate-limited) and returns <c>503 unavailable</c>.</summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return ChatProblems.Unavailable();
    }

    /// <summary>Answers a share that cannot be read: logs it (rate-limited) and returns <c>503 unavailable</c>.</summary>
    internal ProblemHttpResult ShareUnavailable(string site, string reason)
    {
        if (ShareGate.TryEnter(out long suppressed))
        {
            LogShareUnavailable(Logger, site, reason, Answered503, suppressed);
        }

        return ChatProblems.Unavailable();
    }

    /// <summary>
    /// Counts a response whose source the store reported unavailable after the response had started (m4-share-outage-polish,
    /// the lead's decision 1): the caller cuts the connection; this writes event 4040 through the same gate as the 503s of
    /// both endpoints (one line per second, the rest counted in the next line's <c>Suppressed</c>), nothing per request.
    /// </summary>
    internal void ShareCut(string site)
    {
        if (ShareGate.TryEnter(out long suppressed))
        {
            LogShareUnavailable(Logger, site, CutReason, CutOutcome, suppressed);
        }
    }

    private const string Answered503 = "answered 503";
    private const string CutReason = "read failed after the response started";
    private const string CutOutcome = "connection cut";

    /// <summary>
    /// Logs a stored object that does not match its row (missing, or another length): the request is answered
    /// <paramref name="answered"/> (the file <c>409 file_unavailable</c>, the preview <c>404</c>), the operator has to look.
    /// Names the attachment id, never the name or the user.
    /// </summary>
    internal void ContentFault(string site, Guid attachmentId, string fault, int answered)
    {
        if (ContentGate.TryEnter(out long suppressed))
        {
            LogContentFault(Logger, site, attachmentId, fault, answered, suppressed);
        }
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileDownloadsFirst, Level = LogLevel.Warning,
        Message = "{Site}: the file share cannot be read ({Reason}), {Outcome}; {Suppressed} more since the last line.")]
    private static partial void LogShareUnavailable(ILogger logger, string site, string reason, string outcome, long suppressed);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileDownloadsFirst + 1, Level = LogLevel.Warning,
        Message = "{Site}: the stored object of attachment {AttachmentId} does not match its row ({Fault}), answered {Answered}; {Suppressed} more since the last line.")]
    private static partial void LogContentFault(ILogger logger, string site, Guid attachmentId, string fault, int answered, long suppressed);
}
