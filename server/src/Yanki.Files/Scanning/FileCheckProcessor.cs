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

/// <summary>What <see cref="FileCheckProcessor.RecordMissedHarmfulAuditAsync"/> found for a harmful row.</summary>
public enum MissedAudit
{
    /// <summary>The row has its audit line (or is not a harmful row any more): nothing was written.</summary>
    NotNeeded,

    /// <summary>The line was missing and is written now.</summary>
    Written,

    /// <summary>The line is missing but the row was decided too recently: its own finisher may still write it.</summary>
    TooYoung,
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
/// computes the whole SHA-256 and, when scanning is on and a provider is registered, gives the same bytes to the scanner
/// as one buffer, with or without a valid proof (m4-files-av (c)). It writes the verdict through <see cref="IAttachmentVerdictWriter"/>, which commits the
/// verdict's publication job with any revision it takes; on an <c>api</c> node it also publishes at once and then
/// completes that job, so the verdict is published once. A row that is gone or condemned when the job runs is done: no verdict, no error, no retry.
/// </summary>
/// <remarks>
/// <para><b>Never "clean" without proof; a detection always counts.</b> "Clean" is written only when (1) every recorded
/// part matched, (2) scanning is on, (3) the node's proof was valid for the provider registered just before the scan (it
/// detected the test sample with exactly that provider identity and version, is younger than its maximum age and, for
/// Microsoft Defender alone, Defender's status does not say it is off or passive), the file is not larger than the
/// provider is shown to read (<see cref="ScanBuffer.MaxLength"/>), and the proof is still valid after the scan when this
/// process wrote a proof meanwhile, (4) the provider answered "no detection" by the documented rule, and (5) the provider
/// registered just after the scan is the same one. A provider is given every file it is registered for, proof or not
/// (m4-files-av (c)): its "malware" ends the file harmful whatever the proof says; its "no detection" without a valid proof
/// ends "not scanned" (<see cref="ScanDetail.NoProof"/>); its error is retried and ends "could not be scanned"
/// (<see cref="ScanDetail.ScannerError"/>) exactly as on a node with a proof.</para>
/// <para><b>What the file system says.</b> An object the file system refuses as infected (<see cref="BlobInfectedException"/>:
/// the server's real-time protection) ends the file harmful by the same path, its finding "file-system"; a file whose
/// temporary and final objects are both simply not there on a reachable share ends "could not be scanned"
/// (<see cref="ScanDetail.ContentMissing"/>) at once instead of waiting for its deadline (<see cref="FileContentLoss"/>).</para>
/// <para>The verdict states (docs/protocol.md): a part that does not match, a missing session or parts that do not add up
/// end <see cref="ScanStatus.Failed"/> / <see cref="ScanDetail.PartMismatch"/>; a provider error on the last attempt, an
/// admin block or a provider risk level <see cref="ScanDetail.ScannerError"/>; past the deadline
/// <see cref="ScanDetail.TimedOut"/>; the content gone from a reachable share <see cref="ScanDetail.ContentMissing"/>;
/// scanning off <see cref="ScanStatus.Skipped"/> / <see cref="ScanDetail.ScanningOff"/>; no provider, a file above
/// what the provider reads, or "no detection" without a valid proof <see cref="ScanDetail.NoProof"/>.</para>
/// <para>No SQL transaction is open across share I/O. The bytes are read into native memory (<see cref="ScanBuffer"/>), a
/// pooled 1 MiB block at a time, and only when they will be scanned; a hash-only check holds one block.</para>
/// <para><b>A caller's cancellation stops the work only before the final state is committed.</b> Every site that ends a
/// file (complete, a part, this job, download and preview, the sweeper) ends it here, so the rule lives here once: the
/// caller's token governs the reads, the scan and the read of a large file, up to the moment the verdict is handed to its
/// writer (whose batch commits before it reads its result, so the write itself already runs with <see cref="AfterCommit"/>);
/// once the verdict (or, at a part, the refused row) is committed, what follows it (the <c>file.harmful</c> audit line, event 4301, the
/// content's removal and its mark, event 4321 of content gone, the session's removal) runs with <see cref="AfterCommit"/>, which no
/// caller can cancel; each SQL statement keeps its command time-out and each share call is one bounded file-system call.
/// Only the immediate publication takes the caller's token: it is an optimization, and the verdict's committed
/// publication job publishes it anyway. A node that stops in that window waits for it as for any request in flight (the
/// host's drain); a process that ends before it finished (a kill, a crash, a drain run out) leaves a harmful row whose
/// content is not marked deleted, and the sweeper's harmful pass, at the next run of any worker, writes a missing audit
/// line before it removes the content (<see cref="RecordMissedHarmfulAuditAsync"/>), also when the row was condemned since
/// (a cancel leaves such a row unmarked for it; a deleted message condemns it).</para>
/// <para>The proof's row is read once per file, as before; a proof written by this process during the scan (the
/// automatic renewal, <see cref="ScannerProofRenewal"/>) is seen through <see cref="ScannerProofStore.Writes"/>, and only
/// then is the row read a second time.</para>
/// </remarks>
public sealed class FileCheckProcessor(
    FileCheckStore store,
    IBlobStore blobs,
    IMalwareScanner scanner,
    ScannerProofStore proofs,
    DefenderStatusMonitor defender,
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

    /// <summary>
    /// The token of every step after a final state is committed (see the class): none a caller can cancel. A step there is
    /// bounded by its own time-out (the SQL command time-out; one file-system call on the share).
    /// </summary>
    internal static CancellationToken AfterCommit => CancellationToken.None;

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
            await TidyDecidedAsync(subject).ConfigureAwait(false);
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
        catch (BlobInfectedException ex)
        {
            return await EndInfectedAsync(subject, claim, FileContentLoss.Sites.Check, ex.WindowsError, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsShareError(ex))
        {
            return ShareUnavailable(subject.Id, ex);
        }

        if (info is null)
        {
            // Not at its final key: complete has not moved it yet (its temporary object is there), or the content is gone
            // from a reachable share (neither object is there, twice; m4-files-av (d) 2), or the file system refuses it.
            ContentLook look = await ContentProbe.ProbeAsync(
                blobs,
                services.GetService<IFileShareStatus>(),
                [BlobKeys.Temporary(subject.Id), subject.ObjectKey],
                services.GetService<ContentProbePause>() ?? new ContentProbePause(time, ContentProbePause.DefaultLength),
                cancellationToken).ConfigureAwait(false);
            return look.Presence switch
            {
                ContentPresence.Gone => await EndContentMissingAsync(subject, claim, FileContentLoss.Sites.Check, cancellationToken).ConfigureAwait(false),
                ContentPresence.Infected => await EndInfectedAsync(subject, claim, FileContentLoss.Sites.Check, look.WindowsError, cancellationToken).ConfigureAwait(false),
                _ => new CheckResult(CheckOutcome.NotStoredYet),
            };
        }

        if (!PartsAddUp(subject, info.Length))
        {
            return await CommitAsync(subject, ScanStatus.Failed, ScanDetail.PartMismatch, sha256: null, claim, finding: null, cancellationToken).ConfigureAwait(false);
        }

        // What the bytes will be used for, decided before they are read. A registered provider is given the file whether or
        // not the node holds a valid proof (m4-files-av (c)): the proof decides only what its "no detection" may be called.
        ScannerProvider? before = null;
        ScanDetail? notScanned = null;
        bool proven = false;
        long proofWrites = ScannerProofStore.Writes;
        if (!settings.ScanWithAmsi)
        {
            notScanned = ScanDetail.ScanningOff;
        }
        else
        {
            before = scanner.ReadProvider();
            ProofStatus status = subject.SizeBytes > ScanBuffer.MaxLength
                ? ProofStatus.SizeNotCovered
                : ScannerProofs.Evaluate(await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false), before, Conditions(before, fresh: false));
            NoteProofStatus(status);
            proven = status == ProofStatus.Valid;
            if (before is null || subject.SizeBytes > ScanBuffer.MaxLength)
            {
                // Nothing to give it to, or more than the provider is shown to read (a file above it was allowed by an
                // older policy): hashed only.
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
        catch (BlobInfectedException ex)
        {
            return await EndInfectedAsync(subject, claim, FileContentLoss.Sites.Check, ex.WindowsError, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex) when (BlobInfectedException.IsInfected(ex))
        {
            // Refused in the middle of the read, after the open: the stream is the file system's own, so the code arrives
            // untranslated. Harmful all the same, never a share outage.
            return await EndInfectedAsync(subject, claim, FileContentLoss.Sites.Check, BlobInfectedException.ErrorOf(ex), cancellationToken).ConfigureAwait(false);
        }
        catch (BlobNotFoundException)
        {
            // Gone between the length and the read (only a move or a removal does that; the next job looks again).
            return new CheckResult(CheckOutcome.NotStoredYet);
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


        // A proof written by this process while the provider ran (the automatic renewal; a failed attempt writes too): the
        // row is read again, so a "no detection" is called clean only on the proof as it stands now.
        if (proven && result.Verdict == ScanVerdict.NoDetection && ScannerProofStore.Writes != proofWrites)
        {
            ScannerProof? now = await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
            proven = ScannerProofs.Evaluate(now, after, Conditions(after, fresh: false)) == ProofStatus.Valid;
        }

        (ScanStatus state, ScanDetail? detail) = result.Verdict switch
        {
            // A detection counts whatever the proof says (m4-files-av (c)).
            ScanVerdict.Malware => (ScanStatus.Infected, (ScanDetail?)null),

            // Without a valid proof, or when the provider that answered is not the one the proof was checked for, the
            // answer proves nothing.
            ScanVerdict.NoDetection when !proven || after is null || after != before => (ScanStatus.Skipped, ScanDetail.NoProof),
            ScanVerdict.NoDetection => (ScanStatus.Clean, null),
            ScanVerdict.BlockedByAdmin or ScanVerdict.RiskReported => (ScanStatus.Failed, ScanDetail.ScannerError),

            // A provider error is a provider error, proof or not (the lead's decision on m4-files-av, F5): it is retried
            // like any other and, when the attempts are used up, the file ends "could not be scanned: scanner error". A
            // retry's own answer is judged afresh: a detection ends harmful, a "no detection" without a proof "not scanned".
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
    /// Ends <paramref name="attachmentId"/> harmful because the file system refused its content as infected at
    /// <paramref name="site"/> (m4-files-av (d) 1): the normal harmful path (the verdict writer's rule that harmful replaces
    /// any state, the content's removal attempted at both keys, the <c>file.harmful</c> audit line with the finding
    /// <c>file-system</c>, events 4301 and 4320, the admin list). A row gone or condemned is left alone; a row already
    /// harmful is only tidied.
    /// </summary>
    public async Task<CheckResult> EndInfectedAsync(Guid attachmentId, string site, int windowsError, CancellationToken cancellationToken)
    {
        CheckSubject? subject = await store.LoadAsync(attachmentId, cancellationToken).ConfigureAwait(false);
        return subject is null
            ? new CheckResult(CheckOutcome.Gone)
            : await EndInfectedAsync(subject, claim: null, site, windowsError, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a pending <paramref name="attachmentId"/> "could not be scanned" (<see cref="ScanDetail.ContentMissing"/>) because
    /// its content is not on a reachable share (m4-files-av (d) 2; the caller has confirmed it with
    /// <see cref="ContentProbe"/>). Event 4321 says so. The row is marked as having no content (<c>content_deleted_at</c>),
    /// so the sweeper's unstored pass does not report it every run; a row already decided only gets that mark. A gone or
    /// condemned row is left alone.
    /// </summary>
    public async Task<CheckResult> EndContentMissingAsync(Guid attachmentId, string site, CancellationToken cancellationToken)
    {
        CheckSubject? subject = await store.LoadAsync(attachmentId, cancellationToken).ConfigureAwait(false);
        return subject is null
            ? new CheckResult(CheckOutcome.Gone)
            : await EndContentMissingAsync(subject, claim: null, site, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finishes a file upload refused as infected while it was still being uploaded, whose row was just written in its
    /// final harmful state (<see cref="Uploads.UploadStore.RecordRefusedAsync"/>; the lead's decision on m4-files-av, F3):
    /// what the verdict's commit does after a harmful verdict, and nothing else (no verdict is written: the row is
    /// already harmful and bound to no message): events 4320 and 4301, the <c>file.harmful</c> audit line with the
    /// finding <c>file-system</c> at <paramref name="site"/> and no SHA-256 (the whole file never existed), the content's
    /// removal at both keys and of a thumbnail's (a failure is the sweeper's harmful pass). All of it follows a committed
    /// final state, so none of it takes a caller's token (<see cref="AfterCommit"/>).
    /// </summary>
    public async Task<CheckResult> FinishRefusedUploadAsync(Guid attachmentId, string site, int windowsError)
    {
        CheckSubject? subject = await store.LoadAsync(attachmentId, AfterCommit).ConfigureAwait(false);
        if (subject is not { State: ScanStatus.Infected })
        {
            return new CheckResult(CheckOutcome.Gone);
        }

        FileContentLoss.LogInfected(logger, subject.Id, site, windowsError);
        FileScanMetrics.Verdict(ScanStatus.Infected, null, subject.Kind);
        FileScanLog.Harmful(logger, subject.Id);
        await RemoveHarmfulContentAsync(subject, sha256: null, HarmfulFinding.FromFileSystem(site)).ConfigureAwait(false);
        return new CheckResult(CheckOutcome.Written, ScanStatus.Infected);
    }

    /// <summary>
    /// The sweeper's look at a harmful row whose content is not marked deleted (its harmful pass), before it removes that
    /// content: when the row has no <c>file.harmful</c> audit line, the process that committed the harmful state ended
    /// before it wrote one (a kill, a crash, a drain that ran out; see the class), and this writes it now, without the
    /// finding (not recorded: the first run's finding is not stored) and with event 4301. A row decided harmful less than
    /// <paramref name="decidedBefore"/> ago may still have its own finisher at work, which writes the line with its finding:
    /// it is <see cref="MissedAudit.TooYoung"/> and its content is left to the next run.
    /// </summary>
    /// <param name="attachmentId">The harmful row.</param>
    /// <param name="decidedBefore">Rows whose harmful state was written before this moment (UTC) are old enough.</param>
    /// <param name="cancellationToken">Cancels the look (nothing is committed before the one statement).</param>
    public async Task<MissedAudit> RecordMissedHarmfulAuditAsync(Guid attachmentId, DateTime decidedBefore, CancellationToken cancellationToken)
    {
        // A condemned row too (a cancel, a deleted message): the condemned pass skips harmful rows, so this pass is the only
        // one that ever meets it, and the line is owed all the same.
        CheckSubject? subject = await store.LoadIncludingCondemnedAsync(attachmentId, cancellationToken).ConfigureAwait(false);
        if (subject is not { State: ScanStatus.Infected })
        {
            return MissedAudit.NotNeeded; // Gone, or not harmful.
        }

        string data = HarmfulAuditData(subject, subject.Sha256?.ToArray(), finding: null, node.NodeId);
        MissedAudit result = await store.WriteMissedHarmfulAuditAsync(subject.Id, data, Now(), decidedBefore, cancellationToken).ConfigureAwait(false);
        if (result == MissedAudit.Written)
        {
            FileScanLog.Harmful(logger, subject.Id);
        }

        return result;
    }

    private async Task<CheckResult> EndInfectedAsync(CheckSubject subject, ClaimedJob? claim, string site, int windowsError, CancellationToken cancellationToken)
    {
        if (subject.State == ScanStatus.Infected)
        {
            await TidyDecidedAsync(subject).ConfigureAwait(false);
            return new CheckResult(CheckOutcome.AlreadyDecided, subject.State);
        }

        FileContentLoss.LogInfected(logger, subject.Id, site, windowsError);
        return await CommitAsync(subject, ScanStatus.Infected, null, subject.Sha256 is { Length: 32 } sha ? sha.ToArray() : null, claim, HarmfulFinding.FromFileSystem(site), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<CheckResult> EndContentMissingAsync(CheckSubject subject, ClaimedJob? claim, string site, CancellationToken cancellationToken)
    {
        if (subject.State != ScanStatus.Pending)
        {
            if (!subject.ContentDeleted)
            {
                await store.MarkContentDeletedAsync(subject.Id, Now(), AfterCommit).ConfigureAwait(false);
            }

            return new CheckResult(CheckOutcome.AlreadyDecided, subject.State);
        }

        CheckResult result = await CommitAsync(subject, ScanStatus.Failed, ScanDetail.ContentMissing, sha256: null, claim, finding: null, cancellationToken)
            .ConfigureAwait(false);
        if (result.Outcome == CheckOutcome.Written)
        {
            await store.MarkContentDeletedAsync(subject.Id, Now(), AfterCommit).ConfigureAwait(false);
            FileContentLoss.LogContentMissing(logger, subject.Id, site);
        }

        return result;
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
                await TidyDecidedAsync(current).ConfigureAwait(false);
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

        // The last point the caller can stop: the writer commits inside its batch and reads its result row afterwards, so a
        // cancellation that reached that read would throw out of a committed verdict and skip all that follows. The batch is
        // one short statement bounded by its command time-out.
        cancellationToken.ThrowIfCancellationRequested();
        VerdictPublication? publication = await writer.WriteAsync(verdict, AfterCommit).ConfigureAwait(false);

        // Committed: from here on nothing is the caller's to stop (AfterCommit; the class's remarks).
        FileScanMetrics.Verdict(state, detail, subject.Kind);
        if (state == ScanStatus.Failed && detail != ScanDetail.ContentMissing)
        {
            // A file whose content disappeared says so in its own event (4321, FileContentLoss), not here.
            FileScanLog.CouldNotBeScanned(logger, subject.Id, FileScanMetrics.Detail(detail));
        }

        if (publication is not null)
        {
            await PublishAsync(publication, cancellationToken).ConfigureAwait(false);
        }

        if (state == ScanStatus.Infected)
        {
            FileScanLog.Harmful(logger, subject.Id);
            await RemoveHarmfulContentAsync(subject, sha256, finding).ConfigureAwait(false);
        }

        await store.DeleteSessionAsync(subject.Id, AfterCommit).ConfigureAwait(false);
        return new CheckResult(CheckOutcome.Written, state, detail);
    }

    /// <summary>
    /// The publication is guaranteed by the verdict's write: it committed <see cref="FileJobs.VerdictPublishJobType"/> with
    /// the revision, and an <c>api</c> node's handler publishes it (plan T10 "Yayın"). On a node that takes part in the bus
    /// (<c>api</c>) this publishes at once as well, so that the members see the verdict without waiting for the job's poll;
    /// a failure here loses nothing. When this publication succeeded, the job of the same revision is completed by its
    /// dedupe key, so the verdict is read and fanned out once; only a job another <c>api</c> node claimed in the moment
    /// between the write and this completion still runs and publishes the same revision again (harmless: rev rule).
    /// It runs after the verdict's commit with the caller's token, the one step there that may: a caller that went away
    /// only leaves the publication to the job, and nothing after this step is skipped.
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return; // The caller went away: the publication job publishes it.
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller went away: the job runs and publishes the same revision again (harmless: rev rule).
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
    /// The row's final state is committed, so this takes no caller's token (<see cref="AfterCommit"/>).
    /// </summary>
    private async Task TidyDecidedAsync(CheckSubject subject)
    {
        if (subject.State == ScanStatus.Infected && !subject.ContentDeleted)
        {
            // The first run's finding is not stored: an audit line this run still has to write says "not recorded".
            await RemoveHarmfulContentAsync(subject, subject.Sha256?.ToArray(), finding: null).ConfigureAwait(false);
        }

        await store.DeleteSessionAsync(subject.Id, AfterCommit).ConfigureAwait(false);
    }

    /// <summary>
    /// K7: a harmful file's content leaves the share; its row and one audit line stay. A file's thumbnail goes with it.
    /// When a deletion fails (a handle still open, the share down) the row keeps <c>scan_status = 2</c> with
    /// <c>content_deleted_at</c> NULL, which is exactly what the sweeper looks for (IX_attachments_by_state). It always
    /// follows a committed harmful state, so it takes no caller's token (<see cref="AfterCommit"/>).
    /// </summary>
    private async Task RemoveHarmfulContentAsync(CheckSubject subject, byte[]? sha256, HarmfulFinding? finding)
    {
        DateTime now = Now();
        string data = HarmfulAuditData(subject, sha256, finding, node.NodeId);
        await store.WriteHarmfulAuditAsync(subject.Id, data, now, AfterCommit).ConfigureAwait(false);

        // The temporary key first, whatever the finding (a file refused before or during its move has its content there;
        // a row tidied after an interrupted first run does not know where its content was refused), so a move in flight
        // cannot land after the final key was deleted. When that delete fails (another part's writer still holds the
        // object, the share blinked), the row is not marked: the sweeper's harmful pass deletes both keys later.
        bool temporaryGone = await DeleteTemporaryAsync(subject.Id).ConfigureAwait(false);
        await DeleteContentAsync(subject.Id, subject.ObjectKey, markDeleted: temporaryGone).ConfigureAwait(false);

        if (subject.Kind == AttachmentKind.File
            && await store.FindThumbnailAsync(subject.Id, AfterCommit).ConfigureAwait(false) is { ContentDeleted: false } thumbnail)
        {
            await DeleteContentAsync(thumbnail.Id, thumbnail.ObjectKey, markDeleted: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The <c>file.harmful</c> line's data (docs/data-model.md, <c>audit_logs</c>): a security record that an administrator
    /// reads, so it holds what identifies the file and the finding and nothing of the conversation (docs/admin-api.md: an
    /// administrator does not see who talked with whom). The line's target id is the attachment id, which is the
    /// harmful list's <c>id</c>; a thumbnail's line names its file in <c>thumbnailOf</c> (thumbnails are not listed).
    /// </summary>
    internal static string HarmfulAuditData(CheckSubject subject, byte[]? sha256, HarmfulFinding? finding, string nodeId)
    {
        var data = new Dictionary<string, object?>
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
        };

        // The file system's finding names where it was refused (the scanner's keys keep their order and meaning).
        if (finding?.Site is { } site)
        {
            data["site"] = site;
        }

        return JsonSerializer.Serialize(data);
    }

    /// <summary>Why a file was found harmful, as the audit line records it.</summary>
    /// <param name="Cause">
    /// <c>scanner</c>: the provider reported malware; <c>file</c>: a thumbnail of a harmful file (not scanned);
    /// <c>file-system</c>: the file system refused the content as infected (the server's real-time protection; m4-files-av).
    /// </param>
    /// <param name="AmsiResult">The provider's AMSI_RESULT value (<c>scanner</c> only).</param>
    /// <param name="Provider">The provider registered just after the scan (<c>scanner</c> only).</param>
    /// <param name="Site">Where the file system refused it (<c>file-system</c> only; <see cref="FileContentLoss.Sites"/>).</param>
    internal sealed record HarmfulFinding(string Cause, int? AmsiResult, ScannerProvider? Provider, string? Site = null)
    {
        public const string FileSystemCause = "file-system";

        public static HarmfulFinding FollowsFile { get; } = new("file", null, null);

        public static HarmfulFinding FromScanner(int amsiResult, ScannerProvider? provider) => new("scanner", amsiResult, provider);

        public static HarmfulFinding FromFileSystem(string site) => new(FileSystemCause, null, null, site);
    }

    /// <summary>
    /// Deletes a file's temporary object (an object already absent counts as deleted); false when the delete failed, which
    /// is left to the sweeper (its harmful pass deletes both keys of a row whose content is not marked deleted).
    /// </summary>
    private async Task<bool> DeleteTemporaryAsync(Guid id)
    {
        try
        {
            await blobs.DeleteAsync(BlobKeys.Temporary(id), AfterCommit).ConfigureAwait(false);
            return true;
        }
        catch (IOException ex)
        {
            FileScanLog.HarmfulRemovalDeferred(logger, id, ex.GetType().Name);
            return false;
        }
    }

    private async Task DeleteContentAsync(Guid id, string key, bool markDeleted)
    {
        try
        {
            await blobs.DeleteAsync(key, AfterCommit).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            FileScanLog.HarmfulRemovalDeferred(logger, id, ex.GetType().Name);
            return;
        }

        if (markDeleted)
        {
            await store.MarkContentDeletedAsync(id, Now(), AfterCommit).ConfigureAwait(false);
        }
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
    /// <see cref="ExpiryWarningDays"/> days before it expires unless the node renews it by itself
    /// (<paramref name="renewsItself"/>: <see cref="ScannerProofRenewal"/>). Does nothing when scanning is off.
    /// </summary>
    public async Task ReviewProofAsync(CancellationToken cancellationToken, bool renewsItself = false)
    {
        if (!options.Value.ScanWithAmsi)
        {
            return;
        }

        ScannerProvider? provider = scanner.ReadProvider();
        ScannerProof? proof = await proofs.ReadAsync(node.NodeId, cancellationToken).ConfigureAwait(false);
        ProofConditions conditions = Conditions(provider, fresh: false);
        ProofStatus status = ScannerProofs.Evaluate(proof, provider, conditions);
        NoteProofStatus(status);
        if (!renewsItself && status == ProofStatus.Valid && DaysToExpiry(proof!, conditions) is int days and <= ExpiryWarningDays)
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
