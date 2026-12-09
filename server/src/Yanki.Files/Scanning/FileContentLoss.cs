using Microsoft.Extensions.Logging;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;

namespace Yanki.Files.Scanning;

/// <summary>What <see cref="ContentProbe"/> found.</summary>
public enum ContentPresence
{
    /// <summary>One of the objects is there (the first one found ends the look).</summary>
    Present,

    /// <summary>None of the objects is there, on a share that was reachable before and after, in two looks.</summary>
    Gone,

    /// <summary>The file system refused one of them as infected (<see cref="BlobInfectedException"/>).</summary>
    Infected,

    /// <summary>The share could not answer (an outage, a denied or busy object, the share status down): nothing is judged.</summary>
    Unknown,
}

/// <summary>What <see cref="ContentProbe"/> found, with Windows' code when the file system refused an object as infected.</summary>
/// <param name="Presence">What was found.</param>
/// <param name="WindowsError">225 or 226 for <see cref="ContentPresence.Infected"/> (event 4320 names it); 0 otherwise.</param>
public readonly record struct ContentLook(ContentPresence Presence, int WindowsError = 0);

/// <summary>
/// The pause between <see cref="ContentProbe"/>'s two looks, on the caller's clock: long enough for a share that is failing
/// over (to another DFS target, another cluster node) to be seen as down by the store's calls or the share probe before a
/// second "not found" can count. Registered by <c>AddYankiFileScanning</c> with <see cref="DefaultLength"/>; a test that
/// runs on a fake clock registers <see cref="None"/>.
/// </summary>
/// <param name="time">The clock the pause is taken from.</param>
/// <param name="length">The pause; zero or less for none.</param>
public sealed class ContentProbePause(TimeProvider time, TimeSpan length)
{
    /// <summary>The product's pause.</summary>
    public static readonly TimeSpan DefaultLength = TimeSpan.FromSeconds(2);

    /// <summary>No pause (tests on a fake clock).</summary>
    public static ContentProbePause None { get; } = new(TimeProvider.System, TimeSpan.Zero);

    /// <summary>The pause.</summary>
    public TimeSpan Length => length;

    /// <summary>Waits the pause.</summary>
    public Task WaitAsync(CancellationToken cancellationToken) =>
        length > TimeSpan.Zero ? Task.Delay(length, time, cancellationToken) : Task.CompletedTask;
}

/// <summary>
/// How the product tells the three cases of m4-files-av (d) 3 apart before it ends an upload: <b>infected</b> (the file
/// system's own error for it, <see cref="BlobInfectedException"/>), <b>gone</b> (every object of the upload answers "file
/// not found" while the share's root is reachable, and the share status says the share is up before and after, in two
/// looks one after the other) and <b>unreachable</b> (anything else: an outage code, a missing or unreachable root,
/// a denied or busy object, the status down). Only "gone" and "infected" end an upload; "unknown" keeps answering 503
/// and retrying, as an outage always did.
/// </summary>
/// <remarks>
/// <para>Each object is opened for reading (an open fails with the real error; <see cref="File.Exists(string)"/> would
/// turn a network error into "not there"), the temporary object first: a complete's move is one rename, so when the
/// temporary object is gone the final one is there, and the order never sees both missing in the middle of a move.</para>
/// <para>A slow or flapping share: a call that fails with a network code is an outage (the store reports it to the share
/// status, which the probe of docs/operations.md 13.3 owns and this class does not change); "not found" counts only while
/// the root answers and the status is up at both ends of both looks, so a share that drops in between makes the answer
/// "unknown", never "gone". The two looks are a pause apart (<see cref="ContentProbePause"/>, 2 s): a share that is failing
/// over usually shows a network error or a down status within it. A share whose root answers but whose objects stay
/// missing through the pause (a wrong folder, a DFS target that is not in step) is judged "gone": docs/operations.md 13.1
/// asks every node to see the same share.</para>
/// </remarks>
public static class ContentProbe
{
    /// <summary>Looks for <paramref name="keys"/> twice; see the class.</summary>
    /// <param name="blobs">The store.</param>
    /// <param name="share">This node's share status, or null where none is registered (then the store's own root check decides).</param>
    /// <param name="keys">The upload's objects, the temporary one first.</param>
    /// <param name="pause">The pause between the looks.</param>
    /// <param name="cancellationToken">Cancels the look.</param>
    public static async Task<ContentLook> ProbeAsync(
        IBlobStore blobs,
        IFileShareStatus? share,
        IReadOnlyList<string> keys,
        ContentProbePause pause,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(pause);
        ContentLook first = await LookAsync(blobs, share, keys, cancellationToken).ConfigureAwait(false);
        if (first.Presence != ContentPresence.Gone)
        {
            return first;
        }

        await pause.WaitAsync(cancellationToken).ConfigureAwait(false);

        // The second look, after the pause: a share that dropped or came back in between makes it "unknown" (its status, its root).
        return await LookAsync(blobs, share, keys, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ContentLook> LookAsync(IBlobStore blobs, IFileShareStatus? share, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        if (share is { IsAvailable: false })
        {
            return new ContentLook(ContentPresence.Unknown);
        }

        foreach (string key in keys)
        {
            try
            {
                Stream stream = await blobs.OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
                await stream.DisposeAsync().ConfigureAwait(false);
                return new ContentLook(ContentPresence.Present);
            }
            catch (BlobInfectedException ex)
            {
                return new ContentLook(ContentPresence.Infected, ex.WindowsError);
            }
            catch (BlobNotFoundException)
            {
                // Not there, and the store found the root reachable (IBlobStore's contract): look at the next one.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new ContentLook(ContentPresence.Unknown);
            }
        }

        return new ContentLook(share is { IsAvailable: false } ? ContentPresence.Unknown : ContentPresence.Gone);
    }
}

/// <summary>An upload that ended before any attachment row existed (a part's object refused or gone).</summary>
/// <param name="Id">The upload's id.</param>
/// <param name="Kind">File or thumbnail.</param>
/// <param name="ThumbnailOf">A thumbnail's file.</param>
/// <param name="UploaderId">Who sent it.</param>
/// <param name="Size">The declared size.</param>
/// <param name="MediaType">The declared media type.</param>
/// <param name="OpenedAt">When it was opened (UTC).</param>
public sealed record LostUpload(Guid Id, AttachmentKind Kind, Guid? ThumbnailOf, Guid UploaderId, long Size, string MediaType, DateTime OpenedAt);

/// <summary>
/// Content that the file system's protection took (m4-files-av (d); docs/operations.md 13.1 and 14): the one place every
/// caller (complete, a part, the check job, download and preview, the sweeper) ends such a file. An object refused as
/// infected ends <b>harmful</b> by the documented path (<see cref="FileCheckProcessor.EndInfectedAsync(Guid, string, int, CancellationToken)"/>:
/// the verdict writer's rule, the content's removal, the <c>file.harmful</c> audit line with the finding
/// <c>file-system</c> and where, events 4301 and 4320, the admin list); a pending file whose content is gone from a
/// reachable share ends "could not be scanned" (<see cref="ScanDetail.ContentMissing"/>, event 4321) at once. A file
/// refused at a part, before its row existed, gets its row written harmful by the caller and is then ended here like any
/// other (<see cref="FinishRefusedUploadAsync"/>); a thumbnail refused there, and content lost there, have no row: the
/// caller cancels the upload and this class writes the audit line (infected) and the event.
/// <para>A caller's token stops the work only before the final state is committed; everything after the commit runs to
/// its end whatever the caller does (<see cref="FileCheckProcessor"/>'s remarks, which name who finishes what a process
/// that ended in that window left).</para>
/// </summary>
public sealed class FileContentLoss(
    FileCheckProcessor processor,
    FileCheckStore store,
    INodeInfo node,
    TimeProvider time,
    ILogger<FileContentLoss> logger,
    ContentProbePause? pause = null)
{
    /// <summary>This node's id (the <c>scanned_by</c> of a row this class's callers write harmful).</summary>
    public string NodeId => node.NodeId;

    /// <summary>The pause between <see cref="ContentProbe"/>'s looks for the callers that end what it finds.</summary>
    public ContentProbePause Pause { get; } = pause ?? new ContentProbePause(time, ContentProbePause.DefaultLength);

    /// <summary>Where the file system refused or lost an object (the <c>site</c> of events 4320, 4321 and the audit line; a closed set).</summary>
    public static class Sites
    {
        public const string Part = "part";
        public const string Complete = "complete";
        public const string Check = "check";
        public const string Download = "download";
        public const string Preview = "preview";
        public const string Sweeper = "sweeper";
    }

    /// <summary>
    /// Ends <paramref name="attachmentId"/> harmful: the file system refused it at <paramref name="site"/> with Windows' code
    /// <paramref name="windowsError"/> (225 or 226; <see cref="BlobInfectedException.WindowsError"/>).
    /// </summary>
    public Task<CheckResult> EndInfectedAsync(Guid attachmentId, string site, int windowsError, CancellationToken cancellationToken) =>
        processor.EndInfectedAsync(attachmentId, site, windowsError, cancellationToken);

    /// <summary>Ends a pending <paramref name="attachmentId"/> "could not be scanned": its content is gone (confirmed by <see cref="ContentProbe"/>).</summary>
    public Task<CheckResult> EndContentMissingAsync(Guid attachmentId, string site, CancellationToken cancellationToken) =>
        processor.EndContentMissingAsync(attachmentId, site, cancellationToken);

    /// <summary>
    /// A file upload refused as infected at a part, whose row the caller has just written harmful
    /// (<see cref="Uploads.UploadStore.RecordRefusedAsync"/>): ends it as every harmful file ends, and it is in the harmful list.
    /// It follows the commit, so no caller can cancel it.
    /// </summary>
    public Task<CheckResult> FinishRefusedUploadAsync(Guid uploadId, string site, int windowsError) =>
        processor.FinishRefusedUploadAsync(uploadId, site, windowsError);

    /// <summary>The sweeper's harmful pass: a missing audit line of a harmful row (<see cref="FileCheckProcessor.RecordMissedHarmfulAuditAsync"/>).</summary>
    public Task<MissedAudit> RecordMissedHarmfulAuditAsync(Guid attachmentId, DateTime decidedBefore, CancellationToken cancellationToken) =>
        processor.RecordMissedHarmfulAuditAsync(attachmentId, decidedBefore, cancellationToken);

    /// <summary>
    /// An upload whose temporary object the file system refused as infected and for which no row could be written (a
    /// thumbnail, which the harmful list does not show, or a session that was no longer open; the caller has cancelled
    /// it): the <c>file.harmful</c> audit line under the upload's id (finding <c>file-system</c>) and events 4301 and 4320.
    /// The cancel is committed, so no caller can cancel this. A process that ends before the line is written leaves no
    /// row for anyone to find: that line is lost (a thumbnail, or a session another request had already ended).
    /// </summary>
    public async Task RecordUploadInfectedAsync(LostUpload upload, string site, int windowsError)
    {
        ArgumentNullException.ThrowIfNull(upload);
        LogInfected(logger, upload.Id, site, windowsError);
        var subject = new CheckSubject(
            upload.Id,
            upload.Kind,
            upload.ThumbnailOf,
            upload.UploaderId,
            upload.Size,
            BlobKeys.Temporary(upload.Id),
            ScanStatus.Pending,
            ContentDeleted: false,
            Sha256: null,
            upload.OpenedAt,
            PartSize: null,
            PartCount: null,
            Parts: [],
            upload.MediaType);
        string data = FileCheckProcessor.HarmfulAuditData(subject, sha256: null, FileCheckProcessor.HarmfulFinding.FromFileSystem(site), node.NodeId);
        DateTime now = time.GetUtcNow().UtcDateTime;
        await store.WriteHarmfulAuditAsync(upload.Id, data, new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc), FileCheckProcessor.AfterCommit)
            .ConfigureAwait(false);
        FileScanLog.Harmful(logger, upload.Id);
    }

    /// <summary>An upload whose temporary object disappeared before any attachment row existed (the caller has cancelled it): event 4321.</summary>
    public void RecordUploadContentMissing(Guid uploadId, string site) => LogContentMissing(logger, uploadId, site);

    internal static void LogInfected(ILogger logger, Guid id, string site, int windowsError) =>
        FileScanLog.FileSystemInfected(logger, id, site, windowsError);

    internal static void LogContentMissing(ILogger logger, Guid id, string site) => FileScanLog.ContentMissing(logger, id, site);
}
