using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>What one run of the check job did.</summary>
public enum CheckOutcome
{
    /// <summary>A verdict was written (<see cref="CheckResult.State"/>).</summary>
    Written,

    /// <summary>The attachment was already decided (the job was delivered twice); only leftovers were tidied.</summary>
    AlreadyDecided,

    /// <summary>The file is not at its final key yet (complete has not moved it); the queue's sweep gives it a job later.</summary>
    NotStoredYet,

    /// <summary>The attachment row is gone or condemned (a cancelled upload, a deleted message's file): nothing to decide.</summary>
    Gone,

    /// <summary>
    /// The provider call returned after the file's scan deadline, or after the file was decided meanwhile, with an answer
    /// other than harmful: it was discarded (event 4317) and the lasting state stands; a file still pending was ended
    /// "could not be scanned" (timed out) instead. A late "harmful" is written (<see cref="Written"/>): harmful replaces
    /// any state.
    /// </summary>
    LateVerdictDiscarded,

    /// <summary>This worker's claim was taken over before the verdict; nothing was written.</summary>
    ClaimLost,

    /// <summary>
    /// The share could not be read now (an outage, a denied access, a file gone between two calls); nothing was written.
    /// Like <see cref="NotStoredYet"/> this spends no attempt: the queue's sweep gives the file a new job until its deadline.
    /// </summary>
    StoreUnavailable,
}

/// <summary>The result of one run.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="State">The verdict's state when one was written.</param>
/// <param name="Detail">The verdict's detail when one was written.</param>
public sealed record CheckResult(CheckOutcome Outcome, ScanStatus? State = null, ScanDetail? Detail = null);

/// <summary>A provider failure on an attempt that is not the last: the queue retries the job with backoff.</summary>
public sealed class ScannerFailedException : Exception
{
    public ScannerFailedException()
    {
    }

    public ScannerFailedException(string message)
        : base(message)
    {
    }

    public ScannerFailedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The job after every completed upload (<see cref="FileJobs.CheckJobType"/>; M4 plan T8, T13; docs/protocol.md "Dosya
/// mesajı (T10)", "Yükleme (T8)"): in ONE read of the stored file it compares each part's SHA-256 with its recorded row,
/// computes the whole SHA-256 and, when scanning is on and this node holds a valid proof, gives the same bytes to the
/// scanner as one buffer. It writes the verdict through <see cref="IAttachmentVerdictWriter"/>, which commits the
/// verdict's publication job with any revision it takes; on an <c>api</c> node it also publishes at once and then
/// completes that job, so the verdict is published once. A row that is gone or condemned when the job runs is done: no verdict, no error, no retry.
/// </summary>
/// <remarks>
/// <para><b>Never "clean" without proof.</b> "Clean" is written only when (1) every recorded part matched, (2) scanning is
/// on, (3) the node's proof was valid for the provider registered just before the scan, covers both the policy's limit
/// and this file, is younger than its maximum age and (for Microsoft Defender alone) Defender's status does not say it is
/// off or passive, (4) the provider answered "no detection" by the documented rule, and (5) the provider registered just
/// after the scan is the same one. Anything else is "harmful", "could not be scanned" or "not scanned".</para>
/// <para>The verdict states (docs/protocol.md): a part that does not match, a missing session or parts that do not add up
/// end <see cref="ScanStatus.Failed"/> / <see cref="ScanDetail.PartMismatch"/>; a provider error on the last attempt, an
/// admin block or a provider risk level <see cref="ScanDetail.ScannerError"/>; past the deadline
/// <see cref="ScanDetail.TimedOut"/>; scanning off <see cref="ScanStatus.Skipped"/> / <see cref="ScanDetail.ScanningOff"/>;
/// no valid proof <see cref="ScanDetail.NoProof"/>.</para>
/// <para>No SQL transaction is open across share I/O. The bytes are read into native memory (<see cref="ScanBuffer"/>), a
/// pooled 1 MiB block at a time, and only when they will be scanned; a hash-only check holds one block.</para>
/// </remarks>
public sealed class FileCheckProcessor(
    FileCheckStore store,
    IBlobStore blobs,
    IMalwareScanner scanner,
    ScannerProofStore proofs,
    DefenderStatusMonitor defender,
    FilePolicyReader policies,
    IOptions<FilesOptions> options,
    INodeInfo node,
    TimeProvider time,
    ScanCallWatch calls,
    IServiceProvider services,
    ILogger<FileCheckProcessor> logger)
{
    /// <summary>The read block (pooled).</summary>
    public const int BlockBytes = 1 << 20;

    /// <summary>Days before a proof expires from which doctor and event 4313 warn.</summary>
    public const int ExpiryWarningDays = 7;

    private readonly Lock _noteGate = new();
    private ProofStatus? _lastProofStatus;
    private int? _lastExpiryWarningDays;

    /// <summary>True when the verdict writer this job needs is registered (m4-files-message).</summary>
    public bool CanRun => services.GetService<IAttachmentVerdictWriter>() is not null;

    /// <summary>Runs the check for <paramref name="attachmentId"/>.</summary>
    /// <param name="attachmentId">The attachment (from the job's payload).</param>
    /// <param name="claim">The job's claim (fencing token for the verdict), or null outside the queue (tests).</param>
    /// <param name="cancellationToken">Cancels the run; nothing is written after a cancellation.</param>
    /// <exception cref="ScannerFailedException">A provider failure on an attempt that is not the last.</exception>
    public async Task<CheckResult> CheckAsync(Guid attachmentId, ClaimedJob? claim, CancellationToken cancellationToken)
    {
        CheckSubject? subject = await store.LoadAsync(attachmentId, cancellationToken).ConfigureAwait(false);
        if (subject is null)
        {
            return new CheckResult(CheckOutcome.Gone);
        }

        if (subject.State != ScanStatus.Pending)
        {
            await TidyDecidedAsync(subject, cancellationToken).ConfigureAwait(false);
            return new CheckResult(CheckOutcome.AlreadyDecided, subject.State);
        }

        // docs/protocol.md "Küçük resim": a harmful file's thumbnail is removed too. A thumbnail that completes after its
        // file was found harmful is not read or scanned: it ends as the verdict writer ends an existing thumbnail of a
        // harmful file, so it can never become clean or give the file a preview, and its content leaves the share.
        if (subject.Kind == AttachmentKind.Thumbnail
            && subject.ThumbnailOf is { } fileId
            && await store.ReadStateAsync(fileId, cancellationToken).ConfigureAwait(false) == ScanStatus.Infected)
        {
            return await CommitAsync(subject, ScanStatus.Infected, null, sha256: null, claim, HarmfulFinding.FollowsFile, cancellationToken).ConfigureAwait(false);
        }

        FilesOptions settings = options.Value;
        if (time.GetUtcNow().UtcDateTime - subject.CreatedAt >= TimeSpan.FromMinutes(settings.ScanDeadlineMinutes))
        {
            return await CommitAsync(subject, ScanStatus.Failed, ScanDetail.TimedOut, sha256: null, claim, finding: null, cancellationToken).ConfigureAwait(false);
        }

        BlobInfo? info;
        try
        {
            info = await blobs.GetInfoAsync(subject.ObjectKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsShareError(ex))
        {
            return ShareUnavailable(subject.Id, ex);
        }

        if (info is null)
        {
            return new CheckResult(CheckOutcome.NotStoredYet);
        }

        if (!PartsAddUp(subject, info.Length))
        {
            return await CommitAsync(subject, ScanStatus.Failed, ScanDetail.PartMismatch, sha256: null, claim, finding: null, cancellationToken).ConfigureAwait(false);
        }

        // What the bytes will be used for, decided before they are read.
        ScannerProvider? before = null;
        ScanDetail? notScanned = null;
        if (!settings.ScanWithAmsi)
        {
            notScanned = ScanDetail.ScanningOff;
        }
        else
        {
            before = scanner.ReadProvider();
            ScannerProof? proof = await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
            EffectiveFilePolicy policy = await policies.GetAsync(cancellationToken).ConfigureAwait(false);
            ProofStatus status = subject.SizeBytes > ScanBuffer.MaxLength
                ? ProofStatus.SizeNotCovered
                : ScannerProofs.Evaluate(proof, before, Math.Max(policy.MaxFileBytes, subject.SizeBytes), Conditions(before, fresh: false));
            NoteProofStatus(status);
            if (status != ProofStatus.Valid)
            {
                notScanned = ScanDetail.NoProof;
            }
        }

        bool scan = notScanned is null;
        long started = Stopwatch.GetTimestamp();
        using ScanBuffer? buffer = scan ? ScanBuffer.Allocate(subject.SizeBytes) : null;
        bool matched;
        byte[]? whole;
        try
        {
            (matched, whole) = await ReadAsync(subject, buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsShareError(ex))
        {
            return ShareUnavailable(subject.Id, ex);
        }

        if (!matched)
        {
            FileScanMetrics.Check(scanned: false, Stopwatch.GetElapsedTime(started));
            return await CommitAsync(subject, ScanStatus.Failed, ScanDetail.PartMismatch, whole, claim, finding: null, cancellationToken).ConfigureAwait(false);
        }

        if (!scan)
        {
            FileScanMetrics.Check(scanned: false, Stopwatch.GetElapsedTime(started));
            return await CommitAsync(subject, ScanStatus.Skipped, notScanned, whole, claim, finding: null, cancellationToken).ConfigureAwait(false);
        }

        // The read may have taken the file past its deadline: a call started now could only give a late answer.
        DateTimeOffset deadline = Deadline(subject);
        if (time.GetUtcNow() >= deadline)
        {
            return await CommitAsync(subject, ScanStatus.Failed, ScanDetail.TimedOut, sha256: null, claim, finding: null, cancellationToken).ConfigureAwait(false);
        }

        // The provider call cannot be cancelled and has no time limit of its own. The watch makes a call still running at
        // the deadline visible as stuck (health, gauge, event 4316, doctor); the worker's maintenance ends the file
        // "could not be scanned" meanwhile; of a call that returns too late only a "harmful" answer is written below.
        long scanStarted = Stopwatch.GetTimestamp();
        long call = calls.Begin(subject.Id, deadline);
        ScanResult result;
        try
        {
            result = scanner.Scan(buffer!, ContentName(subject.Id));
        }
        finally
        {
            calls.End(call);
        }

        FileScanMetrics.Scan(Stopwatch.GetElapsedTime(scanStarted));
        FileScanMetrics.Check(scanned: true, Stopwatch.GetElapsedTime(started));
        ScannerProvider? after = scanner.ReadProvider();
        if (time.GetUtcNow() >= deadline
            || await store.ReadStateAsync(subject.Id, cancellationToken).ConfigureAwait(false) != ScanStatus.Pending)
        {
            return await SettleLateAnswerAsync(subject, result, whole, claim, after ?? before, Stopwatch.GetElapsedTime(scanStarted), cancellationToken)
                .ConfigureAwait(false);
        }


        (ScanStatus state, ScanDetail? detail) = result.Verdict switch
        {
            ScanVerdict.Malware => (ScanStatus.Infected, (ScanDetail?)null),

            // The provider that answered is not the one the proof was checked for: the answer proves nothing.
            ScanVerdict.NoDetection when after is null || after != before => (ScanStatus.Skipped, ScanDetail.NoProof),
            ScanVerdict.NoDetection => (ScanStatus.Clean, null),
            ScanVerdict.BlockedByAdmin or ScanVerdict.RiskReported => (ScanStatus.Failed, ScanDetail.ScannerError),
            _ => (ScanStatus.Failed, ScanDetail.ScannerError),
        };

        if (result.Verdict == ScanVerdict.Error && claim is not null && claim.Attempts < claim.MaxAttempts)
        {
            throw new ScannerFailedException(string.Create(
                CultureInfo.InvariantCulture,
                $"The antimalware provider failed (HRESULT 0x{result.HResult:X8})."));
        }

        HarmfulFinding? finding = state == ScanStatus.Infected ? HarmfulFinding.FromScanner(result.Result, after ?? before) : null;
        return await CommitAsync(subject, state, detail, whole, claim, finding, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a pending attachment "could not be scanned" without reading it: its job was dead-lettered
    /// (<see cref="ScanDetail.DeadLettered"/>) or nothing checked it before the deadline (<see cref="ScanDetail.TimedOut"/>).
    /// Called by the worker when a job ends dead and by the queue's sweep; does nothing for an attachment already decided.
    /// </summary>
    public async Task<CheckResult> EndUncheckedAsync(Guid attachmentId, ScanDetail detail, CancellationToken cancellationToken)
    {
        CheckSubject? subject = await store.LoadAsync(attachmentId, cancellationToken).ConfigureAwait(false);
        if (subject is null)
        {
            return new CheckResult(CheckOutcome.Gone);
        }

        if (subject.State != ScanStatus.Pending)
        {
            return new CheckResult(CheckOutcome.AlreadyDecided, subject.State);
        }

        return await CommitAsync(subject, ScanStatus.Failed, detail, sha256: null, claim: null, finding: null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The answer of a provider call that returned after its file's deadline, or after the file was decided meanwhile (the
    /// maintenance ended it timed out). The rule is the verdict writer's: harmful replaces any state, nothing replaces
    /// harmful. A <see cref="ScanVerdict.Malware"/> answer is therefore committed as the normal path commits it (fenced on
    /// the claim, with its finding, the content removed, the audit line and event 4301, the publication when the file is
    /// bound to a message), whether the file is still pending or already ended "could not be scanned": a file that could
    /// not be scanned is never downloaded either way, but the content of a file known to be harmful must leave the share
    /// and the administrator must get the audit line. A file already harmful is only tidied as a repeated job would tidy
    /// it (no second audit line). Every other late answer is discarded (event 4317) and a file still pending is ended
    /// "could not be scanned" (timed out), which is what the maintenance would write. With the rule stated, the order of
    /// the maintenance and this commit does not matter: both orders end harmful.
    /// </summary>
    private async Task<CheckResult> SettleLateAnswerAsync(
        CheckSubject subject,
        ScanResult result,
        byte[]? whole,
        ClaimedJob? claim,
        ScannerProvider? provider,
        TimeSpan callTook,
        CancellationToken cancellationToken)
    {
        if (result.Verdict == ScanVerdict.Malware)
        {
            // Read again: the row may have been decided (or condemned) while the call ran.
            CheckSubject? current = await store.LoadAsync(subject.Id, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return new CheckResult(CheckOutcome.Gone);
            }

            if (current.State == ScanStatus.Infected)
            {
                await TidyDecidedAsync(current, cancellationToken).ConfigureAwait(false);
                return new CheckResult(CheckOutcome.AlreadyDecided, current.State);
            }

            return await CommitAsync(current, ScanStatus.Infected, null, whole, claim, HarmfulFinding.FromScanner(result.Result, provider), cancellationToken)
                .ConfigureAwait(false);
        }

        FileScanLog.LateVerdictDiscarded(logger, subject.Id, result.Verdict.ToString(), (long)callTook.TotalSeconds);
        CheckResult ended = await EndUncheckedAsync(subject.Id, ScanDetail.TimedOut, cancellationToken).ConfigureAwait(false);
        return new CheckResult(CheckOutcome.LateVerdictDiscarded, ended.State, ended.Detail);
    }

    /// <summary>The file's scan deadline: its completion plus <c>Yanki:Files:ScanDeadlineMinutes</c>.</summary>
    private DateTimeOffset Deadline(CheckSubject subject) =>
        new DateTimeOffset(DateTime.SpecifyKind(subject.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero)
        + TimeSpan.FromMinutes(options.Value.ScanDeadlineMinutes);

    /// <summary>
    /// A failure of the share rather than of the file (<see cref="BlobStoreUnavailableException"/>, a raw I/O or access
    /// error while reading, a file gone between two calls): retried later without spending an attempt, because a blip of a
    /// minute must not end every file of that minute "could not be scanned" (the deadline bounds the retries).
    /// </summary>
    private static bool IsShareError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private CheckResult ShareUnavailable(Guid attachmentId, Exception ex)
    {
        FileScanLog.ShareUnavailable(logger, attachmentId, ex.GetType().Name);
        return new CheckResult(CheckOutcome.StoreUnavailable);
    }

    /// <summary>The name AMSI may log for a file: its id only.</summary>
    public static string ContentName(Guid attachmentId) =>
        string.Create(CultureInfo.InvariantCulture, $"yanki-attachment-{attachmentId:N}");

    /// <summary>
    /// True when the recorded parts describe exactly the declared size: the session is there, part numbers are 1..n with
    /// n = ceil(size / part size), every part but the last is a whole part, the sizes add up, and the stored file has that
    /// length. Anything else cannot be proven and ends as a part mismatch.
    /// </summary>
    public static bool PartsAddUp(CheckSubject subject, long storedLength)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (subject.PartSize is not int partSize || subject.PartCount is not int partCount || partSize < 1 || subject.SizeBytes < 1)
        {
            return false;
        }

        long expectedCount = (subject.SizeBytes + partSize - 1) / partSize;
        if (partCount != expectedCount || subject.Parts.Count != partCount || storedLength != subject.SizeBytes)
        {
            return false;
        }

        long total = 0;
        for (int i = 0; i < subject.Parts.Count; i++)
        {
            RecordedPart part = subject.Parts[i];
            long expected = i < partCount - 1 ? partSize : subject.SizeBytes - ((long)partSize * (partCount - 1));
            if (part.Number != i + 1 || part.Size != expected || part.Sha256.Length != SHA256.HashSizeInBytes)
            {
                return false;
            }

            total += part.Size;
        }

        return total == subject.SizeBytes;
    }

    private async Task<(bool Matched, byte[]? Whole)> ReadAsync(CheckSubject subject, ScanBuffer? buffer, CancellationToken cancellationToken)
    {
        byte[] block = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            using IncrementalHash whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using IncrementalHash part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Stream stream = await blobs.OpenReadAsync(subject.ObjectKey, cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                bool matched = true;
                long offset = 0;
                foreach (RecordedPart recorded in subject.Parts)
                {
                    long remaining = recorded.Size;
                    while (remaining > 0)
                    {
                        int read = await stream.ReadAsync(block.AsMemory(0, (int)Math.Min(BlockBytes, remaining)), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            return (false, null); // shorter than recorded: not the bytes the client sent
                        }

                        part.AppendData(block, 0, read);
                        whole.AppendData(block, 0, read);
                        buffer?.Write(offset, block, 0, read);
                        offset += read;
                        remaining -= read;
                    }

                    if (!part.GetHashAndReset().AsSpan().SequenceEqual(recorded.Sha256.Span))
                    {
                        matched = false;
                    }
                }

                if (await stream.ReadAsync(block.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
                {
                    return (false, null); // longer than recorded
                }

                return (matched, whole.GetHashAndReset());
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(block);
        }
    }

    private async Task<CheckResult> CommitAsync(
        CheckSubject subject,
        ScanStatus state,
        ScanDetail? detail,
        byte[]? sha256,
        ClaimedJob? claim,
        HarmfulFinding? finding,
        CancellationToken cancellationToken)
    {
        IAttachmentVerdictWriter writer = services.GetService<IAttachmentVerdictWriter>()
            ?? throw new InvalidOperationException("No IAttachmentVerdictWriter is registered (m4-files-message).");

        if (claim is not null && !await store.IsClaimHeldAsync(claim, cancellationToken).ConfigureAwait(false))
        {
            FileScanLog.ClaimLost(logger, subject.Id);
            return new CheckResult(CheckOutcome.ClaimLost);
        }

        var verdict = new AttachmentVerdict(
            subject.Id,
            state,
            detail,
            sha256 is null ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>(sha256), // not an empty hash
            node.NodeId,
            time.GetUtcNow());
        VerdictPublication? publication = await writer.WriteAsync(verdict, cancellationToken).ConfigureAwait(false);

        FileScanMetrics.Verdict(state, detail, subject.Kind);
        if (state == ScanStatus.Failed)
        {
            FileScanLog.CouldNotBeScanned(logger, subject.Id, FileScanMetrics.Detail(detail));
        }

        if (publication is not null)
        {
            await PublishAsync(publication, cancellationToken).ConfigureAwait(false);
        }

        if (state == ScanStatus.Infected)
        {
            FileScanLog.Harmful(logger, subject.Id);
            await RemoveHarmfulContentAsync(subject, sha256, finding, cancellationToken).ConfigureAwait(false);
        }

        await store.DeleteSessionAsync(subject.Id, cancellationToken).ConfigureAwait(false);
        return new CheckResult(CheckOutcome.Written, state, detail);
    }

    /// <summary>
    /// The publication is guaranteed by the verdict's write: it committed <see cref="FileJobs.VerdictPublishJobType"/> with
    /// the revision, and an <c>api</c> node's handler publishes it (plan T10 "Yayın"). On a node that takes part in the bus
    /// (<c>api</c>) this publishes at once as well, so that the members see the verdict without waiting for the job's poll;
    /// a failure here loses nothing. When this publication succeeded, the job of the same revision is completed by its
    /// dedupe key, so the verdict is read and fanned out once; only a job another <c>api</c> node claimed in the moment
    /// between the write and this completion still runs and publishes the same revision again (harmless: rev rule).
    /// </summary>
    private async Task PublishAsync(VerdictPublication publication, CancellationToken cancellationToken)
    {
        if (!node.HasRole(NodeRole.Api) || services.GetService<IAttachmentVerdictPublisher>() is not { } publisher)
        {
            return;
        }

        try
        {
            await publisher.PublishAsync(publication, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileScanLog.PublishLost(logger, ex.GetType().Name);
            return;
        }

        if (services.GetService<IJobQueue>() is not { } jobs)
        {
            return;
        }

        try
        {
            await FileJobs.CompleteVerdictPublishAsync(jobs, publication, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string error = ex.GetType().Name;
            FileScanLog.PublishJobNotCompleted(logger, error);
        }
    }

    /// <summary>
    /// A decided attachment met again (the job delivered twice, or after a crash between the verdict and the clean-up):
    /// finishes what the first run may have left (a harmful file's content, the upload session). Writes nothing else.
    /// </summary>
    private async Task TidyDecidedAsync(CheckSubject subject, CancellationToken cancellationToken)
    {
        if (subject.State == ScanStatus.Infected && !subject.ContentDeleted)
        {
            // The first run's finding is not stored: an audit line this run still has to write says "not recorded".
            await RemoveHarmfulContentAsync(subject, subject.Sha256?.ToArray(), finding: null, cancellationToken).ConfigureAwait(false);
        }

        await store.DeleteSessionAsync(subject.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// K7: a harmful file's content leaves the share; its row and one audit line stay. A file's thumbnail goes with it.
    /// When a deletion fails (a handle still open, the share down) the row keeps <c>scan_status = 2</c> with
    /// <c>content_deleted_at</c> NULL, which is exactly what the sweeper looks for (IX_attachments_by_state).
    /// </summary>
    private async Task RemoveHarmfulContentAsync(CheckSubject subject, byte[]? sha256, HarmfulFinding? finding, CancellationToken cancellationToken)
    {
        DateTime now = Now();
        string data = HarmfulAuditData(subject, sha256, finding, node.NodeId);
        await store.WriteHarmfulAuditAsync(subject.Id, data, now, cancellationToken).ConfigureAwait(false);
        await DeleteContentAsync(subject.Id, subject.ObjectKey, cancellationToken).ConfigureAwait(false);

        if (subject.Kind == AttachmentKind.File
            && await store.FindThumbnailAsync(subject.Id, cancellationToken).ConfigureAwait(false) is { ContentDeleted: false } thumbnail)
        {
            await DeleteContentAsync(thumbnail.Id, thumbnail.ObjectKey, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The <c>file.harmful</c> line's data (docs/data-model.md, <c>audit_logs</c>): a security record that an administrator
    /// reads, so it holds what identifies the file and the finding and nothing of the conversation (docs/admin-api.md: an
    /// administrator does not see who talked with whom). The line's target id is the attachment id, which is the
    /// harmful list's <c>id</c>; a thumbnail's line names its file in <c>thumbnailOf</c> (thumbnails are not listed).
    /// </summary>
    private static string HarmfulAuditData(CheckSubject subject, byte[]? sha256, HarmfulFinding? finding, string nodeId) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["kind"] = subject.Kind == AttachmentKind.Thumbnail ? "thumbnail" : "file",
            ["thumbnailOf"] = subject.ThumbnailOf?.ToString("D", CultureInfo.InvariantCulture),
            ["uploaderId"] = subject.UploaderId.ToString("D", CultureInfo.InvariantCulture),
            ["uploadedAt"] = subject.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["mediaType"] = subject.MediaType,
            ["size"] = subject.SizeBytes,
            ["sha256"] = sha256 is null ? null : Convert.ToHexStringLower(sha256),
            ["cause"] = finding?.Cause,
            ["amsiResult"] = finding?.AmsiResult,
            ["provider"] = finding?.Provider?.Identity,
            ["providerVersion"] = finding?.Provider?.Version,
            ["node"] = nodeId,
        });

    /// <summary>Why a file was found harmful, as the audit line records it.</summary>
    /// <param name="Cause"><c>scanner</c>: the provider reported malware; <c>file</c>: a thumbnail of a harmful file (not scanned).</param>
    /// <param name="AmsiResult">The provider's AMSI_RESULT value (<c>scanner</c> only).</param>
    /// <param name="Provider">The provider registered just after the scan (<c>scanner</c> only).</param>
    private sealed record HarmfulFinding(string Cause, int? AmsiResult, ScannerProvider? Provider)
    {
        public static HarmfulFinding FollowsFile { get; } = new("file", null, null);

        public static HarmfulFinding FromScanner(int amsiResult, ScannerProvider? provider) => new("scanner", amsiResult, provider);
    }

    private async Task DeleteContentAsync(Guid id, string key, CancellationToken cancellationToken)
    {
        try
        {
            await blobs.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            FileScanLog.HarmfulRemovalDeferred(logger, id, ex.GetType().Name);
            return;
        }

        await store.MarkContentDeletedAsync(id, Now(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What the proof is judged against now: the time, <c>Yanki:Files:ScannerProofMaxAgeDays</c> and, where the provider is
    /// Microsoft Defender alone, Defender's own status (read at most once a minute; <paramref name="fresh"/> reads now).
    /// </summary>
    public ProofConditions Conditions(ScannerProvider? provider, bool fresh) =>
        new(time.GetUtcNow().UtcDateTime, TimeSpan.FromDays(options.Value.ScannerProofMaxAgeDays), defender.Get(provider, fresh));

    /// <summary>
    /// The maintenance's look at this node's proof, so the signals do not wait for the next upload: event 4303 when the
    /// proof stops being valid (expired, Defender off, provider changed), event 4313 once a day from
    /// <see cref="ExpiryWarningDays"/> days before it expires. Does nothing when scanning is off.
    /// </summary>
    public async Task ReviewProofAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.ScanWithAmsi)
        {
            return;
        }

        ScannerProvider? provider = scanner.ReadProvider();
        ScannerProof? proof = await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
        EffectiveFilePolicy policy = await policies.GetAsync(cancellationToken).ConfigureAwait(false);
        ProofConditions conditions = Conditions(provider, fresh: false);
        ProofStatus status = ScannerProofs.Evaluate(proof, provider, policy.MaxFileBytes, conditions);
        NoteProofStatus(status);
        if (status == ProofStatus.Valid && DaysToExpiry(proof!, conditions) is int days and <= ExpiryWarningDays)
        {
            lock (_noteGate)
            {
                if (days == _lastExpiryWarningDays)
                {
                    return;
                }

                _lastExpiryWarningDays = days;
            }

            FileScanLog.ProofExpiresSoon(logger, ScannerProofs.ExpiresAt(proof!, conditions.MaxAge), days);
        }
    }

    /// <summary>Whole days left before <paramref name="proof"/> expires (0 on its last day).</summary>
    public static int DaysToExpiry(ScannerProof proof, ProofConditions conditions)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        TimeSpan left = ScannerProofs.ExpiresAt(proof, conditions.MaxAge) - conditions.Now;
        return left <= TimeSpan.Zero ? 0 : (int)left.TotalDays;
    }

    private void NoteProofStatus(ProofStatus status)
    {
        lock (_noteGate)
        {
            if (status == _lastProofStatus)
            {
                return;
            }

            _lastProofStatus = status;
        }

        if (status != ProofStatus.Valid)
        {
            FileScanLog.NoValidProof(logger, ScannerProofs.Describe(status));
        }
    }

    private DateTime Now()
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }
}
