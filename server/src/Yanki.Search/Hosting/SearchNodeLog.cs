using Microsoft.Extensions.Logging;

namespace Yanki.Search.Hosting;

/// <summary>
/// m3-search-node's log lines (ids 3600–3699, <c>YankiLogEventIds.SearchNodeFirst</c>). No message body, no user or
/// conversation id: counts, positions as change ids, and reasons from closed sets.
/// </summary>
internal static partial class SearchNodeLog
{
    [LoggerMessage(EventId = 3600, Level = LogLevel.Error, Message = "No search index engine is registered; the search node stays not ready.")]
    public static partial void NoEngine(ILogger logger);

    [LoggerMessage(EventId = 3601, Level = LogLevel.Information, Message = "Search index {Generation} opened: {Documents} documents, change cursor {ChangeId}.")]
    public static partial void Opened(ILogger logger, string generation, long documents, long changeId);

    [LoggerMessage(EventId = 3602, Level = LogLevel.Warning, Message = "The search node is behind the change table's retention ({Reason}); it takes no queries and rebuilds.")]
    public static partial void BehindRetention(ILogger logger, string reason);

    [LoggerMessage(EventId = 3603, Level = LogLevel.Information, Message = "Search rebuild started into {Generation}; change start {ChangeStart}.")]
    public static partial void RebuildStarted(ILogger logger, string generation, long changeStart);

    [LoggerMessage(EventId = 3604, Level = LogLevel.Information, Message = "Search rebuild scanned {Documents} documents in {Seconds:F0} s; catching up.")]
    public static partial void RebuildScanned(ILogger logger, long documents, double seconds);

    [LoggerMessage(EventId = 3605, Level = LogLevel.Information, Message = "Search rebuild completed: {Generation} is current with {Documents} documents after {Seconds:F0} s.")]
    public static partial void RebuildCompleted(ILogger logger, string generation, long documents, double seconds);

    [LoggerMessage(EventId = 3606, Level = LogLevel.Error, Message = "Search rebuild failed; the previous index (if any) stays current.")]
    public static partial void RebuildFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3607, Level = LogLevel.Warning, Message = "The search feed found {Messages} message(s) in {Ranges} range(s) missed by its window and indexed them.")]
    public static partial void Repaired(ILogger logger, int messages, int ranges);

    [LoggerMessage(EventId = 3608, Level = LogLevel.Warning, Message = "The search feed could not read SQL; it retries.")]
    public static partial void FeedUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3609, Level = LogLevel.Information, Message = "Search index switched from {Previous} to {Current}.")]
    public static partial void Switched(ILogger logger, string previous, string current);

    [LoggerMessage(EventId = 3610, Level = LogLevel.Warning, Message = "The old search index directory {Generation} could not be deleted yet; it is retried at the next open or switch of the index, or the next rebuild.")]
    public static partial void DeleteFailed(ILogger logger, string generation, Exception? exception);

    [LoggerMessage(EventId = 3611, Level = LogLevel.Information, Message = "Swept {Rows} message_changes row(s).")]
    public static partial void Swept(ILogger logger, int rows);

    [LoggerMessage(EventId = 3612, Level = LogLevel.Warning, Message = "The message_changes sweep failed; it runs again at the next interval.")]
    public static partial void SweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3613, Level = LogLevel.Warning, Message = "Writing the search node status failed; it is written again shortly.")]
    public static partial void StatusFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3614, Level = LogLevel.Error, Message = "The search node failed; it retries in {Seconds} s.")]
    public static partial void NodeFailed(ILogger logger, int seconds, Exception exception);

    [LoggerMessage(EventId = 3615, Level = LogLevel.Information, Message = "A search rebuild is already running in another process; waiting for it.")]
    public static partial void RebuildBusy(ILogger logger);

    [LoggerMessage(EventId = 3616, Level = LogLevel.Warning, Message = "The search index {Generation} cannot be read by this version; it is rebuilt.")]
    public static partial void Unreadable(ILogger logger, string generation, Exception exception);

    [LoggerMessage(EventId = 3617, Level = LogLevel.Information, Message = "Deleted-text purge of {Generation} started; the oldest waiting deletion is {AgeHours:F1} h old.")]
    public static partial void PurgeStarted(ILogger logger, string generation, double ageHours);

    [LoggerMessage(EventId = 3618, Level = LogLevel.Information, Message = "Deleted-text purge of {Generation} completed in {Seconds:F0} s.")]
    public static partial void PurgeCompleted(ILogger logger, string generation, double seconds);

    [LoggerMessage(EventId = 3619, Level = LogLevel.Error, Message = "Deleted-text purge of {Generation} failed; it is retried in {RetryHours:F1} h.")]
    public static partial void PurgeFailed(ILogger logger, string generation, double retryHours, Exception exception);

    [LoggerMessage(EventId = 3620, Level = LogLevel.Warning, Message = "Deleted-text purge of {Generation} left a segment with deletions unrewritten (merges kept holding it); it is retried in {RetryHours:F1} h.")]
    public static partial void PurgeIncomplete(ILogger logger, string generation, double retryHours);

    [LoggerMessage(EventId = 3621, Level = LogLevel.Information, Message = "Search index {Generation} warmed up: {Segments} segments, {Documents} documents; time summaries in {SummarySeconds:F1} s, doc values and term dictionaries read in {ReadSeconds:F1} s.")]
    public static partial void WarmedUp(ILogger logger, string generation, int segments, long documents, double summarySeconds, double readSeconds);

    [LoggerMessage(EventId = 3622, Level = LogLevel.Warning, Message = "Search index {Generation}: the warm-up's read limit of {LimitSeconds} s ran out after {SegmentsRead} of {Segments} segments (time summaries all done in {SummarySeconds:F1} s, reading {ReadSeconds:F1} s); the node serves anyway, the first queries on the rest read from disk.")]
    public static partial void WarmUpLimited(ILogger logger, string generation, int segmentsRead, int segments, double summarySeconds, double readSeconds, int limitSeconds);

    [LoggerMessage(EventId = 3623, Level = LogLevel.Warning, Message = "The search feed's repair found no row for {Seqs} seq(s) below a committed seq; each got a seq placeholder, so the conversation's count completes.")]
    public static partial void SeqPlaceholders(ILogger logger, int seqs);

    [LoggerMessage(EventId = 3624, Level = LogLevel.Warning, Message = "Search feed configuration: {Problem}")]
    public static partial void RecheckMargin(ILogger logger, string problem);
}
