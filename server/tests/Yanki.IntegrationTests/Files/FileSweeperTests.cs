using System.Data;
using System.Buffers.Binary;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Sweeping;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// The file sweeper (m4-files-sweeper) over a local folder as the share and a throw-away database: each pass once, the
/// grace for a deleted message's content, a share that goes away in the middle of a pass, two sweepers at once, and the
/// writers that may change a row between a pass's read and its delete (a bind, a complete).
/// </summary>
public sealed class FileSweeperTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private static readonly byte[] Content = [1, 2, 3, 4];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "sweeper-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [RequiresSqlServerFact]
    public async Task Expired_sessions_go_with_their_temporary_object_and_parts_and_a_completed_one_waits_for_its_check()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        // An open file session past its 24 hours (and the clock margin), with a part and a completed thumbnail.
        Guid expired = UuidV7.Shared.Next();
        await InsertSessionAsync(expired, AttachmentKind.File, UploadSessionState.Open, conversation, now.AddHours(-26), ct);
        await InsertPartAsync(expired, ct);
        WriteBlob(BlobKeys.Temporary(expired));
        Guid thumbnail = UuidV7.Shared.Next();
        await InsertAttachmentAsync(thumbnail, conversation, now.AddHours(-25), storedAt: now, kind: AttachmentKind.Thumbnail, thumbnailOf: expired, ct: ct);
        WriteBlob(BlobKeys.Final(thumbnail));

        // An open session inside the margin, and a completed one whose check has not run yet.
        Guid young = UuidV7.Shared.Next();
        await InsertSessionAsync(young, AttachmentKind.File, UploadSessionState.Open, conversation, now.AddMinutes(-30), ct);
        WriteBlob(BlobKeys.Temporary(young));
        Guid completed = UuidV7.Shared.Next();
        await InsertSessionAsync(completed, AttachmentKind.File, UploadSessionState.Completed, conversation, now.AddHours(-26), ct);
        await InsertAttachmentAsync(completed, conversation, now.AddHours(-26), storedAt: now.AddHours(-26), scan: ScanStatus.Pending, ct: ct);
        WriteBlob(BlobKeys.Final(completed));

        FileSweepPassReport first = await CreateSweeper().RunPassAsync(FileSweepPass.Sessions, ct);

        Assert.Equal(FileSweepOutcome.Complete, first.Outcome);
        Assert.Equal(1, first.Count(FileSweepResult.Removed));
        Assert.Equal(1, first.Count(FileSweepResult.Waiting));
        Assert.False(BlobExists(BlobKeys.Temporary(expired)));
        Assert.False(BlobExists(BlobKeys.Final(thumbnail)));
        Assert.Equal(0, await CountAsync("upload_sessions", expired, ct));
        Assert.Equal(0, await CountAsync("upload_parts", expired, ct, column: "session_id"));
        Assert.Equal(0, await CountAsync("attachments", thumbnail, ct));
        Assert.True(BlobExists(BlobKeys.Temporary(young)));
        Assert.Equal(1, await CountAsync("upload_sessions", young, ct));
        Assert.Equal(1, await CountAsync("upload_sessions", completed, ct));

        // Once the check has written a result, the completed session (a row only) goes; its file is the attachment's.
        await ExecuteAsync("UPDATE attachments SET scan_status = 1 WHERE id = @id", ct, Id(completed));
        FileSweepPassReport second = await CreateSweeper().RunPassAsync(FileSweepPass.Sessions, ct);

        Assert.Equal(1, second.Count(FileSweepResult.Removed));
        Assert.Equal(0, await CountAsync("upload_sessions", completed, ct));
        Assert.True(BlobExists(BlobKeys.Final(completed)));
    }

    [RequiresSqlServerFact]
    public async Task A_cancelled_completed_upload_whose_share_delete_failed_loses_its_final_file_with_its_session()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);

        // A cancelled session past its expiry whose id no row has, with a file still at its final key: today's cancel
        // condemns the row and removes content first, so this state needs a row removed by hand or by an older build;
        // the sessions pass still removes the file, since nothing can reference it.
        Guid cancelled = UuidV7.Shared.Next();
        await InsertSessionAsync(cancelled, AttachmentKind.File, UploadSessionState.Cancelled, conversation, Now().AddHours(-26), ct);
        WriteBlob(BlobKeys.Final(cancelled));

        FileSweepPassReport report = await CreateSweeper().RunPassAsync(FileSweepPass.Sessions, ct);

        Assert.Equal(1, report.Count(FileSweepResult.Removed));
        Assert.False(BlobExists(BlobKeys.Final(cancelled)));
        Assert.Equal(0, await CountAsync("upload_sessions", cancelled, ct));
    }

    [RequiresSqlServerFact]
    public async Task An_unbound_upload_past_seven_days_goes_with_its_thumbnail_and_a_younger_or_bound_one_stays()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        Guid old = UuidV7.Shared.Next();
        await InsertAttachmentAsync(old, conversation, now.AddDays(-7).AddHours(-2), storedAt: now, ct: ct);
        WriteBlob(BlobKeys.Final(old));
        Guid oldThumbnail = UuidV7.Shared.Next();
        await InsertAttachmentAsync(oldThumbnail, conversation, now.AddDays(-7).AddHours(-2), storedAt: now, kind: AttachmentKind.Thumbnail, thumbnailOf: old, ct: ct);
        WriteBlob(BlobKeys.Final(oldThumbnail));

        Guid younger = UuidV7.Shared.Next();
        await InsertAttachmentAsync(younger, conversation, now.AddDays(-6), storedAt: now, ct: ct);
        WriteBlob(BlobKeys.Final(younger));
        Guid bound = UuidV7.Shared.Next();
        await InsertAttachmentAsync(bound, conversation, now.AddDays(-30), storedAt: now, messageId: UuidV7.Shared.Next(), ct: ct);
        WriteBlob(BlobKeys.Final(bound));

        FileSweepPassReport report = await CreateSweeper().RunPassAsync(FileSweepPass.Unbound, ct);

        Assert.Equal(1, report.Count(FileSweepResult.Removed));
        Assert.False(BlobExists(BlobKeys.Final(old)));
        Assert.False(BlobExists(BlobKeys.Final(oldThumbnail)));
        Assert.Equal(0, await CountAsync("attachments", old, ct));
        Assert.Equal(0, await CountAsync("attachments", oldThumbnail, ct));
        Assert.True(BlobExists(BlobKeys.Final(younger)));
        Assert.True(BlobExists(BlobKeys.Final(bound)));
        Assert.Equal(1, await CountAsync("attachments", bound, ct));
    }

    [RequiresSqlServerFact]
    public async Task A_deleted_messages_content_stays_for_the_grace_and_goes_after_it_and_an_unbound_condemned_row_goes_at_once()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        Guid file = UuidV7.Shared.Next();
        await InsertAttachmentAsync(file, conversation, now.AddDays(-1), storedAt: now, messageId: UuidV7.Shared.Next(), deletedAt: now, ct: ct);
        WriteBlob(BlobKeys.Final(file));

        // m4-files-integration B1: the grace is for rows a message bound (a restored backup brings the message back); a
        // cancelled upload whose cancel could not finish (condemned, no message) goes at the next pass.
        Guid cancelled = UuidV7.Shared.Next();
        await InsertAttachmentAsync(cancelled, conversation, now.AddHours(-1), storedAt: now, deletedAt: now, ct: ct);
        WriteBlob(BlobKeys.Final(cancelled));
        FileSweepPassReport first = await CreateSweeper(graceDays: 7).RunPassAsync(FileSweepPass.Deleted, ct);
        Assert.Equal(1, first.Count(FileSweepResult.Removed));
        Assert.False(BlobExists(BlobKeys.Final(cancelled)));
        Assert.Equal(0, await CountAsync("attachments", cancelled, ct));
        Assert.True(BlobExists(BlobKeys.Final(file)));

        fixture.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        FileSweepPassReport before = await CreateSweeper(graceDays: 7).RunPassAsync(FileSweepPass.Deleted, ct);
        Assert.Equal(0, before.Count(FileSweepResult.Removed));
        Assert.True(BlobExists(BlobKeys.Final(file)));
        Assert.Equal(1, await CountAsync("attachments", file, ct));

        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        FileSweepPassReport after = await CreateSweeper(graceDays: 7).RunPassAsync(FileSweepPass.Deleted, ct);
        Assert.Equal(1, after.Count(FileSweepResult.Removed));
        Assert.False(BlobExists(BlobKeys.Final(file)));
        Assert.Equal(0, await CountAsync("attachments", file, ct));
    }

    [RequiresSqlServerFact]
    public async Task A_harmful_files_content_goes_and_its_row_stays()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        // Harmful and bound to a deleted message: the content goes at once, the row stays (K7), with no grace.
        Guid harmful = UuidV7.Shared.Next();
        await InsertAttachmentAsync(harmful, conversation, now, storedAt: now, messageId: UuidV7.Shared.Next(), scan: ScanStatus.Infected, deletedAt: now, ct: ct);
        WriteBlob(BlobKeys.Final(harmful));

        // A harmful file whose own content the verdict removed but whose thumbnail's delete failed: the thumbnail goes too.
        Guid removed = UuidV7.Shared.Next();
        await InsertAttachmentAsync(removed, conversation, now, storedAt: now, messageId: UuidV7.Shared.Next(), scan: ScanStatus.Infected, ct: ct);
        await ExecuteAsync("UPDATE attachments SET content_deleted_at = @now WHERE id = @id", ct, Id(removed), Time("@now", now));
        Guid thumbnail = UuidV7.Shared.Next();
        await InsertAttachmentAsync(thumbnail, conversation, now, storedAt: now, kind: AttachmentKind.Thumbnail, thumbnailOf: removed, ct: ct);
        WriteBlob(BlobKeys.Final(thumbnail));

        IReadOnlyList<FileSweepPassReport> run = await CreateSweeper(graceDays: 0).SweepOnceAsync(includeFinalListing: false, ct);

        Assert.All(run, static report => Assert.Equal(FileSweepOutcome.Complete, report.Outcome));
        Assert.False(BlobExists(BlobKeys.Final(harmful)));
        Assert.Equal(1, await CountAsync("attachments", harmful, ct));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", ct, Id(harmful)));
        Assert.False(BlobExists(BlobKeys.Final(thumbnail)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", ct, Id(thumbnail)));
    }

    [RequiresSqlServerFact]
    public async Task The_harmful_passs_two_reads_share_its_bound_and_the_thumbnails_get_their_turn_when_the_files_drain()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        // Four harmful files with content, and the thumbnail of a harmful file whose own content is already gone.
        Guid[] files = new Guid[4];
        for (int i = 0; i < files.Length; i++)
        {
            files[i] = UuidV7.Shared.Next();
            await InsertAttachmentAsync(files[i], conversation, now, storedAt: now, messageId: UuidV7.Shared.Next(), scan: ScanStatus.Infected, ct: ct);
            WriteBlob(BlobKeys.Final(files[i]));
        }

        Guid removed = UuidV7.Shared.Next();
        await InsertAttachmentAsync(removed, conversation, now, storedAt: now, messageId: UuidV7.Shared.Next(), scan: ScanStatus.Infected, ct: ct);
        await ExecuteAsync("UPDATE attachments SET content_deleted_at = @now WHERE id = @id", ct, Id(removed), Time("@now", now));
        Guid thumbnail = UuidV7.Shared.Next();
        await InsertAttachmentAsync(thumbnail, conversation, now, storedAt: now, kind: AttachmentKind.Thumbnail, thumbnailOf: removed, ct: ct);
        WriteBlob(BlobKeys.Final(thumbnail));

        FileSweeper sweeper = CreateSweeper(passBound: 3);

        // The files read reaches the bound: the pass looked at three objects, the thumbnails wait.
        FileSweepPassReport first = await sweeper.RunPassAsync(FileSweepPass.Harmful, ct);
        Assert.Equal(FileSweepOutcome.Partial, first.Outcome);
        Assert.Equal(3, first.Counts.Values.Sum());
        Assert.Equal(3, first.Count(FileSweepResult.Removed));
        Assert.Equal(3, files.Count(id => !BlobExists(BlobKeys.Final(id))));
        Assert.True(BlobExists(BlobKeys.Final(thumbnail)));

        // The next run: the last file, then the thumbnails read gets what the files read left.
        FileSweepPassReport second = await sweeper.RunPassAsync(FileSweepPass.Harmful, ct);
        Assert.Equal(FileSweepOutcome.Complete, second.Outcome);
        Assert.Equal(2, second.Count(FileSweepResult.Removed));
        Assert.All(files, id => Assert.False(BlobExists(BlobKeys.Final(id))));
        Assert.False(BlobExists(BlobKeys.Final(thumbnail)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", ct, Id(thumbnail)));
    }

    [RequiresSqlServerFact]
    public async Task An_interrupted_move_is_finished_or_recorded_and_a_lost_one_is_left()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime old = Now().AddHours(-1);

        // The move happened but stored_at was never written; the move never happened; the content is gone.
        Guid moved = UuidV7.Shared.Next();
        await InsertAttachmentAsync(moved, conversation, old, storedAt: null, ct: ct);
        WriteBlob(BlobKeys.Final(moved));
        Guid notMoved = UuidV7.Shared.Next();
        await InsertAttachmentAsync(notMoved, conversation, old, storedAt: null, ct: ct);
        WriteBlob(BlobKeys.Temporary(notMoved));
        Guid lost = UuidV7.Shared.Next();
        await InsertAttachmentAsync(lost, conversation, old, storedAt: null, ct: ct);

        FileSweepPassReport report = await CreateSweeper().RunPassAsync(FileSweepPass.Unstored, ct);

        Assert.Equal(2, report.Count(FileSweepResult.Repaired));
        Assert.Equal(1, report.Count(FileSweepResult.Missing));
        Assert.True(BlobExists(BlobKeys.Final(notMoved)));
        Assert.False(BlobExists(BlobKeys.Temporary(notMoved)));
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id IN (@a, @b) AND stored_at IS NOT NULL", ct, Id(moved, "@a"), Id(notMoved, "@b")));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND stored_at IS NULL", ct, Id(lost)));
    }

    [RequiresSqlServerFact]
    public async Task An_unstored_file_the_share_refuses_ends_harmful_and_one_whose_content_is_gone_ends_at_once_and_is_not_reported_again()
    {
        // m4-files-av (d): the interrupted move the sweeper finishes meets the file system's refusal; another row's
        // content is simply gone from the share that answers (the server's protection took the temporary object).
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime old = Now().AddHours(-1);
        Guid refused = UuidV7.Shared.Next();
        await InsertAttachmentAsync(refused, conversation, old, storedAt: null, scan: ScanStatus.Pending, ct: ct);
        WriteBlob(BlobKeys.Temporary(refused));
        Guid gone = UuidV7.Shared.Next();
        await InsertAttachmentAsync(gone, conversation, old, storedAt: null, scan: ScanStatus.Pending, ct: ct);
        Guid timedOut = UuidV7.Shared.Next();
        await InsertAttachmentAsync(timedOut, conversation, old, storedAt: null, scan: ScanStatus.Failed, ct: ct);
        var status = new FileShareStatus();
        var store = new FaultBlobStore(new ShareBlobStore(_root, status))
        {
            Fault = (op, key) => op == FaultBlobStore.Ops.Move && key == BlobKeys.Temporary(refused) ? new BlobInfectedException("refused") : null,
        };
        FileSweeper sweeper = CreateSweeper(store: store, status: status, loss: true);

        FileSweepPassReport report = await sweeper.RunPassAsync(FileSweepPass.Unstored, ct);

        Assert.Equal(FileSweepOutcome.Complete, report.Outcome);
        Assert.Equal((3, 0), (report.Count(FileSweepResult.Repaired), report.Count(FileSweepResult.Missing)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NOT NULL", ct, Id(refused)));
        Assert.False(BlobExists(BlobKeys.Temporary(refused)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 3 AND scan_detail = 6 AND content_deleted_at IS NOT NULL", ct, Id(gone)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 3 AND content_deleted_at IS NOT NULL", ct, Id(timedOut)));

        // The next run reads none of them: no event 4073 every ten minutes.
        FileSweepPassReport next = await sweeper.RunPassAsync(FileSweepPass.Unstored, ct);
        Assert.Empty(next.Counts);
    }

    [RequiresSqlServerFact]
    public async Task Listed_files_only_the_old_unnamed_temporary_goes_and_an_unnamed_final_file_is_reported_not_deleted()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);

        // Ids made at this test clock's time (the class shares a clock that other tests move on).
        Guid orphanTemporary = IdAt(Now());
        WriteBlob(BlobKeys.Temporary(orphanTemporary));
        Guid namedTemporary = IdAt(Now());
        await InsertAttachmentAsync(namedTemporary, conversation, Now(), storedAt: null, ct: ct);
        WriteBlob(BlobKeys.Temporary(namedTemporary));
        Guid orphanFinal = IdAt(Now());
        WriteBlob(BlobKeys.Final(orphanFinal));

        // Young: no session could have lived that long yet, so nothing of tmp/ may go.
        FileSweepPassReport young = await CreateSweeper().RunPassAsync(FileSweepPass.Temporary, ct);
        Assert.Equal(0, young.Count(FileSweepResult.Removed));
        Assert.True(BlobExists(BlobKeys.Temporary(orphanTemporary)));

        fixture.Clock.Advance(FileContract.UploadSessionLifetime + FileSweeper.ClockMargin + TimeSpan.FromMinutes(5));
        FileSweepPassReport temporary = await CreateSweeper().RunPassAsync(FileSweepPass.Temporary, ct);
        FileSweepPassReport listing = await CreateSweeper().RunPassAsync(FileSweepPass.FinalListing, ct);

        Assert.Equal(1, temporary.Count(FileSweepResult.Removed));
        Assert.False(BlobExists(BlobKeys.Temporary(orphanTemporary)));
        Assert.True(BlobExists(BlobKeys.Temporary(namedTemporary)));
        Assert.Equal(1, listing.Count(FileSweepResult.Orphan));
        Assert.True(BlobExists(BlobKeys.Final(orphanFinal)));
    }

    [RequiresSqlServerFact]
    public async Task A_share_that_goes_away_stops_the_pass_and_is_never_read_as_empty()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        Guid[] files = [UuidV7.Shared.Next(), UuidV7.Shared.Next()];
        foreach (Guid file in files)
        {
            await InsertAttachmentAsync(file, conversation, now, storedAt: now, messageId: UuidV7.Shared.Next(), deletedAt: now, ct: ct);
            WriteBlob(BlobKeys.Final(file));
        }

        // The share fails at the third call: the first row's temporary and final deletes pass, the second row's fail.
        var status = new FileShareStatus();
        var failing = new FailingStore(new ShareBlobStore(_root, status), failAtCall: 3);
        FileSweepPassReport report = await CreateSweeper(graceDays: 0, store: failing, status: status).RunPassAsync(FileSweepPass.Deleted, ct);

        Assert.Equal(FileSweepOutcome.ShareUnavailable, report.Outcome);
        Assert.Equal(1, report.Count(FileSweepResult.Removed));
        Assert.Equal(0, await CountAsync("attachments", files[0], ct));
        Assert.Equal(1, await CountAsync("attachments", files[1], ct));
        Assert.True(BlobExists(BlobKeys.Final(files[1])));

        // A root that is gone is an outage for every call, listing included: no row goes, nothing is called empty.
        Guid orphanTemporary = UuidV7.Shared.Next();
        WriteBlob(BlobKeys.Temporary(orphanTemporary));
        Directory.Move(_root, _root + "-away");
        try
        {
            FileSweeper sweeper = CreateSweeper(graceDays: 0);
            FileSweepPassReport deleted = await sweeper.RunPassAsync(FileSweepPass.Deleted, ct);
            fixture.Clock.Advance(TimeSpan.FromDays(2));
            FileSweepPassReport temporary = await sweeper.RunPassAsync(FileSweepPass.Temporary, ct);

            Assert.Equal(FileSweepOutcome.ShareUnavailable, deleted.Outcome);
            Assert.Equal(FileSweepOutcome.ShareUnavailable, temporary.Outcome);
            Assert.Equal(1, await CountAsync("attachments", files[1], ct));
        }
        finally
        {
            Directory.Move(_root + "-away", _root);
        }

        Assert.True(BlobExists(BlobKeys.Final(files[1])));
        Assert.True(BlobExists(BlobKeys.Temporary(orphanTemporary)));
    }

    [RequiresSqlServerFact]
    public async Task Two_sweepers_at_once_remove_everything_once_without_errors()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        var files = new List<Guid>();
        var sessions = new List<Guid>();
        for (int i = 0; i < 30; i++)
        {
            Guid file = UuidV7.Shared.Next();
            await InsertAttachmentAsync(file, conversation, now, storedAt: now, messageId: UuidV7.Shared.Next(), deletedAt: now, ct: ct);
            WriteBlob(BlobKeys.Final(file));
            files.Add(file);

            Guid session = UuidV7.Shared.Next();
            await InsertSessionAsync(session, AttachmentKind.File, UploadSessionState.Open, conversation, now.AddHours(-26), ct);
            WriteBlob(BlobKeys.Temporary(session));
            sessions.Add(session);
        }

        IReadOnlyList<FileSweepPassReport>[] runs = await Task.WhenAll(
            Task.Run(() => CreateSweeper(graceDays: 0).SweepOnceAsync(includeFinalListing: false, ct)),
            Task.Run(() => CreateSweeper(graceDays: 0).SweepOnceAsync(includeFinalListing: false, ct)));

        Assert.All(runs.SelectMany(static run => run), static report => Assert.Equal(FileSweepOutcome.Complete, report.Outcome));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments", ct));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM upload_sessions", ct));
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));

        // Each object was removed by exactly one of them; the other saw it changed or already gone.
        long removed = runs.SelectMany(static run => run).Sum(static report => report.Count(FileSweepResult.Removed));
        Assert.InRange(removed, files.Count + sessions.Count, (files.Count + sessions.Count) * 2);
    }

    [RequiresSqlServerFact]
    public async Task A_file_bound_between_the_read_and_the_delete_is_not_deleted()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        Guid file = UuidV7.Shared.Next();
        await InsertAttachmentAsync(file, conversation, now.AddDays(-8), storedAt: now, ct: ct);
        WriteBlob(BlobKeys.Final(file));

        var sql = new FileSweepStore(fixture.Resolve<SqlConnectionSource>());
        DateTime cutoff = now - FileContract.UnboundUploadLifetime - FileSweeper.ClockMargin;
        IReadOnlyList<SweepAttachment> read = await sql.ReadUnboundAsync(cutoff, SweepCursor.Start, 10, ct);
        Assert.Single(read);

        // A send binds it (under the conversation lock, as the message path does) before the sweeper acts on its read.
        await ExecuteAsync("UPDATE attachments SET message_id = @message, position = 0 WHERE id = @id", ct, Id(file), Id(UuidV7.Shared.Next(), "@message"));
        FileSweepResult result = await CreateSweeper().RemoveUnboundAsync(read[0], cutoff, now, ct);

        Assert.Equal(FileSweepResult.Changed, result);
        Assert.True(BlobExists(BlobKeys.Final(file)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND deleted_at IS NULL", ct, Id(file)));
    }

    [RequiresSqlServerFact]
    public async Task A_session_completed_between_the_read_and_the_delete_keeps_its_temporary_object()
    {
        CancellationToken ct = CancellationToken.None;
        await ResetAsync(ct);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();

        Guid session = UuidV7.Shared.Next();
        await InsertSessionAsync(session, AttachmentKind.File, UploadSessionState.Open, conversation, now.AddHours(-26), ct);
        WriteBlob(BlobKeys.Temporary(session));

        var sql = new FileSweepStore(fixture.Resolve<SqlConnectionSource>());
        DateTime cutoff = now - FileSweeper.ClockMargin;
        IReadOnlyList<ExpiredUploadSession> read = await sql.ReadExpiredSessionsAsync(cutoff, SweepCursor.Start, 10, ct);
        Assert.Single(read);

        // A complete (on a node whose clock lags) commits the attachment row before the sweeper acts: the row names the
        // temporary object as the content still to be moved.
        await ExecuteAsync("UPDATE upload_sessions SET state = 1 WHERE id = @id", ct, Id(session));
        await InsertAttachmentAsync(session, conversation, now, storedAt: null, ct: ct);
        FileSweepResult result = await CreateSweeper().RemoveSessionAsync(read[0], cutoff, now, ct);

        Assert.Equal(FileSweepResult.Changed, result);
        Assert.True(BlobExists(BlobKeys.Temporary(session)));
        Assert.Equal(1, await CountAsync("upload_sessions", session, ct));
    }

    [Fact]
    public void The_grace_is_validated()
    {
        var validator = new ValidateFilesOptions();
        Assert.True(validator.Validate(null, new FilesOptions { DeletedContentGraceDays = 0 }).Succeeded);
        Assert.True(validator.Validate(null, new FilesOptions { DeletedContentGraceDays = -1 }).Failed);
    }

    private FileSweeper CreateSweeper(
        int graceDays = 7, IBlobStore? store = null, FileShareStatus? status = null, bool loss = false, int passBound = FileSweeper.MaxItemsPerPass)
    {
        status ??= new FileShareStatus();
        store ??= new ShareBlobStore(_root, status);
        return new FileSweeper(
            store,
            status,
            new FileSweepStore(fixture.Resolve<SqlConnectionSource>()),
            Options.Create(new FilesOptions { ShareUnc = _root, DeletedContentGraceDays = graceDays }),
            fixture.Clock,
            NullLogger<FileSweeper>.Instance,
            loss ? ContentLossKit.Create(fixture.Resolve<SqlConnectionSource>(), store) : null)
        {
            PassBound = passBound,
        };
    }

    private DateTime Now()
    {
        DateTime now = fixture.Clock.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private async Task ResetAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_root);
        await ExecuteAsync("DELETE FROM upload_sessions; DELETE FROM attachments;", ct);
    }

    private void WriteBlob(string key)
    {
        string path = Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Content);
    }

    private bool BlobExists(string key) => File.Exists(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));

    private Task InsertSessionAsync(Guid id, AttachmentKind kind, UploadSessionState state, Guid conversation, DateTime createdAt, CancellationToken ct) =>
        ExecuteAsync(
            """
            INSERT INTO upload_sessions (id, kind, thumbnail_of, conversation_id, uploader_id, state, file_name, media_type,
                size_bytes, part_size, part_count, created_at, expires_at)
            VALUES (@id, @kind, NULL, @conversation, @conversation, @state, N'name', 'application/pdf', 4, 8388608, 1,
                @created, DATEADD(hour, 24, @created));
            """,
            ct,
            Id(id),
            new SqlParameter("@kind", SqlDbType.TinyInt) { Value = (byte)kind },
            new SqlParameter("@state", SqlDbType.TinyInt) { Value = (byte)state },
            new SqlParameter("@conversation", SqlDbType.UniqueIdentifier) { Value = conversation },
            Time("@created", createdAt));

    private Task InsertPartAsync(Guid session, CancellationToken ct) =>
        ExecuteAsync(
            "INSERT INTO upload_parts (session_id, part_number, size_bytes, sha256, received_at) VALUES (@id, 1, 4, 0x" + new string('0', 64) + ", SYSUTCDATETIME());",
            ct,
            Id(session));

    private Task InsertAttachmentAsync(
        Guid id,
        Guid conversation,
        DateTime createdAt,
        DateTime? storedAt,
        AttachmentKind kind = AttachmentKind.File,
        Guid? thumbnailOf = null,
        Guid? messageId = null,
        ScanStatus scan = ScanStatus.Clean,
        DateTime? deletedAt = null,
        CancellationToken ct = default) =>
        ExecuteAsync(
            """
            INSERT INTO attachments (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key,
                stored_at, file_name, media_type, size_bytes, scan_status, has_preview, created_at, deleted_at)
            VALUES (@id, @kind, @thumbnailOf, @conversation, @conversation, @message, @position, @key,
                @stored, N'name', 'application/pdf', 4, @scan, 0, @created, @deleted);
            """,
            ct,
            Id(id),
            new SqlParameter("@kind", SqlDbType.TinyInt) { Value = (byte)kind },
            Id(thumbnailOf, "@thumbnailOf"),
            new SqlParameter("@conversation", SqlDbType.UniqueIdentifier) { Value = conversation },
            Id(messageId, "@message"),
            new SqlParameter("@position", SqlDbType.TinyInt) { Value = messageId is null ? DBNull.Value : (byte)0 },
            new SqlParameter("@key", SqlDbType.VarChar, 200) { Value = BlobKeys.Final(id) },
            Time("@stored", storedAt),
            new SqlParameter("@scan", SqlDbType.TinyInt) { Value = (byte)scan },
            Time("@created", createdAt),
            Time("@deleted", deletedAt));

    private Task<int> CountAsync(string table, Guid id, CancellationToken ct, string column = "id") =>
        ScalarAsync<int>($"SELECT COUNT(*) FROM {table} WHERE {column} = @id", ct, Id(id));

    private async Task<T> ScalarAsync<T>(string sql, CancellationToken ct, params SqlParameter[] parameters) =>
        (await fixture.ScalarAsync<T>(sql, ct, parameters))!;

    private async Task ExecuteAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>A UUIDv7 whose time is <paramref name="time"/> (test data only; the product's ids come from <see cref="UuidV7"/>).</summary>
    private static Guid IdAt(DateTime time)
    {
        Span<byte> bytes = stackalloc byte[16];
        Guid.NewGuid().TryWriteBytes(bytes, bigEndian: true, out _);
        long ms = new DateTimeOffset(time).ToUnixTimeMilliseconds();
        bytes[0] = (byte)(ms >> 40);
        bytes[1] = (byte)(ms >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[2..], (uint)ms);
        bytes[6] = (byte)(0x70 | (bytes[6] & 0x0F));
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    private static SqlParameter Id(Guid? id, string name = "@id") =>
        new(name, SqlDbType.Binary, 16) { Value = id is { } value ? MessageIdStorage.ToBytes(value) : DBNull.Value };

    private static SqlParameter Time(string name, DateTime? value) =>
        new(name, SqlDbType.DateTime2) { Scale = 3, Value = value is { } time ? time : DBNull.Value };

    /// <summary>The share store whose <paramref name="failAtCall"/>-th delete (and every later call) finds the share gone.</summary>
    private sealed class FailingStore(IBlobStore inner, int failAtCall) : IBlobStore
    {
        private int _deletes;

        public bool IsConfigured => inner.IsConfigured;

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _deletes) >= failAtCall
                ? throw new BlobStoreUnavailableException("The test share went away.")
                : inner.DeleteAsync(key, cancellationToken);

        public Task CreateTemporaryAsync(string key, CancellationToken cancellationToken) => inner.CreateTemporaryAsync(key, cancellationToken);

        public Task<IBlobWriter> OpenWriterAsync(string key, CancellationToken cancellationToken) => inner.OpenWriterAsync(key, cancellationToken);

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);

        public Task<BlobInfo?> GetInfoAsync(string key, CancellationToken cancellationToken) => inner.GetInfoAsync(key, cancellationToken);

        public Task<BlobMoveResult> MoveAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken) =>
            inner.MoveAsync(sourceKey, destinationKey, cancellationToken);

        public IAsyncEnumerable<BlobInfo> ListAsync(string prefix, CancellationToken cancellationToken) =>
            inner.ListAsync(prefix, cancellationToken);
    }
}
