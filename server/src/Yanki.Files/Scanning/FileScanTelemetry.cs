using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;

namespace Yanki.Files.Scanning;

/// <summary>
/// The file check job's instruments (meter <see cref="MeterName"/>). Every tag comes from a closed set: <c>outcome</c>
/// (<c>clean</c>, <c>harmful</c>, <c>failed</c>, <c>not_scanned</c>), <c>detail</c> (<c>none</c>, <c>part_mismatch</c>,
/// <c>scanner_error</c>, <c>timed_out</c>, <c>dead_lettered</c>, <c>no_proof</c>, <c>scanning_off</c>,
/// <c>content_missing</c>), <c>kind</c>
/// (<c>file</c>, <c>thumbnail</c>), <c>mode</c> (<c>hash</c>, <c>scan</c>).
/// </summary>
public static class FileScanMetrics
{
    /// <summary>The files module's meter.</summary>
    public const string MeterName = YankiInstruments.Meters.Files;

    /// <summary>Verdicts written, by outcome, detail and kind.</summary>
    public const string Verdicts = YankiInstruments.Files.Verdicts;

    /// <summary>One check's read (and scan) of a file, milliseconds, by mode.</summary>
    public const string CheckDuration = YankiInstruments.Files.CheckDuration;

    /// <summary>The provider call alone, milliseconds.</summary>
    public const string ScanDuration = YankiInstruments.Files.ScanDuration;

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> VerdictCounter = Meter.CreateCounter<long>(Verdicts, description: "File check verdicts written.");
    private static readonly Histogram<double> CheckHistogram = Meter.CreateHistogram<double>(CheckDuration, "ms", "Read, hash and (when scanning) scan of one file.");
    private static readonly Histogram<double> ScanHistogram = Meter.CreateHistogram<double>(ScanDuration, "ms", "The antimalware provider's call for one file.");

    /// <summary>Counts a written verdict.</summary>
    public static void Verdict(ScanStatus state, ScanDetail? detail, AttachmentKind kind) =>
        VerdictCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", Outcome(state)),
            new KeyValuePair<string, object?>("detail", Detail(detail)),
            new KeyValuePair<string, object?>("kind", kind == AttachmentKind.Thumbnail ? "thumbnail" : "file"));

    /// <summary>Records one check's duration.</summary>
    public static void Check(bool scanned, TimeSpan elapsed) =>
        CheckHistogram.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("mode", scanned ? "scan" : "hash"));

    /// <summary>Records one provider call's duration.</summary>
    public static void Scan(TimeSpan elapsed) => ScanHistogram.Record(elapsed.TotalMilliseconds);

    /// <summary>The <c>outcome</c> tag of a state.</summary>
    public static string Outcome(ScanStatus state) => state switch
    {
        ScanStatus.Clean => "clean",
        ScanStatus.Infected => "harmful",
        ScanStatus.Failed => "failed",
        ScanStatus.Skipped => "not_scanned",
        _ => "pending",
    };

    /// <summary>The <c>detail</c> tag of a detail.</summary>
    public static string Detail(ScanDetail? detail) => detail switch
    {
        null => "none",
        ScanDetail.PartMismatch => "part_mismatch",
        ScanDetail.ScannerError => "scanner_error",
        ScanDetail.TimedOut => "timed_out",
        ScanDetail.DeadLettered => "dead_lettered",
        ScanDetail.NoProof => "no_proof",
        ScanDetail.ScanningOff => "scanning_off",
        ScanDetail.ContentMissing => "content_missing",
        _ => "other",
    };
}

/// <summary>
/// The file check job's log events, ids 4300-4399 (<c>YankiLogEventIds.FileScanFirst</c>). Ids, states and node ids only: never a file name, a user or a conversation.
/// </summary>
internal static partial class FileScanLog
{
    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst, Level = LogLevel.Warning, Message = "File {AttachmentId} could not be scanned ({Detail}); it is never downloadable. Admin panel: files that could not be scanned.")]
    public static partial void CouldNotBeScanned(ILogger logger, Guid attachmentId, string detail);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 1, Level = LogLevel.Warning, Message = "File {AttachmentId} was found harmful; its content is removed from the share and the row and an audit line stay.")]
    public static partial void Harmful(ILogger logger, Guid attachmentId);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 2, Level = LogLevel.Warning, Message = "The content of harmful file {AttachmentId} could not be removed from the share now ({Error}); the sweeper removes it later.")]
    public static partial void HarmfulRemovalDeferred(ILogger logger, Guid attachmentId, string error);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 3, Level = LogLevel.Warning, Message = "No valid scanner proof on this node: {Reason}. Files are still given to the provider and a detection still ends them harmful; files in which it detects nothing end 'not scanned'. Run 'yanki doctor'.")]
    public static partial void NoValidProof(ILogger logger, string reason);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 4, Level = LogLevel.Warning, Message = "A file check attempt failed (attempt {Attempt} of {MaxAttempts}): {Error}")]
    public static partial void AttemptFailed(ILogger logger, int attempt, int maxAttempts, string error);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 5, Level = LogLevel.Warning, Message = "The direct publication of a verdict failed ({Error}); its publication job publishes it.")]
    public static partial void PublishLost(ILogger logger, string error);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 6, Level = LogLevel.Warning, Message = "The file check queue's maintenance failed ({Error}); it runs again shortly.")]
    public static partial void MaintenanceFailed(ILogger logger, string error);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 7, Level = LogLevel.Error, Message = "The file check job cannot run on this node: no verdict writer is registered. Completed uploads stay 'scanning'.")]
    public static partial void NoVerdictWriter(ILogger logger);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 8, Level = LogLevel.Information, Message = "The file check queue requeued {Stale} stale job(s) and handled {Orphans} pending file(s): ended past their deadline or dead-lettered, or given a job.")]
    public static partial void Maintained(ILogger logger, int stale, int orphans);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 9, Level = LogLevel.Warning, Message = "The verdict of file {AttachmentId} was not written: this worker's claim was taken over.")]
    public static partial void ClaimLost(ILogger logger, Guid attachmentId);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 11, Level = LogLevel.Warning, Message = "File {AttachmentId} could not be read from the share now ({Error}); it is checked again shortly, until its scan deadline.")]
    public static partial void ShareUnavailable(ILogger logger, Guid attachmentId, string error);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 12, Level = LogLevel.Information, Message = "A file check was interrupted by node shutdown; the file is given a new job (no attempt spent).")]
    public static partial void Interrupted(ILogger logger);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 13, Level = LogLevel.Warning, Message = "The scanner proof on this node expires at {ExpiresAt:u} (in {Days} day(s)); after that files end 'not scanned'. Run 'yanki doctor --prove-scanner' before then.")]
    public static partial void ProofExpiresSoon(ILogger logger, DateTime expiresAt, int days);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 14, Message = "Microsoft Defender's status on this node: {Status}.")]
    public static partial void DefenderStatus(ILogger logger, LogLevel level, string status);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 15, Level = LogLevel.Information, Message = "A verdict published directly could not complete its publication job ({Error}); the job publishes the same revision once more.")]
    public static partial void PublishJobNotCompleted(ILogger logger, string error);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 16, Level = LogLevel.Error, Message = "The antimalware provider call for file {AttachmentId} is stuck: it started at {StartedAt:u} and is still running at the file's scan deadline {Deadline:u}. The file ends 'could not be scanned'; the call cannot be cancelled and holds one of the node's scan slots until it returns. Restart the service.")]
    public static partial void ScanCallStuck(ILogger logger, Guid attachmentId, DateTimeOffset startedAt, DateTimeOffset deadline);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 17, Level = LogLevel.Warning, Message = "The antimalware provider call for file {AttachmentId} returned too late ({Verdict} after {Seconds} s): its verdict was discarded and the file's lasting state stands.")]
    public static partial void LateVerdictDiscarded(ILogger logger, Guid attachmentId, string verdict, long seconds);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 18, Level = LogLevel.Information, Message = "The scanner proof on this node was renewed by the node itself ({Reason}): the provider detected the test sample. Microsoft Defender records it as a detection (events 1116 and 1117, one protection history entry).")]
    public static partial void ProofRenewed(ILogger logger, string reason);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 19, Level = LogLevel.Warning, Message = "The node's automatic scanner proof failed ({Reason}); it is tried again after a pause that grows to {MaxMinutes} minutes, and this line is not repeated until a proof succeeds. Files in which the provider detects nothing end 'not scanned'; detections still count. Run 'yanki doctor'.")]
    public static partial void ProofRenewalFailing(ILogger logger, string reason, int maxMinutes);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 20, Level = LogLevel.Warning, Message = "The file system refused the content of file {AttachmentId} as infected at the {Site} step with Windows error {WindowsError} (225: the file contains a virus; 226: the virus was removed; 0: not given): the server's real-time protection detected it. The file ends harmful (audit line file.harmful, cause file-system); its protection history has the detection.")]
    public static partial void FileSystemInfected(ILogger logger, Guid attachmentId, string site, int windowsError);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 21, Level = LogLevel.Warning, Message = "The content of file {AttachmentId} disappeared from the share at the {Site} step while the share was reachable; the server's protection may have removed it: look at its protection history. The upload ended and the file could not be scanned.")]
    public static partial void ContentMissing(ILogger logger, Guid attachmentId, string site);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 22, Level = LogLevel.Warning, Message = "The node cannot renew its scanner proof by itself: {Reason}. Run 'yanki doctor --prove-scanner' or fix the cause.")]
    public static partial void ProofRenewalCannotRun(ILogger logger, string reason);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 23, Level = LogLevel.Error, Message = "The antimalware provider call of the node's own scanner proof is stuck: it started at {StartedAt:u} and is still running at {Deadline:u}. Files are still checked and ended at their deadline; the call cannot be cancelled and no new proof is attempted until it returns. Restart the service.")]
    public static partial void ProofCallStuck(ILogger logger, DateTimeOffset startedAt, DateTimeOffset deadline);

    [LoggerMessage(EventId = YankiLogEventIds.FileScanFirst + 10, Level = LogLevel.Information, Message = "Scanner proof attempt on node {NodeId}: detected {Detected}, buffer {Bytes} bytes, provider {Provider} {Version}.")]
    public static partial void ProofAttempt(ILogger logger, string nodeId, bool detected, long bytes, string provider, string version);
}
