using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Ids;
using Yanki.Files.Scanning;

namespace Yanki.Files.Sweeping;

/// <summary>What one pass of a run did.</summary>
/// <param name="Pass">The pass.</param>
/// <param name="Outcome">How it ended.</param>
/// <param name="Counts">Objects it handled, by result.</param>
public sealed record FileSweepPassReport(FileSweepPass Pass, FileSweepOutcome Outcome, IReadOnlyDictionary<FileSweepResult, long> Counts)
{
    /// <summary>The count of <paramref name="result"/> (0 when none).</summary>
    public long Count(FileSweepResult result) => Counts.TryGetValue(result, out long value) ? value : 0;
}

/// <summary>
/// The file sweeper (m4-files-sweeper; docs/m4-plan.md §4, T8, K7; docs/operations.md §13.6): on <c>worker</c> nodes it
/// keeps the share and the database telling the same story. It removes what nobody can reach any more (expired upload
/// sessions, unbound uploads past seven days, a deleted message's attachments after the grace, a harmful file's content)
/// and finishes what an interrupted complete left half done. Several workers may run it at once.
/// </summary>
/// <remarks>
/// <para>Rules every pass keeps. <b>The database names what goes</b>: every key deleted is the row's own recorded
/// <c>object_key</c> (and only when it is exactly <see cref="BlobKeys.Final"/> of the row's id), the temporary key of
/// an id the database holds, or the final key of a cancelled (by its cancel, or fenced at its expiry) session's id that no
/// row has; the one exception is a
/// listed temporary object that no session or row names and that is older than any session could live. A final file the
/// listing finds with no row is never deleted by the listing (it is counted and reported).
/// <b>Content first, then the row</b>, and never share I/O inside a SQL transaction: a row is first claimed in SQL by a
/// fenced statement (a session is marked cancelled, an unbound file is condemned), the share is touched with no
/// transaction open, then the row goes in a short transaction that re-checks the claim. <b>A share that cannot be
/// reached or listed stops the run</b> (<see cref="BlobStoreUnavailableException"/>); it is never read as "nothing
/// there". <b>Gentle</b>: bounded pages on the filtered index of each pass, at most <see cref="MaxItemsPerPass"/> objects
/// per pass and run (a pass with two reads shares it between them), a pause between pages, one object at a
/// time.</para>
/// <para><b>Content the file system took</b> (m4-files-av (d)): an object the share refuses as infected is not an error of
/// the pass. Where the sweeper moves it (an interrupted complete) the file ends harmful through
/// <see cref="FileContentLoss"/>; where it only deletes it (content already on its way out) it counts as busy and the next
/// run tries again, by which time the server's protection has usually removed it. An unstored row whose temporary and
/// final objects are both gone from a reachable share (<see cref="ContentProbe"/>) ends "could not be scanned" at once
/// (<see cref="ScanDetail.ContentMissing"/>) instead of being reported every run.</para>
/// <para>Time is this node's <see cref="TimeProvider"/>; every cutoff that turns a lifetime written by another node into a
/// deletion carries <see cref="ClockMargin"/>, so a node whose clock runs up to that much ahead deletes nothing early.</para>
/// </remarks>
public sealed partial class FileSweeper(
    IBlobStore store,
    IFileShareStatus status,
    FileSweepStore sql,
    IOptions<FilesOptions> options,
    TimeProvider time,
    ILogger<FileSweeper> logger,
    FileContentLoss? loss = null) : BackgroundService
{
    /// <summary>Rows (or listed objects) per page.</summary>
    public const int BatchSize = 100;

    /// <summary>Most objects one pass handles in one run; the rest waits for the next run.</summary>
    public const int MaxItemsPerPass = 5_000;

    /// <summary>
    /// The bound every pass of this sweeper keeps: <see cref="MaxItemsPerPass"/>; a test sets a small one to show what a pass
    /// does when it reaches its bound without writing thousands of rows.
    /// </summary>
    internal int PassBound { get; init; } = MaxItemsPerPass;

    /// <summary>Time between two runs of the database-driven passes and the temporary listing.</summary>
    public static readonly TimeSpan RunInterval = TimeSpan.FromMinutes(10);

    /// <summary>Time between two listings of the final files (detection only).</summary>
    public static readonly TimeSpan FinalListingInterval = TimeSpan.FromHours(24);

    /// <summary>The first run after start (a starting node has other work first).</summary>
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(3);

    /// <summary>Pause between two pages.</summary>
    public static readonly TimeSpan BatchPause = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Added to every lifetime before it becomes a deletion: how far another node's clock may run behind this one's
    /// (or this one's ahead) without a session or an upload being removed before its contract says so.
    /// </summary>
    public static readonly TimeSpan ClockMargin = TimeSpan.FromHours(1);

    /// <summary>An unstored row younger than this is left to the complete that is writing it.</summary>
    public static readonly TimeSpan UnstoredMinimumAge = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A harmful row without its audit line is taken as one whose finisher ended (<see cref="FileContentLoss"/>) only once
    /// its harmful state is this old: until then the request or job that committed it may still be writing the line with
    /// its finding. Far above a finisher's few statements, and above the clock difference of nodes in one domain (Kerberos
    /// refuses more than five minutes).
    /// </summary>
    public static readonly TimeSpan UnfinishedHarmfulMinimumAge = TimeSpan.FromMinutes(15);

    /// <summary>The first month whose final folder the listing reads (no file key is older than M4).</summary>
    public static readonly DateTimeOffset FirstFileMonth = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FilesOptions _options = options.Value;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!store.IsConfigured)
        {
            return; // Files are off on this node.
        }

        try
        {
            await Task.Delay(FirstRunDelay, time, stoppingToken).ConfigureAwait(false);
            DateTimeOffset nextListing = time.GetUtcNow() + TimeSpan.FromHours(1);
            using var timer = new PeriodicTimer(RunInterval, time);
            do
            {
                bool listing = time.GetUtcNow() >= nextListing;
                await SweepOnceAsync(listing, stoppingToken).ConfigureAwait(false);
                if (listing)
                {
                    nextListing = time.GetUtcNow() + FinalListingInterval;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// One run: the harmful, session, unstored, unbound, deleted and temporary passes, then (when
    /// <paramref name="includeFinalListing"/>) the listing of the final files. A pass that finds the share unreachable or
    /// SQL failing stops the run; the passes after it wait for the next run.
    /// </summary>
    public async Task<IReadOnlyList<FileSweepPassReport>> SweepOnceAsync(bool includeFinalListing, CancellationToken cancellationToken)
    {
        var reports = new List<FileSweepPassReport>();
        if (!store.IsConfigured)
        {
            return reports;
        }

        FileSweepPass[] passes = includeFinalListing
            ? [FileSweepPass.Harmful, FileSweepPass.Sessions, FileSweepPass.Unstored, FileSweepPass.Unbound, FileSweepPass.Deleted, FileSweepPass.Temporary, FileSweepPass.FinalListing]
            : [FileSweepPass.Harmful, FileSweepPass.Sessions, FileSweepPass.Unstored, FileSweepPass.Unbound, FileSweepPass.Deleted, FileSweepPass.Temporary];
        foreach (FileSweepPass pass in passes)
        {
            FileSweepPassReport report = await RunPassAsync(pass, cancellationToken).ConfigureAwait(false);
            reports.Add(report);
            if (report.Outcome is FileSweepOutcome.ShareUnavailable or FileSweepOutcome.SqlError)
            {
                break;
            }
        }

        return reports;
    }

    /// <summary>Runs one pass, counts and logs how it ended. Never throws but for the stop.</summary>
    public async Task<FileSweepPassReport> RunPassAsync(FileSweepPass pass, CancellationToken cancellationToken)
    {
        var tally = new Tally();
        FileSweepOutcome outcome;
        Exception? error = null;
        try
        {
            outcome = pass switch
            {
                FileSweepPass.Sessions => await SweepSessionsAsync(tally, cancellationToken).ConfigureAwait(false),
                FileSweepPass.Unbound => await SweepUnboundAsync(tally, cancellationToken).ConfigureAwait(false),
                FileSweepPass.Deleted => await SweepDeletedAsync(tally, cancellationToken).ConfigureAwait(false),
                FileSweepPass.Harmful => await SweepHarmfulAsync(tally, cancellationToken).ConfigureAwait(false),
                FileSweepPass.Unstored => await SweepUnstoredAsync(tally, cancellationToken).ConfigureAwait(false),
                FileSweepPass.Temporary => await SweepTemporaryAsync(tally, cancellationToken).ConfigureAwait(false),
                FileSweepPass.FinalListing => await ListFinalFilesAsync(tally, cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(pass), pass, null),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BlobStoreUnavailableException ex)
        {
            outcome = FileSweepOutcome.ShareUnavailable;
            error = ex;
        }
        catch (Exception ex) when (ex is SqlException or DataUnavailableException or TimeoutException)
        {
            outcome = FileSweepOutcome.SqlError;
            error = ex;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A pass must never stop the node: whatever it is (a cancellation that is not the stop too), the run ends here and is logged once.
            outcome = FileSweepOutcome.Failed;
            error = ex;
        }

        string name = FileSweeperMetrics.PassName(pass);
        foreach ((FileSweepResult result, long count) in tally.Counts)
        {
            FileSweeperMetrics.Item(pass, result, count);
        }

        FileSweeperMetrics.Pass(pass, outcome);
        long removed = tally.Get(FileSweepResult.Removed);
        long repaired = tally.Get(FileSweepResult.Repaired);
        if (error is not null)
        {
            LogPassStopped(logger, name, FileSweeperMetrics.OutcomeName(outcome), removed, repaired, error.GetType().Name);
        }
        else if (removed > 0 || repaired > 0)
        {
            LogPassDone(logger, name, removed, repaired, outcome == FileSweepOutcome.Partial);
        }

        long conflicts = tally.Get(FileSweepResult.Conflict);
        long missing = tally.Get(FileSweepResult.Missing);
        long foreign = tally.Get(FileSweepResult.Foreign);
        if (conflicts > 0 || missing > 0 || foreign > 0)
        {
            LogUnresolved(logger, name, conflicts, missing, foreign);
        }

        long orphans = tally.Get(FileSweepResult.Orphan);
        if (orphans > 0)
        {
            LogOrphans(logger, orphans);
        }

        return new FileSweepPassReport(pass, outcome, tally.Counts);
    }

    /// <summary>
    /// Sessions past their expiry (plus <see cref="ClockMargin"/>). An open or cancelled one is fenced (marked cancelled:
    /// no complete can still turn it into an attachment), then, when no attachment row has its id, its temporary object
    /// and its id's final key go (a cancelled completed upload's file whose delete the share refused), with the
    /// thumbnails a file that never completed left behind, then the session and its parts. A completed one goes (row
    /// only; its file is the attachment's) once its attachment's check has written a result. Then the cancelled sessions
    /// not yet expired (<see cref="RemoveCancelledSessionAsync"/>): a cancel that could not finish is finished at the next
    /// run, not at the expiry (docs/operations.md 13.6).
    /// </summary>
    private async Task<FileSweepOutcome> SweepSessionsAsync(Tally tally, CancellationToken cancellationToken)
    {
        DateTime now = Now();
        DateTime cutoff = now - ClockMargin;
        FileSweepOutcome expired = await PagedAsync(
            tally,
            (after, limit) => sql.ReadExpiredSessionsAsync(cutoff, after, limit, cancellationToken),
            static session => new SweepCursor(session.ExpiresAt, session.Id),
            session => RemoveSessionAsync(session, cutoff, now, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        // The two reads share the pass's bound (PassBound): an expired backlog that reached it leaves the cancelled
        // sessions to the next run, and the cancelled read gets what the expired one left.
        int left = LeftOfBound(tally, expired);
        if (left == 0)
        {
            return FileSweepOutcome.Partial;
        }

        // A session whose expiry is at or after the cutoff was opened at most a lifetime plus the margin ago by its node's
        // clock; one more margin covers a node whose clock ran behind this one's (an older session is the expired read's).
        DateTime openedFrom = cutoff - FileContract.UploadSessionLifetime - ClockMargin;
        return await PagedAsync(
            tally,
            (after, limit) => sql.ReadCancelledSessionsAsync(cutoff, openedFrom, after, limit, cancellationToken),
            static session => new SweepCursor(DateTime.MinValue, session.Id),
            session => RemoveCancelledSessionAsync(session, now, cancellationToken),
            cancellationToken,
            left).ConfigureAwait(false);
    }

    /// <summary>
    /// What is left of the pass's bound for its second read, after its first read ended <paramref name="first"/>: 0 when
    /// the first reached the bound (the second waits for the next run), otherwise the bound less what the pass has seen.
    /// </summary>
    private int LeftOfBound(Tally tally, FileSweepOutcome first)
    {
        long seen = tally.Counts.Values.Sum();
        return first == FileSweepOutcome.Partial || seen >= PassBound ? 0 : PassBound - (int)seen;
    }

    /// <summary>One expired session (public for the tests that interleave other writers between read and removal).</summary>
    public async Task<FileSweepResult> RemoveSessionAsync(ExpiredUploadSession session, DateTime cutoff, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.State == UploadSessionState.Completed)
        {
            if (session.AttachmentPending)
            {
                return FileSweepResult.Waiting;
            }

            return await sql.DeleteCompletedSessionAsync(session.Id, cutoff, cancellationToken).ConfigureAwait(false)
                ? FileSweepResult.Removed
                : FileSweepResult.Waiting;
        }

        if (!await sql.FenceExpiredSessionAsync(session.Id, cutoff, cancellationToken).ConfigureAwait(false))
        {
            return FileSweepResult.Changed; // Completed meanwhile, or already gone.
        }

        return await RemoveFencedSessionAsync(session.Id, session.Kind, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One cancelled session before its expiry (m4-share-outage-polish, the lead's decision 3; public for the tests). The
    /// cancel committed the session as cancelled before it touched the share, and a cancelled session never becomes open or
    /// completed again, so it needs no fence: its content goes as an expired one's does, then the session and its parts.
    /// If the cancel is still removing the same objects, both deletes find what is left (a delete of a missing object is
    /// not an error) and the session's row goes once. A share that cannot be reached stops the pass with nothing deleted
    /// from SQL; a writer still holding the object leaves it for the next run.
    /// </summary>
    public async Task<FileSweepResult> RemoveCancelledSessionAsync(CancelledUploadSession session, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        return await RemoveFencedSessionAsync(session.Id, session.Kind, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The content of a session marked cancelled (by its cancel, or by the expired read's fence), then the session: its
    /// thumbnails' content (a file that never completed), its temporary object, its id's final key, then the rows.
    /// </summary>
    private async Task<FileSweepResult> RemoveFencedSessionAsync(Guid sessionId, AttachmentKind kind, DateTime now, CancellationToken cancellationToken)
    {
        // An attachment row with the session's id names the temporary object as its content still to be moved: then the
        // object is not this session's to delete, whatever the session's state says (a complete that wrote the row and the
        // state in two steps). The unstored pass owns it; a cancelled upload's condemned row is the deleted pass's, and the
        // session goes at a later run once that row is gone.
        if (await sql.AttachmentExistsAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            return FileSweepResult.Changed;
        }

        // A file session that never completed may have a completed thumbnail; it follows the file.
        IReadOnlyList<SweepAttachment> thumbnails = [];
        if (kind == AttachmentKind.File)
        {
            thumbnails = await sql.ReadThumbnailsAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (thumbnails.Any(static thumbnail => FinalKeyOf(thumbnail) is null))
            {
                return FileSweepResult.Foreign;
            }
        }

        try
        {
            foreach (SweepAttachment thumbnail in thumbnails)
            {
                await DeleteContentAsync(thumbnail, cancellationToken).ConfigureAwait(false);
            }

            await store.DeleteAsync(BlobKeys.Temporary(sessionId), cancellationToken).ConfigureAwait(false);

            // A session that completed and was then cancelled may still have its file at the final key when no row has its
            // id any more (a row removed by hand, or by an older build whose cancel deleted rows before content; today's
            // cancel condemns the row and the deleted pass removes content first). The key is made from the database's own
            // id, no row has that id, and a fenced session can never complete again, so nothing can reference that file.
            // The temporary object goes first, so a move still in flight cannot land after.
            if (sessionId.Version == 7)
            {
                await store.DeleteAsync(BlobKeys.Final(sessionId), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is BlobBusyException or BlobInfectedException)
        {
            return FileSweepResult.Busy; // A writer still holds it (or the server's protection is removing it); the next run finishes.
        }

        if (thumbnails.Count > 0)
        {
            await sql.DeleteOrphanThumbnailsAsync(sessionId, thumbnails, now, cancellationToken).ConfigureAwait(false);
        }

        await sql.DeleteFencedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return FileSweepResult.Removed;
    }

    /// <summary>
    /// Completed files no message bound within <see cref="FileContract.UnboundUploadLifetime"/> (plus
    /// <see cref="ClockMargin"/>): each is condemned under its conversation's lock only while still unbound, then removed
    /// at once (no grace: an older backup brings it back just as expired, and nobody can bind it).
    /// </summary>
    private Task<FileSweepOutcome> SweepUnboundAsync(Tally tally, CancellationToken cancellationToken)
    {
        DateTime now = Now();
        DateTime cutoff = now - FileContract.UnboundUploadLifetime - ClockMargin;
        return PagedAsync(
            tally,
            (after, limit) => sql.ReadUnboundAsync(cutoff, after, limit, cancellationToken),
            static file => new SweepCursor(file.OrderAt, file.Id),
            file => RemoveUnboundAsync(file, cutoff, now, cancellationToken),
            cancellationToken);
    }

    /// <summary>One unbound file past its lifetime (public for the tests that bind it between read and removal).</summary>
    public async Task<FileSweepResult> RemoveUnboundAsync(SweepAttachment file, DateTime cutoff, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (FinalKeyOf(file) is null)
        {
            return FileSweepResult.Foreign;
        }

        if (!await sql.CondemnUnboundAsync(file, cutoff, now, cancellationToken).ConfigureAwait(false))
        {
            return FileSweepResult.Changed; // Bound (or taken by another sweeper) since it was read: nothing is deleted.
        }

        return await RemoveCondemnedAsync(file, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Condemned rows: a deleted message's attachments once <see cref="FilesOptions.DeletedContentGraceDays"/> have passed
    /// (the grace exists so that a restored older backup still finds the files of the messages it brings back, so it
    /// applies only to rows bound to a message); a condemned row no message bound (a cancelled upload whose cancel could not
    /// finish, an unbound file whose removal was interrupted, their thumbnails) at once. Their thumbnails' and their own
    /// content, then the rows. Harmful rows are not read: their content is the harmful pass's and their row stays (K7).
    /// </summary>
    private Task<FileSweepOutcome> SweepDeletedAsync(Tally tally, CancellationToken cancellationToken)
    {
        DateTime now = Now();
        DateTime cutoff = now - TimeSpan.FromDays(_options.DeletedContentGraceDays);
        return PagedAsync(
            tally,
            (after, limit) => sql.ReadCondemnedAsync(cutoff, after, limit, cancellationToken),
            static file => new SweepCursor(file.OrderAt, file.Id),
            file => RemoveCondemnedAsync(file, now, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Harmful files whose content is still there (K7): their content goes, the row stays with <c>content_deleted_at</c>.
    /// A row without its <c>file.harmful</c> audit line first gets it (the process that committed it ended before it wrote
    /// it: <see cref="FileContentLoss.RecordMissedHarmfulAuditAsync"/>); such a row younger than
    /// <see cref="UnfinishedHarmfulMinimumAge"/> is left to its own finisher and waits for the next run. Then the thumbnails
    /// of harmful files whose content is still there (the verdict deletes them too, docs/protocol.md "Küçük resim"; a delete
    /// that failed then is finished here, also once the file's own content is gone). The two reads share the pass's bound
    /// (m4-closing-debts): a backlog of files that reaches it leaves the thumbnails to the next run.
    /// </summary>
    private async Task<FileSweepOutcome> SweepHarmfulAsync(Tally tally, CancellationToken cancellationToken)
    {
        DateTime now = Now();
        FileSweepOutcome files = await PagedAsync(
            tally,
            (after, limit) => sql.ReadHarmfulAsync(after, limit, cancellationToken),
            static file => new SweepCursor(file.OrderAt, file.Id),
            file => RemoveHarmfulFileAsync(file, now, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        int left = LeftOfBound(tally, files);
        if (left == 0)
        {
            return FileSweepOutcome.Partial;
        }

        return await PagedAsync(
            tally,
            (after, limit) => sql.ReadHarmfulThumbnailsAsync(after, limit, cancellationToken),
            static thumbnail => new SweepCursor(thumbnail.OrderAt, thumbnail.Id),
            thumbnail => RemoveHarmfulContentAsync(thumbnail, sql.MarkHarmfulThumbnailContentDeletedAsync, now, cancellationToken),
            cancellationToken,
            left).ConfigureAwait(false);
    }

    private async Task<FileSweepResult> RemoveHarmfulFileAsync(SweepAttachment file, DateTime now, CancellationToken cancellationToken)
    {
        if (loss is not null
            && FinalKeyOf(file) is not null
            && await loss.RecordMissedHarmfulAuditAsync(file.Id, now - UnfinishedHarmfulMinimumAge, cancellationToken).ConfigureAwait(false) == MissedAudit.TooYoung)
        {
            return FileSweepResult.Waiting; // Its finisher may be writing the line now; removing the content would hide the row from the next run.
        }

        return await RemoveHarmfulContentAsync(file, sql.MarkContentDeletedAsync, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FileSweepResult> RemoveHarmfulContentAsync(
        SweepAttachment file,
        Func<SweepAttachment, DateTime, CancellationToken, Task<bool>> markDeleted,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (FinalKeyOf(file) is null)
        {
            return FileSweepResult.Foreign;
        }

        try
        {
            await DeleteContentAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BlobBusyException or BlobInfectedException)
        {
            return FileSweepResult.Busy;
        }

        return await markDeleted(file, now, cancellationToken).ConfigureAwait(false)
            ? FileSweepResult.Removed
            : FileSweepResult.Changed;
    }

    /// <summary>
    /// Rows whose move is not recorded (<c>stored_at</c> null), older than <see cref="UnstoredMinimumAge"/>, not condemned,
    /// not harmful (a harmful row's content is the harmful pass's, at either key; it is never moved) and whose content is
    /// not known to be gone. The row was written before the move (T8), so its temporary object and its
    /// final key are both the database's: a file already at the final key is recorded; a temporary object alone is moved,
    /// then recorded (a move the file system refuses as infected ends the file harmful); both are left and reported;
    /// neither, on a share that answers, ends the file "could not be scanned" (content missing, marked gone so it is not
    /// read again; the file, never bindable, ends with the unbound pass), on a share that cannot answer it is reported.
    /// </summary>
    private Task<FileSweepOutcome> SweepUnstoredAsync(Tally tally, CancellationToken cancellationToken)
    {
        DateTime now = Now();
        DateTime cutoff = now - UnstoredMinimumAge;
        return PagedAsync(
            tally,
            (after, limit) => sql.ReadUnstoredAsync(cutoff, after, limit, cancellationToken),
            static file => new SweepCursor(file.OrderAt, file.Id),
            file => RepairUnstoredAsync(file, now, cancellationToken),
            cancellationToken);
    }

    private async Task<FileSweepResult> RepairUnstoredAsync(SweepAttachment file, DateTime now, CancellationToken cancellationToken)
    {
        string? finalKey = FinalKeyOf(file);
        if (finalKey is null)
        {
            return FileSweepResult.Foreign;
        }

        string temporaryKey = BlobKeys.Temporary(file.Id);
        BlobInfo? temporary = await store.GetInfoAsync(temporaryKey, cancellationToken).ConfigureAwait(false);
        BlobInfo? final = await store.GetInfoAsync(finalKey, cancellationToken).ConfigureAwait(false);
        switch (temporary, final)
        {
            case (null, null):
                return await SettleLostAsync(file, temporaryKey, finalKey, cancellationToken).ConfigureAwait(false);
            case ({ }, { }):
                return FileSweepResult.Conflict;
            case ({ }, null):
                try
                {
                    await store.MoveAsync(temporaryKey, finalKey, cancellationToken).ConfigureAwait(false);
                }
                catch (BlobInfectedException ex) when (loss is not null)
                {
                    await loss.EndInfectedAsync(file.Id, FileContentLoss.Sites.Sweeper, ex.WindowsError, cancellationToken).ConfigureAwait(false);
                    return FileSweepResult.Repaired;
                }
                catch (BlobInfectedException)
                {
                    return FileSweepResult.Busy;
                }
                catch (BlobBusyException)
                {
                    return FileSweepResult.Busy;
                }
                catch (BlobConflictException)
                {
                    return FileSweepResult.Conflict;
                }
                catch (BlobNotFoundException)
                {
                    return FileSweepResult.Changed; // Removed meanwhile by a condemnation.
                }

                break;
        }

        return await sql.MarkStoredAsync(file, now, cancellationToken).ConfigureAwait(false)
            ? FileSweepResult.Repaired
            : FileSweepResult.Changed;
    }

    /// <summary>
    /// An unstored row with neither object: looked at again the careful way (<see cref="ContentProbe"/>); gone from a share
    /// that answers, the file ends "could not be scanned" (content missing) or, already decided, is marked as having no
    /// content, so the pass does not report it every run; refused as infected, it ends harmful; otherwise it is reported
    /// as before (missing).
    /// </summary>
    private async Task<FileSweepResult> SettleLostAsync(SweepAttachment file, string temporaryKey, string finalKey, CancellationToken cancellationToken)
    {
        if (loss is null)
        {
            return FileSweepResult.Missing;
        }

        ContentLook look = await ContentProbe.ProbeAsync(store, status, [temporaryKey, finalKey], loss.Pause, cancellationToken).ConfigureAwait(false);
        switch (look.Presence)
        {
            case ContentPresence.Gone:
                await loss.EndContentMissingAsync(file.Id, FileContentLoss.Sites.Sweeper, cancellationToken).ConfigureAwait(false);
                return FileSweepResult.Repaired;
            case ContentPresence.Infected:
                await loss.EndInfectedAsync(file.Id, FileContentLoss.Sites.Sweeper, look.WindowsError, cancellationToken).ConfigureAwait(false);
                return FileSweepResult.Repaired;
            case ContentPresence.Present:
                return FileSweepResult.Changed; // Moved or written meanwhile: the next run looks again.
            default:
                return FileSweepResult.Missing;
        }
    }

    /// <summary>
    /// Temporary objects (listed under <c>tmp/</c>) whose id no upload session and no attachment row names, and that are
    /// older than a session can live (<see cref="FileContract.UploadSessionLifetime"/> plus <see cref="ClockMargin"/>) by
    /// both the id's own time and the object's last write: no session can still own them. An open writes its row with a
    /// fresh id, so an id that old can never get a row again.
    /// </summary>
    private async Task<FileSweepOutcome> SweepTemporaryAsync(Tally tally, CancellationToken cancellationToken)
    {
        RequireShare();
        DateTime old = Now() - FileContract.UploadSessionLifetime - ClockMargin;
        var batch = new List<Guid>(FileSweepStore.LookupBatch);
        int seen = 0;
        await foreach (BlobInfo blob in store.ListAsync(BlobKeys.TemporaryPrefix, cancellationToken).ConfigureAwait(false))
        {
            if (!TryParseTemporary(blob.Key, out Guid id))
            {
                tally.Add(FileSweepResult.Foreign);
                continue;
            }

            if (UuidV7.TimeOf(id).UtcDateTime >= old || blob.LastModified.UtcDateTime >= old)
            {
                continue; // Young enough that a session may still own it.
            }

            batch.Add(id);
            if (batch.Count == FileSweepStore.LookupBatch)
            {
                await DeleteUnknownTemporariesAsync(batch, tally, cancellationToken).ConfigureAwait(false);
                seen += batch.Count;
                batch.Clear();
                if (seen >= PassBound)
                {
                    return FileSweepOutcome.Partial;
                }

                await Task.Delay(BatchPause, time, cancellationToken).ConfigureAwait(false);
            }
        }

        await DeleteUnknownTemporariesAsync(batch, tally, cancellationToken).ConfigureAwait(false);
        return FileSweepOutcome.Complete;
    }

    private async Task DeleteUnknownTemporariesAsync(List<Guid> ids, Tally tally, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return;
        }

        HashSet<Guid> known = await sql.ReadKnownIdsAsync(ids, cancellationToken).ConfigureAwait(false);
        foreach (Guid id in ids)
        {
            if (known.Contains(id))
            {
                continue; // A session or a row names it: its pass decides.
            }

            try
            {
                await store.DeleteAsync(BlobKeys.Temporary(id), cancellationToken).ConfigureAwait(false);
                tally.Add(FileSweepResult.Removed);
            }
            catch (Exception ex) when (ex is BlobBusyException or BlobInfectedException)
            {
                tally.Add(FileSweepResult.Busy);
            }
        }
    }

    /// <summary>
    /// Lists the final files month by month and counts those no attachment row names. They are never deleted (the lead's
    /// decision, docs/m4-plan.md "Dalga 1'in durumu"). In normal operation no path creates one: every removal deletes the
    /// content before the row (the cancel condemns the row first), and a crash between the steps leaves a row, never a
    /// file alone. Such a file comes from a database restored from a backup older than the file, a database that is not
    /// this share's, a row removed by hand (in the last two it is still referenced by the right database), the M4
    /// migration's down step, or a committed row lost by the database itself (docs/operations.md 13.4).
    /// </summary>
    private async Task<FileSweepOutcome> ListFinalFilesAsync(Tally tally, CancellationToken cancellationToken)
    {
        DateTimeOffset last = time.GetUtcNow().AddMonths(1);
        var batch = new List<string>(FileSweepStore.LookupBatch);
        for (DateTimeOffset month = FirstFileMonth; month <= last; month = month.AddMonths(1))
        {
            RequireShare();
            string prefix = BlobKeys.FinalMonthPrefix(month.Year, month.Month);
            await foreach (BlobInfo blob in store.ListAsync(prefix, cancellationToken).ConfigureAwait(false))
            {
                batch.Add(blob.Key);
                if (batch.Count == FileSweepStore.LookupBatch)
                {
                    await CountOrphansAsync(batch, tally, cancellationToken).ConfigureAwait(false);
                    batch.Clear();
                    await Task.Delay(BatchPause, time, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await CountOrphansAsync(batch, tally, cancellationToken).ConfigureAwait(false);
        return FileSweepOutcome.Complete;
    }

    private async Task CountOrphansAsync(List<string> keys, Tally tally, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return;
        }

        HashSet<string> known = await sql.ReadKnownKeysAsync(keys, cancellationToken).ConfigureAwait(false);
        foreach (string key in keys)
        {
            // A file whose row was removed after the listing saw it was removed with it (content goes first): look again.
            if (!known.Contains(key) && await store.GetInfoAsync(key, cancellationToken).ConfigureAwait(false) is not null)
            {
                tally.Add(FileSweepResult.Orphan);
            }
        }
    }

    /// <summary>
    /// Removes a condemned row: the content of its thumbnails and its own (temporary object first, then the final key:
    /// a concurrent move of the temporary object can then never land after the final key was deleted), then the rows.
    /// </summary>
    private async Task<FileSweepResult> RemoveCondemnedAsync(SweepAttachment file, DateTime now, CancellationToken cancellationToken)
    {
        if (FinalKeyOf(file) is null)
        {
            return FileSweepResult.Foreign;
        }

        IReadOnlyList<SweepAttachment> thumbnails = await sql.ReadThumbnailsAsync(file.Id, cancellationToken).ConfigureAwait(false);
        if (thumbnails.Any(static thumbnail => FinalKeyOf(thumbnail) is null))
        {
            return FileSweepResult.Foreign;
        }

        try
        {
            foreach (SweepAttachment thumbnail in thumbnails)
            {
                await DeleteContentAsync(thumbnail, cancellationToken).ConfigureAwait(false);
            }

            await DeleteContentAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BlobBusyException or BlobInfectedException)
        {
            return FileSweepResult.Busy;
        }

        return await sql.DeleteCondemnedAsync(file, thumbnails, now, cancellationToken).ConfigureAwait(false)
            ? FileSweepResult.Removed
            : FileSweepResult.Changed;
    }

    /// <summary>Deletes a row's temporary object, then its recorded final key (checked by the caller).</summary>
    private async Task DeleteContentAsync(SweepAttachment file, CancellationToken cancellationToken)
    {
        await store.DeleteAsync(BlobKeys.Temporary(file.Id), cancellationToken).ConfigureAwait(false);
        await store.DeleteAsync(FinalKeyOf(file)!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The row's recorded final key when it is exactly the key its id makes (<see cref="BlobKeys.Final"/>); null
    /// otherwise: such a row is left alone, so one row can never delete another row's file.
    /// </summary>
    public static string? FinalKeyOf(SweepAttachment file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Id.Version != 7)
        {
            return null;
        }

        string expected = BlobKeys.Final(file.Id);
        return string.Equals(file.ObjectKey, expected, StringComparison.Ordinal) ? file.ObjectKey : null;
    }

    private static bool TryParseTemporary(string key, out Guid id)
    {
        id = Guid.Empty;
        return key.StartsWith(BlobKeys.TemporaryPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(key.AsSpan(BlobKeys.TemporaryPrefix.Length), "N", out id)
            && id.Version == 7
            && string.Equals(BlobKeys.Temporary(id), key, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads and handles pages of at most <see cref="BatchSize"/> rows, never more than <paramref name="bound"/> rows in all
    /// (the pass's bound, <see cref="PassBound"/>, unless a pass gives a read the part of it another read left): the last
    /// page asks only for what is left of the bound, so a pass never looks at more than its bound. Complete when a page
    /// came back shorter than it asked; Partial when the bound was reached (no pause after the last page).
    /// </summary>
    private async Task<FileSweepOutcome> PagedAsync<T>(
        Tally tally,
        Func<SweepCursor, int, Task<IReadOnlyList<T>>> read,
        Func<T, SweepCursor> cursorOf,
        Func<T, Task<FileSweepResult>> handle,
        CancellationToken cancellationToken,
        int? bound = null)
    {
        int limit = bound ?? PassBound;
        SweepCursor cursor = SweepCursor.Start;
        int seen = 0;
        while (seen < limit)
        {
            RequireShare();
            int asked = Math.Min(BatchSize, limit - seen);
            IReadOnlyList<T> page = await read(cursor, asked).ConfigureAwait(false);
            foreach (T item in page)
            {
                tally.Add(await handle(item).ConfigureAwait(false));
                cursor = cursorOf(item);
            }

            seen += page.Count;
            if (page.Count < asked)
            {
                return FileSweepOutcome.Complete;
            }

            if (seen >= limit)
            {
                break;
            }

            await Task.Delay(BatchPause, time, cancellationToken).ConfigureAwait(false);
        }

        return FileSweepOutcome.Partial;
    }

    /// <summary>Stops the pass when this node already knows the share is down (a dead SMB share blocks every call).</summary>
    private void RequireShare()
    {
        if (!status.IsAvailable)
        {
            throw new BlobStoreUnavailableException("The file share is unavailable on this node.");
        }
    }

    private DateTime Now()
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileSweeperFirst, Level = LogLevel.Warning, Message = "The file sweeper's {Pass} pass stopped before its end ({Reason}, {Error}); it had removed {Removed} and repaired {Repaired} objects, nothing half done was deleted, and the rest waits for the next run (docs/operations.md 13.6).")]
    private static partial void LogPassStopped(ILogger logger, string pass, string reason, long removed, long repaired, string error);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileSweeperFirst + 1, Level = LogLevel.Information, Message = "The file sweeper's {Pass} pass removed {Removed} and repaired {Repaired} objects (reached its bound: {Partial}).")]
    private static partial void LogPassDone(ILogger logger, string pass, long removed, long repaired, bool partial);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileSweeperFirst + 2, Level = LogLevel.Warning, Message = "The file sweeper found {Count} files under files/ that no attachment row names; they are kept (docs/operations.md 13.6).")]
    private static partial void LogOrphans(ILogger logger, long count);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileSweeperFirst + 3, Level = LogLevel.Warning, Message = "The file sweeper's {Pass} pass left objects it cannot resolve: {Conflicts} with both a temporary and a final file, {Missing} with neither, {Foreign} with a key it did not make (docs/operations.md 13.6).")]
    private static partial void LogUnresolved(ILogger logger, string pass, long conflicts, long missing, long foreign);

    private sealed class Tally
    {
        private readonly Dictionary<FileSweepResult, long> _counts = [];

        public IReadOnlyDictionary<FileSweepResult, long> Counts => _counts;

        public void Add(FileSweepResult result) =>
            _counts[result] = Get(result) + 1;

        public long Get(FileSweepResult result) => _counts.TryGetValue(result, out long value) ? value : 0;
    }
}
