using System.Buffers;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Ids;
using Yanki.Files.Scanning;

namespace Yanki.Files.Uploads;

/// <summary>
/// The upload protocol on the server (docs/protocol.md "Yükleme (T8)", docs/m4-plan.md T8): open, part, state, complete,
/// cancel. Sessions and recorded parts live in SQL (<see cref="UploadStore"/>), bytes in one temporary object per session
/// on the share (<see cref="IBlobStore"/>), so any node can take any request of an upload.
/// </summary>
/// <remarks>
/// <para>The rules the files study fixed: a part is written, flushed, recorded and only then answered; a recorded part is
/// never written again (a repeat is answered from SQL); completeness comes from the part rows, never from the object's
/// length; complete records the final key before the move and never reads the file; a move refused by an open handle is
/// "retry" (503). No SQL transaction is open while the share is touched.</para>
/// <para>Two sends of the same unrecorded part can overlap only across nodes (on one node <see cref="PartWriteGate"/>
/// serializes them). With the same bytes (a client's retry) the range ends the same; with different bytes the range may
/// hold the loser's bytes under the winner's recorded digest, and the check job after complete, which compares every
/// part with its row, ends the file "could not be scanned". Such a file is never served, but the second sender got 204
/// (or 409) and the upload fails late. This is a known limit of M4, decided by the lead (review finding F3): the store's
/// contract gets no lock on a part's byte range, because our client resends a part's bytes unchanged, different bytes
/// need a misbehaving client, and the outcome is safe (never clean). The plan records it, and the protocol at the
/// level-4 freeze.</para>
/// <para>The job after a complete (<see cref="FileJobs.CheckJobType"/>) is enqueued through the seam, on its own
/// connection, after the attachment row says the move is done; it is not in that transaction because the queue opens
/// its own connection. If the enqueue fails transiently the complete answers 503 and its repeat enqueues again (the
/// dedupe key keeps one live job); if the client never repeats, the scan package's sweep finds the pending attachment
/// without a live job (<c>IX_attachments_pending</c>, docs/data-model.md "Tarama kuyruğu").</para>
/// <para><b>Content the file system took</b> (m4-files-av (d); <see cref="FileContentLoss"/>, <see cref="ContentProbe"/>).
/// When the share refuses the upload's object as infected, or the object is simply not there on a reachable share, the
/// upload ends at once and every later request of it answers <c>404</c> (the upload no longer exists; docs/protocol.md
/// "Tamamlama sırası"): at complete the attachment row ends harmful (refused) or "could not be scanned"
/// (<see cref="ScanDetail.ContentMissing"/>), at a part, before any row exists, the upload is cancelled. A share that cannot
/// answer keeps the old answer, 503, and the client retries.</para>
/// </remarks>
public sealed partial class FileUploads(
    UploadStore store,
    IBlobStore blobs,
    IFileShareStatus share,
    FilePolicyReader policy,
    IJobQueue jobs,
    UuidV7 ids,
    TimeProvider time,
    ILogger<FileUploads> logger,
    FileContentLoss? loss = null)
{
    /// <summary>The block a part is received in: read from the body, hashed, written at its offset (files study, point 4).</summary>
    public const int ReceiveBlockBytes = 1024 * 1024;

    private static readonly Meter Meter = new(Core.Diagnostics.YankiInstruments.Meters.Files);
    private static readonly Counter<long> StalledParts = Meter.CreateCounter<long>(
        Core.Diagnostics.YankiInstruments.Files.StalledParts, "{request}", "Part requests ended because their body made no progress.");

    private readonly PartWriteGate _gate = new();
    private readonly LogRateGate _shareLog = new(DataFailureLog.Interval, time);
    private readonly LogRateGate _stallLog = new(DataFailureLog.Interval, time);

    /// <summary>Opens an upload (docs/protocol.md "Açma sırası", after the format step).</summary>
    public async Task<UploadOutcome> OpenAsync(Guid userId, OpenUpload request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DateTime now = Now();
        Guid conversationId;
        if (request.PreviewOf is { } previewOf)
        {
            // The thumbnail's file: the caller's own file upload, not cancelled, its message not deleted; then not expired.
            UploadRecord? file = await store.LoadAsync(previewOf, part: null, withParts: false, cancellationToken).ConfigureAwait(false);
            if (file is null || file.UploaderId != userId || file.Kind != AttachmentKind.File || IsGone(file))
            {
                return UploadOutcome.Refused(UploadRefusal.NotFound);
            }

            if (ExpiresAt(file) is { } expires && now >= expires)
            {
                return UploadOutcome.Refused(UploadRefusal.Expired);
            }

            if (file.ConversationArchived)
            {
                return UploadOutcome.Refused(UploadRefusal.Forbidden);
            }

            conversationId = file.ConversationId;
            if (request.Size > FileContract.MaxThumbnailBytes)
            {
                return UploadOutcome.Refused(UploadRefusal.LimitExceeded);
            }
        }
        else
        {
            conversationId = request.ConversationId!.Value;
            (bool Archived, bool Member)? conversation = await store.ReadConversationAsync(conversationId, userId, cancellationToken).ConfigureAwait(false);
            if (conversation is not { Member: true } facts)
            {
                return UploadOutcome.Refused(UploadRefusal.NotFound);
            }

            if (facts.Archived)
            {
                return UploadOutcome.Refused(UploadRefusal.Forbidden);
            }

            EffectiveFilePolicy current = await ReadPolicyAsync(cancellationToken).ConfigureAwait(false);
            if (request.Size > current.MaxFileBytes)
            {
                return UploadOutcome.Refused(UploadRefusal.LimitExceeded);
            }

            if (current.IsBlocked(request.Name!))
            {
                return UploadOutcome.Refused(UploadRefusal.TypeBlocked);
            }
        }

        var session = new NewSession(
            ids.Next(),
            request.IsThumbnail ? AttachmentKind.Thumbnail : AttachmentKind.File,
            request.PreviewOf,
            conversationId,
            userId,
            request.Name ?? string.Empty,
            request.MediaType,
            request.Size,
            FileContract.PartBytes,
            FileContract.PartCount(request.Size),
            request.Placeholder,
            request.Width,
            request.Height,
            now,
            now + FileContract.UploadSessionLifetime);

        // The unbound limit comes before the share in the order; with the share known to be down only the check runs.
        bool shareUp = share.IsAvailable;
        if (!await store.TryOpenAsync(session, insert: shareUp, cancellationToken).ConfigureAwait(false))
        {
            return UploadOutcome.Refused(UploadRefusal.LimitExceeded);
        }

        if (!shareUp)
        {
            return UploadOutcome.Refused(UploadRefusal.Unavailable);
        }

        try
        {
            await blobs.CreateTemporaryAsync(BlobKeys.Temporary(session.Id), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BlobStoreException or OperationCanceledException)
        {
            // Never a half-open session: the row goes (if this fails too, the sweeper removes it after its 24 hours).
            await DiscardOpenAsync(session.Id).ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            ShareFailed("open", ex.GetType().Name);
            return UploadOutcome.Refused(UploadRefusal.Unavailable);
        }

        return UploadOutcome.Accepted(new UploadView(
            session.Id,
            session.Kind,
            session.ConversationId,
            session.MediaType,
            session.Size,
            session.PartSize,
            [],
            new DateTimeOffset(session.ExpiresAt, TimeSpan.Zero),
            request.IsThumbnail ? null : session.FileName,
            session.ThumbnailOf,
            Completed: false,
            Bound: false,
            Attachment: null));
    }

    /// <summary>
    /// Stores part <paramref name="partText"/> of upload <paramref name="id"/> (docs/protocol.md "Parça sırası"). The body
    /// is read in <see cref="ReceiveBlockBytes"/> blocks, hashed and written at the part's offset as it arrives; never
    /// more than the part's length is written, never outside its range, and never into a recorded part.
    /// </summary>
    /// <param name="userId">The caller.</param>
    /// <param name="id">The upload.</param>
    /// <param name="partText">The part number as the path carries it.</param>
    /// <param name="digestHeader">The single <c>Content-Digest</c> value, or null when absent or repeated.</param>
    /// <param name="contentLength">The request's <c>Content-Length</c>, when it has one.</param>
    /// <param name="body">The request body.</param>
    /// <param name="cancellationToken">The request's token.</param>
    /// <exception cref="UploadPartStalledException">
    /// The body brought no byte for <see cref="FileContract.PartStallTimeout"/> while the node waited for one: nothing of the
    /// part is recorded, the part's gate is left, and the caller aborts the request (docs/protocol.md "Durgun parça").
    /// </exception>
    public async Task<UploadRefusal> PutPartAsync(
        Guid userId,
        Guid id,
        string partText,
        string? digestHeader,
        long? contentLength,
        Stream body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        int? parsedPart = int.TryParse(partText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) ? n : null;
        UploadRecord? upload = await store.LoadAsync(id, parsedPart is >= 1 ? parsedPart : null, withParts: false, cancellationToken).ConfigureAwait(false);
        if (upload is null || upload.UploaderId != userId || IsGone(upload))
        {
            return UploadRefusal.NotFound;
        }

        if (ExpiresAt(upload) is { } expires && Now() >= expires)
        {
            return UploadRefusal.Expired;
        }

        if (parsedPart is not { } part || part < 1 || part > upload.PartCount || !TryParseDigest(digestHeader, out byte[]? expected))
        {
            return UploadRefusal.BadRequest;
        }

        if (upload.RecordedPartSha256 is { } recorded)
        {
            return CryptographicOperations.FixedTimeEquals(recorded, expected) ? UploadRefusal.None : UploadRefusal.Conflict;
        }

        if (upload.Attachment is not null)
        {
            // The complete started, so every part was recorded; the check job may have deleted the part rows since. The
            // share is not touched (the temporary object is moved): 204, as the state answers every part as received.
            return UploadRefusal.None;
        }

        int length = PartLength(upload, part);
        if (contentLength is { } declared && declared != length)
        {
            return UploadRefusal.BadRequest;
        }

        using (await _gate.EnterAsync(id, part, cancellationToken).ConfigureAwait(false))
        {
            // Read the row again inside the gate, always: a request of this node may have recorded the part between the
            // read above and this entry and left the gate already (a recorded part is never written again).
            UploadRefusal? answered = await AnswerFromSqlAsync(userId, id, part, expected, cancellationToken).ConfigureAwait(false);
            if (answered is { } done)
            {
                return done;
            }

            (ReceiveResult received, int windowsError) = await ReceiveAsync(id, upload.Kind, (long)(part - 1) * upload.PartSize, length, expected, body, cancellationToken).ConfigureAwait(false);
            if (received == ReceiveResult.ObjectMissing)
            {
                // The temporary object is gone: a complete moved it after the read above (the part is recorded now),
                // a cancel removed it, or it was lost. SQL tells which; a loss on a share that answers ends the upload
                // (m4-files-av (d) 2), only a share that cannot answer is a share failure.
                if (await AnswerFromSqlAsync(userId, id, part, expected, cancellationToken).ConfigureAwait(false) is { } settled)
                {
                    return settled;
                }

                ContentLook look = await ProbeAsync(id, finalKey: null, cancellationToken).ConfigureAwait(false);
                if (look.Presence is ContentPresence.Gone or ContentPresence.Infected && loss is not null)
                {
                    return await EndPartLossAsync(userId, upload, look.Presence == ContentPresence.Infected, look.WindowsError, cancellationToken).ConfigureAwait(false);
                }

                ShareFailed("part", nameof(BlobNotFoundException));
                return UploadRefusal.Unavailable;
            }

            if (received == ReceiveResult.Infected && loss is not null)
            {
                // The server's real-time protection refused the temporary object (m4-files-av (d) 1).
                return await EndPartLossAsync(userId, upload, infected: true, windowsError, cancellationToken).ConfigureAwait(false);
            }

            if (received != ReceiveResult.Stored)
            {
                return received switch
                {
                    ReceiveResult.WrongLength => UploadRefusal.BadRequest,
                    ReceiveResult.DigestMismatch => UploadRefusal.DigestMismatch,
                    _ => UploadRefusal.Unavailable,
                };
            }

            if (await store.RecordPartAsync(id, userId, part, length, expected, Now(), cancellationToken).ConfigureAwait(false))
            {
                return UploadRefusal.None;
            }

            // Not recorded: already recorded by another request, or the session was cancelled or expired meanwhile.
            return await AnswerFromSqlAsync(userId, id, part, expected, cancellationToken).ConfigureAwait(false)
                ?? UploadRefusal.Unavailable;
        }
    }

    /// <summary>
    /// The upload as the server holds it (docs/protocol.md, <c>GET /api/v1/uploads/{id}</c>). It is also the question a client
    /// waiting on <c>503 unavailable</c> asks instead of sending a part again: an upload not completed carries
    /// <see cref="UploadView.Unavailable"/> while the share is out of reach by the node's known state
    /// (<see cref="IFileShareStatus"/>: the monitor's last probe and the store's own failures). The answer costs the one SQL
    /// read it always did; the share is neither probed nor touched.
    /// </summary>
    public async Task<UploadOutcome> GetAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        UploadRecord? upload = await store.LoadAsync(id, part: null, withParts: true, cancellationToken).ConfigureAwait(false);
        if (Check(upload, userId) is { } refusal)
        {
            return UploadOutcome.Refused(refusal);
        }

        UploadView view = View(upload!);
        return UploadOutcome.Accepted(view.Completed || share.IsAvailable ? view : view with { Unavailable = true });
    }

    /// <summary>
    /// Completes an upload (docs/protocol.md "Tamamlama sırası"): repeatable, and it never reads the file. The final key
    /// is recorded with the attachment row before the move; a repeat that finds the row finishes the move (or finds the
    /// file in place) and answers the same attachment.
    /// </summary>
    public async Task<UploadOutcome> CompleteAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        UploadRecord? upload = await store.LoadAsync(id, part: null, withParts: false, cancellationToken).ConfigureAwait(false);
        if (Check(upload, userId) is { } refusal)
        {
            return UploadOutcome.Refused(refusal);
        }

        string finalKey = BlobKeys.Final(id);
        if (upload!.Attachment is null)
        {
            // Parts missing and a second thumbnail come before the share in the order: with the share down, checks only.
            bool shareUp = share.IsAvailable;
            BeginComplete begun = await store.BeginCompleteAsync(id, userId, finalKey, Now(), insert: shareUp, cancellationToken).ConfigureAwait(false);
            switch (begun)
            {
                case BeginComplete.NotFound:
                    return UploadOutcome.Refused(UploadRefusal.NotFound);
                case BeginComplete.Expired:
                    return UploadOutcome.Refused(UploadRefusal.Expired);
                case BeginComplete.PartsMissing:
                    return UploadOutcome.Refused(UploadRefusal.PartsMissing);
                case BeginComplete.ThumbnailExists:
                    return UploadOutcome.Refused(UploadRefusal.Conflict);
                case BeginComplete.Started when !shareUp:
                    return UploadOutcome.Refused(UploadRefusal.Unavailable);
                default:
                    // Started now, or by a concurrent complete: either way the move below finishes it.
                    break;
            }
        }
        else if (upload.Attachment.StoredAt is not null)
        {
            // A repeat of a finished complete: the same answer. The check job is enqueued again only while the attachment
            // is still unchecked (the dedupe key finds a live one; a finished one wrote a state other than Pending).
            if (upload.Attachment.ScanStatus == ScanStatus.Pending)
            {
                await EnqueueCheckAsync(id, cancellationToken).ConfigureAwait(false);
            }

            return await ViewAfterCompleteAsync(userId, id, cancellationToken).ConfigureAwait(false);
        }
        else if (!share.IsAvailable)
        {
            return UploadOutcome.Refused(UploadRefusal.Unavailable);
        }

        try
        {
            // Moved now, or AlreadyMoved: a repeat finds the file in place and finishes the row.
            await blobs.MoveAsync(BlobKeys.Temporary(id), finalKey, cancellationToken).ConfigureAwait(false);
        }
        catch (BlobInfectedException ex) when (loss is not null)
        {
            // The server's real-time protection refused the assembled file: it ends harmful, the upload is over (404).
            await loss.EndInfectedAsync(id, FileContentLoss.Sites.Complete, ex.WindowsError, cancellationToken).ConfigureAwait(false);
            return UploadOutcome.Refused(UploadRefusal.NotFound);
        }
        catch (BlobNotFoundException)
        {
            // Neither object exists: cancelled meanwhile (the rows are gone), or the temporary object was lost.
            UploadRecord? now = await store.LoadAsync(id, part: null, withParts: false, cancellationToken).ConfigureAwait(false);
            if (Check(now, userId) is { } gone)
            {
                return UploadOutcome.Refused(gone);
            }

            // Gone from a share that answers (twice): not an outage. The upload ends at once and the attachment "could not be
            // scanned"; a share that cannot answer is still 503 (m4-files-av (d) 2, 3).
            ContentLook look = await ProbeAsync(id, finalKey, cancellationToken).ConfigureAwait(false);
            switch (look.Presence)
            {
                case ContentPresence.Gone when loss is not null:
                    await loss.EndContentMissingAsync(id, FileContentLoss.Sites.Complete, cancellationToken).ConfigureAwait(false);
                    return UploadOutcome.Refused(UploadRefusal.NotFound);
                case ContentPresence.Infected when loss is not null:
                    await loss.EndInfectedAsync(id, FileContentLoss.Sites.Complete, look.WindowsError, cancellationToken).ConfigureAwait(false);
                    return UploadOutcome.Refused(UploadRefusal.NotFound);
                case ContentPresence.Present:
                    // Moved (or written back) meanwhile: the repeat finishes it.
                    return UploadOutcome.Refused(UploadRefusal.Unavailable);
            }

            LogMoveFailure(logger, "missing");
            return UploadOutcome.Refused(UploadRefusal.Unavailable);
        }
        catch (BlobBusyException)
        {
            // A writer's handle is still open on the temporary object: retry.
            return UploadOutcome.Refused(UploadRefusal.Unavailable);
        }
        catch (BlobStoreException ex)
        {
            ShareFailed("complete", ex.GetType().Name);
            return UploadOutcome.Refused(UploadRefusal.Unavailable);
        }

        await store.MarkStoredAsync(id, Now(), cancellationToken).ConfigureAwait(false);
        await EnqueueCheckAsync(id, cancellationToken).ConfigureAwait(false);
        return await ViewAfterCompleteAsync(userId, id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels an upload no message carries (docs/protocol.md "İptal sırası"), an expired one too. Content first, then the
    /// row, as everywhere in the files module: the transaction marks the sessions cancelled and condemns the completed rows
    /// (so no send can bind them, every later request is 404 and the unbound limit no longer counts them); after the
    /// commit the objects are deleted, and only then the rows and sessions whose objects are gone. What the share refuses
    /// stays condemned (or cancelled) for the sweeper, which removes the content and then the row. The request's token stops
    /// the cancel only before its transaction commits; the removal after it runs to its end (<see cref="FileCheckProcessor.AfterCommit"/>),
    /// so a part's loss that cancelled the upload still records why.
    /// </summary>
    public async Task<UploadRefusal> CancelAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        CancelPlan plan = await store.CancelAsync(id, userId, Now(), cancellationToken).ConfigureAwait(false);
        if (plan.Refusal != UploadRefusal.None)
        {
            return plan.Refusal;
        }

        CancellationToken afterCommit = FileCheckProcessor.AfterCommit;
        var goneRows = new List<Guid>(plan.Rows.Count);
        var goneSessions = new List<Guid>(plan.Sessions.Count);
        if (share.IsAvailable)
        {
            foreach (CancelledRow row in plan.Rows)
            {
                // Only the key the row's own id makes (a row never deletes another row's file; the sweeper reports such a
                // row). The temporary object first, then the final key: a move still in flight cannot land after.
                if (string.Equals(row.ObjectKey, BlobKeys.Final(row.Id), StringComparison.Ordinal)
                    && await TryDeleteAsync(BlobKeys.Temporary(row.Id), afterCommit).ConfigureAwait(false)
                    && await TryDeleteAsync(row.ObjectKey, afterCommit).ConfigureAwait(false))
                {
                    goneRows.Add(row.Id);
                    if (plan.Sessions.Contains(row.Id))
                    {
                        goneSessions.Add(row.Id);
                    }
                }
            }

            foreach (Guid session in plan.Sessions)
            {
                if (!plan.Rows.Any(row => row.Id == session)
                    && await TryDeleteAsync(BlobKeys.Temporary(session), afterCommit).ConfigureAwait(false))
                {
                    goneSessions.Add(session);
                }
            }
        }

        if (goneRows.Count > 0 || goneSessions.Count > 0)
        {
            try
            {
                await store.FinishCancelAsync(plan.ConversationId, goneRows, goneSessions, Now(), afterCommit).ConfigureAwait(false);
            }
            catch (DataUnavailableException)
            {
                // The cancel is done: the rows are condemned and the sessions cancelled; the sweeper removes them.
            }
        }

        return UploadRefusal.None;
    }

    /// <summary>
    /// Ends an upload whose temporary object the file system refused as infected or lost, before any attachment row exists,
    /// and the part answers 404: the upload no longer exists. A <b>file refused as infected</b> gets its attachment row
    /// written in its final harmful state and ends as every harmful file ends, so it is in the admin's harmful list (the
    /// lead's decision on m4-files-av, F3; <see cref="UploadStore.RecordRefusedAsync"/>); if a complete wrote the row
    /// meanwhile, that row ends harmful. Otherwise (a thumbnail, which the list does not show, content lost, or a session
    /// no longer open) the upload is cancelled (its object, if still there, goes now or with the sweeper; a file's cancel
    /// takes its thumbnails with it) and the loss is recorded (the <c>file.harmful</c> audit line when refused; events
    /// 4320 or 4321).
    /// </summary>
    private async Task<UploadRefusal> EndPartLossAsync(Guid userId, UploadRecord upload, bool infected, int windowsError, CancellationToken cancellationToken)
    {
        if (infected && upload.Kind == AttachmentKind.File)
        {
            // The request's token stops this only before the harmful row is committed (by RecordRefusedAsync here, by the
            // verdict's write for a row a complete wrote meanwhile); what follows the commit runs to its end whatever the
            // client does (FileCheckProcessor.AfterCommit). Before the commit, the client's repeat of the part meets the
            // refused object again; if it never comes, the sweeper removes the object with the session.
            switch (await store.RecordRefusedAsync(upload.Id, userId, BlobKeys.Final(upload.Id), loss!.NodeId, Now(), cancellationToken).ConfigureAwait(false))
            {
                case RecordRefused.Written:
                    await loss.FinishRefusedUploadAsync(upload.Id, FileContentLoss.Sites.Part, windowsError).ConfigureAwait(false);
                    return UploadRefusal.NotFound;
                case RecordRefused.RowExists:
                    await loss.EndInfectedAsync(upload.Id, FileContentLoss.Sites.Part, windowsError, cancellationToken).ConfigureAwait(false);
                    return UploadRefusal.NotFound;
            }
        }

        await CancelAsync(userId, upload.Id, cancellationToken).ConfigureAwait(false);
        if (infected)
        {
            DateTime opened = upload.SessionExpiresAt is { } expires ? expires - FileContract.UploadSessionLifetime : Now();
            await loss!.RecordUploadInfectedAsync(
                new LostUpload(upload.Id, upload.Kind, upload.ThumbnailOf, upload.UploaderId, upload.Size, upload.MediaType, opened),
                FileContentLoss.Sites.Part,
                windowsError).ConfigureAwait(false);
        }
        else
        {
            loss!.RecordUploadContentMissing(upload.Id, FileContentLoss.Sites.Part);
        }

        return UploadRefusal.NotFound;
    }

    /// <summary>Looks for the upload's objects (temporary first) on this node's share (<see cref="ContentProbe"/>).</summary>
    private Task<ContentLook> ProbeAsync(Guid id, string? finalKey, CancellationToken cancellationToken) =>
        ContentProbe.ProbeAsync(
            blobs,
            share,
            finalKey is null ? [BlobKeys.Temporary(id)] : [BlobKeys.Temporary(id), finalKey],
            loss?.Pause ?? new ContentProbePause(time, ContentProbePause.DefaultLength),
            cancellationToken);

    /// <summary>Deletes one object of a cancelled upload; false when the share refused (a writer still open, the share down).</summary>
    private async Task<bool> TryDeleteAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await blobs.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (BlobStoreException ex)
        {
            ShareFailed("cancel", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// 404 for an upload that does not exist for the caller (absent, another user's, cancelled, its message or file's
    /// message deleted); 410 for an expired one; null otherwise.
    /// </summary>
    private UploadRefusal? Check(UploadRecord? upload, Guid userId)
    {
        if (upload is null || upload.UploaderId != userId || IsGone(upload))
        {
            return UploadRefusal.NotFound;
        }

        return ExpiresAt(upload) is { } expires && Now() >= expires ? UploadRefusal.Expired : null;
    }

    /// <summary>
    /// Cancelled; condemned (cancelled, or with its or its file's deleted message); its content gone before its file was in
    /// place (<c>stored_at</c> empty and the row harmful or marked content-deleted: the file system refused or lost the
    /// content, m4-files-av (d)); or a thumbnail whose file has neither an attachment row nor an open session (the file
    /// was cancelled, or expired and was fenced or removed by the sweeper: the thumbnail follows its file, docs/protocol.md
    /// "İptal edilmiş yükleme sonra 404 alır" and "temizlendikten sonra 404").
    /// </summary>
    private static bool IsGone(UploadRecord upload) =>
        upload.SessionState == UploadSessionState.Cancelled
        || upload.Attachment?.DeletedAt is not null
        || upload.Attachment is { StoredAt: null } and ({ ScanStatus: ScanStatus.Infected } or { ContentDeletedAt: not null })
        || upload.FileAttachment?.DeletedAt is not null
        || (upload.Kind == AttachmentKind.Thumbnail
            && upload.FileAttachment is null
            && upload.FileSession is not { State: UploadSessionState.Open });

    /// <summary>
    /// When the upload ends (T8): an open session 24 hours after its open; a completed file seven days after its
    /// completion unless a message binds it (then never). A thumbnail follows its file (it is never bound itself): a
    /// completed one ends with its file, an open one at the earlier of its own 24 hours and its file's end; with its file
    /// gone, it is gone (<see cref="IsGone"/>).
    /// </summary>
    private static DateTime? ExpiresAt(UploadRecord upload)
    {
        if (upload.Attachment is not { } attachment)
        {
            return upload.Kind == AttachmentKind.Thumbnail
                ? Earlier(upload.SessionExpiresAt, FileExpiresAt(upload))
                : upload.SessionExpiresAt;
        }

        return upload.Kind == AttachmentKind.File
            ? attachment.MessageId is null ? attachment.CreatedAt + FileContract.UnboundUploadLifetime : null
            : FileExpiresAt(upload);
    }

    /// <summary>A thumbnail's file's end: null while a message binds it (never).</summary>
    private static DateTime? FileExpiresAt(UploadRecord upload)
    {
        if (upload.FileAttachment is { } file)
        {
            return file.MessageId is null ? file.CreatedAt + FileContract.UnboundUploadLifetime : null;
        }

        // Without a file row only an open file session is left here (IsGone answers the rest first).
        return upload.FileSession is { State: UploadSessionState.Open } fileSession ? fileSession.ExpiresAt : DateTime.MinValue;
    }

    /// <summary>The earlier of two ends, null meaning never.</summary>
    private static DateTime? Earlier(DateTime? a, DateTime? b) =>
        a is { } x && b is { } y ? (x <= y ? x : y) : a ?? b;

    private static int PartLength(UploadRecord upload, int part) =>
        part < upload.PartCount ? upload.PartSize : (int)(upload.Size - ((long)(upload.PartCount - 1) * upload.PartSize));

    private static UploadView View(UploadRecord upload)
    {
        bool completed = upload.Attachment?.StoredAt is not null;
        IReadOnlyList<int> parts = upload.SessionState is null
            ? Enumerable.Range(1, upload.PartCount).ToArray()
            : upload.RecordedParts ?? [];
        DateTime? expires = ExpiresAt(upload);
        bool isFile = upload.Kind == AttachmentKind.File;
        return new UploadView(
            upload.Id,
            upload.Kind,
            upload.ConversationId,
            upload.MediaType,
            upload.Size,
            upload.PartSize,
            parts,
            expires is { } at ? new DateTimeOffset(at, TimeSpan.Zero) : null,
            isFile ? upload.FileName : null,
            isFile ? null : upload.ThumbnailOf,
            completed,
            Bound: isFile && upload.Attachment?.MessageId is not null,
            isFile && completed
                ? new AttachmentView(
                    upload.Id,
                    upload.FileName,
                    upload.MediaType,
                    upload.Size,
                    upload.Width,
                    upload.Height,
                    upload.Placeholder,
                    upload.Attachment!.ScanStatus,
                    upload.Attachment.HasPreview)
                : null);
    }

    private async Task<UploadOutcome> ViewAfterCompleteAsync(Guid userId, Guid id, CancellationToken cancellationToken)
    {
        UploadRecord? upload = await store.LoadAsync(id, part: null, withParts: true, cancellationToken).ConfigureAwait(false);
        return Check(upload, userId) is { } refusal ? UploadOutcome.Refused(refusal) : UploadOutcome.Accepted(View(upload!));
    }

    /// <summary>The answer when SQL already decides a part: recorded (same digest 204, else 409), gone (404), expired (410); null when it does not.</summary>
    private async Task<UploadRefusal?> AnswerFromSqlAsync(Guid userId, Guid id, int part, byte[] expected, CancellationToken cancellationToken)
    {
        UploadRecord? upload = await store.LoadAsync(id, part, withParts: false, cancellationToken).ConfigureAwait(false);
        if (upload is null || upload.UploaderId != userId || IsGone(upload))
        {
            return UploadRefusal.NotFound;
        }

        if (upload.RecordedPartSha256 is { } recorded)
        {
            return CryptographicOperations.FixedTimeEquals(recorded, expected) ? UploadRefusal.None : UploadRefusal.Conflict;
        }

        if (ExpiresAt(upload) is { } expires && Now() >= expires)
        {
            return UploadRefusal.Expired;
        }

        if (upload.Attachment is not null)
        {
            // Completed meanwhile (its part rows may be gone already): every part counts as received.
            return UploadRefusal.None;
        }

        return upload.SessionState == UploadSessionState.Open ? null : UploadRefusal.NotFound;
    }

    private enum ReceiveResult
    {
        Stored,
        WrongLength,
        DigestMismatch,
        ShareFailed,

        /// <summary>The bytes were right but the temporary object does not exist.</summary>
        ObjectMissing,

        /// <summary>The bytes were right but the file system refused the temporary object as infected.</summary>
        Infected,
    }

    /// <summary>
    /// Reads the body block by block, hashing every byte and writing at most <paramref name="length"/> bytes at
    /// <paramref name="offset"/>; flushes when the bytes are right. With the share down or failing midway the body is
    /// still read and hashed, so the protocol's order holds (a wrong length is 400 and a wrong digest 422 before 503).
    /// Every read of the body runs under the stall rule (<see cref="PartBodyWatch"/>); the writes and the hash do not.
    /// A stalled body leaves the bytes of its whole blocks written in the part's range of the temporary object, unrecorded:
    /// the next send of the part writes its whole range again (from its offset, the part's full length) before it records.
    /// </summary>
    private async Task<(ReceiveResult Result, int WindowsError)> ReceiveAsync(Guid id, AttachmentKind kind, long offset, int length, byte[] expected, Stream body, CancellationToken cancellationToken)
    {
        using var watch = new PartBodyWatch(time, FileContract.PartStallTimeout, cancellationToken);
        try
        {
            return await ReceiveCoreAsync(id, offset, length, expected, body, watch, cancellationToken).ConfigureAwait(false);
        }
        catch (UploadPartStalledException)
        {
            StalledParts.Add(1, new KeyValuePair<string, object?>("kind", kind == AttachmentKind.Thumbnail ? "thumbnail" : "file"));
            if (_stallLog.TryEnter(out long suppressed))
            {
                LogPartStalled(logger, (int)FileContract.PartStallTimeout.TotalSeconds, suppressed);
            }

            throw;
        }
    }

    /// <returns>What happened, and for <see cref="ReceiveResult.Infected"/> Windows' code (225 or 226) that event 4320 names.</returns>
    private async Task<(ReceiveResult Result, int WindowsError)> ReceiveCoreAsync(Guid id, long offset, int length, byte[] expected, Stream body, PartBodyWatch watch, CancellationToken cancellationToken)
    {
        IBlobWriter? writer = null;
        bool shareFailed = !share.IsAvailable;
        bool missing = false;
        bool infected = false;
        int windowsError = 0;
        byte[] block = ArrayPool<byte>.Shared.Rent(ReceiveBlockBytes);
        try
        {
            if (!shareFailed)
            {
                try
                {
                    writer = await blobs.OpenWriterAsync(BlobKeys.Temporary(id), cancellationToken).ConfigureAwait(false);
                }
                catch (BlobNotFoundException)
                {
                    // Not a share failure by itself; the caller asks SQL (the body is still read for the order).
                    shareFailed = true;
                    missing = true;
                }
                catch (BlobInfectedException ex)
                {
                    shareFailed = true;
                    infected = true;
                    windowsError = ex.WindowsError;
                }
                catch (BlobStoreException ex)
                {
                    shareFailed = true;
                    ShareFailed("part", ex.GetType().Name);
                }
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            while (true)
            {
                int filled = 0;
                int read;
                while (filled < ReceiveBlockBytes
                    && (read = await watch.ReadAsync(body, block.AsMemory(filled, ReceiveBlockBytes - filled)).ConfigureAwait(false)) > 0)
                {
                    filled += read;
                }

                if (filled == 0)
                {
                    break;
                }

                if (received + filled > length)
                {
                    // Longer than the part: nothing past its range is ever written.
                    return (ReceiveResult.WrongLength, 0);
                }

                hash.AppendData(block, 0, filled);
                if (writer is not null)
                {
                    try
                    {
                        await writer.WriteAsync(offset + received, block.AsMemory(0, filled), cancellationToken).ConfigureAwait(false);
                    }
                    catch (BlobStoreException ex)
                    {
                        shareFailed = true;
                        if (ex is BlobInfectedException refused)
                        {
                            infected = true;
                            windowsError = refused.WindowsError;
                        }

                        if (!infected)
                        {
                            ShareFailed("part", ex.GetType().Name);
                        }

                        await writer.DisposeAsync().ConfigureAwait(false);
                        writer = null;
                    }
                }

                received += filled;
                if (filled < ReceiveBlockBytes)
                {
                    // The body ended inside this block.
                    break;
                }
            }

            if (received != length)
            {
                return (ReceiveResult.WrongLength, 0);
            }

            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expected))
            {
                return (ReceiveResult.DigestMismatch, 0);
            }

            if (shareFailed || writer is null)
            {
                return (infected ? ReceiveResult.Infected : missing ? ReceiveResult.ObjectMissing : ReceiveResult.ShareFailed, windowsError);
            }

            try
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (BlobInfectedException ex)
            {
                return (ReceiveResult.Infected, ex.WindowsError);
            }
            catch (BlobStoreException ex)
            {
                ShareFailed("part", ex.GetType().Name);
                return (ReceiveResult.ShareFailed, 0);
            }

            return (ReceiveResult.Stored, 0);
        }
        finally
        {
            // Closed before the part is recorded, so a complete right after the record finds no writer open.
            if (writer is not null)
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }

            ArrayPool<byte>.Shared.Return(block);
        }
    }

    /// <summary>
    /// <c>Content-Digest: sha-256=:&lt;base64 of 32 bytes&gt;:</c> exactly (RFC 9530, docs/protocol.md "Yükleme (T8)"): one
    /// member, this algorithm, nothing else.
    /// </summary>
    internal static bool TryParseDigest(string? header, [NotNullWhen(true)] out byte[]? digest)
    {
        digest = null;
        const string Prefix = "sha-256=:";
        if (header is null || header.Length != Prefix.Length + 44 + 1 || !header.StartsWith(Prefix, StringComparison.Ordinal) || header[^1] != ':')
        {
            return false;
        }

        byte[] bytes = new byte[33];
        if (!Convert.TryFromBase64Chars(header.AsSpan(Prefix.Length, 44), bytes, out int written) || written != 32)
        {
            return false;
        }

        digest = bytes[..32];
        return true;
    }

    /// <summary>
    /// The check job after a complete, through the seam (<see cref="FileJobs.EnqueueCheckAsync"/>). The queue lets a SQL
    /// failure out as it is; here a transient one is "unavailable" (503), so the client repeats the complete and the
    /// repeat enqueues again (the dedupe key keeps one live job).
    /// </summary>
    private async Task EnqueueCheckAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await FileJobs.EnqueueCheckAsync(jobs, id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (UploadStore.IsDataFailure(ex, cancellationToken))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
    }

    /// <summary>The effective policy; a transient SQL failure of the reader (on a cache miss) is "unavailable" (503).</summary>
    private async ValueTask<EffectiveFilePolicy> ReadPolicyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await policy.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (UploadStore.IsDataFailure(ex, cancellationToken))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
    }

    private async Task DiscardOpenAsync(Guid id)
    {
        try
        {
            await store.DeleteOpenSessionAsync(id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (DataUnavailableException)
        {
            // The open session stays until its 24 hours end; it never got an id to a client.
        }
    }

    /// <summary>Now, to the millisecond SQL keeps (datetime2(3)), so a written time reads back the same.</summary>
    private DateTime Now()
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    /// <summary>One line per second at most for share failures of every upload request together.</summary>
    private void ShareFailed(string step, string failure)
    {
        if (_shareLog.TryEnter(out long suppressed))
        {
            LogShareFailure(logger, step, failure, suppressed);
        }
    }

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileUploadsFirst, Level = LogLevel.Warning, Message = "The file share failed during an upload {Step} ({Failure}); answered 503 or left the rest to the sweeper. {Suppressed} similar lines suppressed.")]
    private static partial void LogShareFailure(ILogger logger, string step, string failure, long suppressed);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileUploadsFirst + 1, Level = LogLevel.Error, Message = "A complete found neither the temporary nor the final object of a recorded upload ({Reason}); answered 503.")]
    private static partial void LogMoveFailure(ILogger logger, string reason);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.FileUploadsFirst + 2, Level = LogLevel.Information, Message = "A part request's body made no progress for {Seconds} s; the request was aborted and nothing of the part was recorded (the client resends it). {Suppressed} similar lines suppressed.")]
    private static partial void LogPartStalled(ILogger logger, int seconds, long suppressed);
}
