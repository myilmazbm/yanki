using System.Data;
using System.Text.Json;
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
using Yanki.Files.Scanning;
using Yanki.Files.Sweeping;
using Yanki.Files.Uploads;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// The rule every site that ends a file keeps (<see cref="FileCheckProcessor"/>'s remarks): a caller's cancellation stops
/// the work only before the final state is committed; after it, the audit line and the removal are written whatever the
/// caller does, and what a process that ended in that window left is finished by the sweeper.
/// </summary>
public sealed class FileEndingAfterCommitTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yanki-tests", "ending-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_caller_that_goes_away_once_the_harmful_state_is_committed_still_leaves_the_audit_line_and_the_removal()
    {
        // The complete site: the move was refused as infected and the request is cancelled in the moment after the verdict's
        // commit, while the writer still reads its result (the client closed the tab). Before the rule the audit line, the
        // event and the removal were lost for good.
        CancellationToken ct = CancellationToken.None;
        Directory.CreateDirectory(_root);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        Guid id = UuidV7.Shared.Next();
        await InsertAttachmentAsync(id, conversation, Now(), ScanStatus.Pending, scannedAt: null, ct);
        WriteBlob(BlobKeys.Temporary(id));

        using var request = new CancellationTokenSource();
        FileContentLoss loss = ContentLossKit.Create(
            fixture.Resolve<SqlConnectionSource>(),
            new ShareBlobStore(_root, new FileShareStatus()),
            writer: inner => new CancelAfterWrite(inner, request));

        CheckResult result = await loss.EndInfectedAsync(id, FileContentLoss.Sites.Complete, BlobInfectedException.ErrorVirusInfected, request.Token);

        Assert.True(request.IsCancellationRequested);
        Assert.Equal((CheckOutcome.Written, ScanStatus.Infected), (result.Outcome, result.State));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NOT NULL", ct, Id(id)));
        Assert.False(BlobExists(BlobKeys.Temporary(id)));
        using JsonDocument line = JsonDocument.Parse(await AuditDataAsync(id, ct) ?? "null");
        Assert.Equal(("file-system", "complete"), (line.RootElement.GetProperty("cause").GetString(), line.RootElement.GetProperty("site").GetString()));
    }

    [RequiresSqlServerFact]
    public async Task A_caller_that_goes_away_before_the_commit_leaves_a_pending_row_that_the_sweeper_ends_harmful()
    {
        // The same refusal, but the request is gone before the verdict is handed to its writer: nothing is committed and
        // nothing is finished by this caller. The row stays pending with its refused temporary object; the client's repeat of the
        // complete would end it, and without one the sweeper's unstored pass does, with its own audit line.
        CancellationToken ct = CancellationToken.None;
        Directory.CreateDirectory(_root);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        Guid id = UuidV7.Shared.Next();
        await InsertAttachmentAsync(id, conversation, Now().AddHours(-1), ScanStatus.Pending, scannedAt: null, ct);
        WriteBlob(BlobKeys.Temporary(id));
        var status = new FileShareStatus();
        var store = new FaultBlobStore(new ShareBlobStore(_root, status))
        {
            Fault = (op, key) => op == FaultBlobStore.Ops.Move && key == BlobKeys.Temporary(id) ? new BlobInfectedException("refused") : null,
        };

        using var request = new CancellationTokenSource();
        await request.CancelAsync();
        FileContentLoss loss = ContentLossKit.Create(fixture.Resolve<SqlConnectionSource>(), store, writer: _ => new NoWrite());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loss.EndInfectedAsync(id, FileContentLoss.Sites.Complete, BlobInfectedException.ErrorVirusInfected, request.Token));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 0 AND content_deleted_at IS NULL", ct, Id(id)));
        Assert.Null(await AuditDataAsync(id, ct));

        FileSweepPassReport report = await CreateSweeper(store, status).RunPassAsync(FileSweepPass.Unstored, ct);

        Assert.Equal(1, report.Count(FileSweepResult.Repaired));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NOT NULL", ct, Id(id)));
        using JsonDocument line = JsonDocument.Parse(await AuditDataAsync(id, ct) ?? "null");
        Assert.Equal(("file-system", "sweeper"), (line.RootElement.GetProperty("cause").GetString(), line.RootElement.GetProperty("site").GetString()));
    }

    [RequiresSqlServerFact]
    public async Task A_harmful_row_whose_process_ended_before_its_audit_line_gets_it_from_the_sweeper_and_a_young_one_waits()
    {
        // A node that ended between the harmful commit and the audit line (a kill, a crash, a drain that ran out) leaves a
        // harmful row with its content and no line. The sweeper's harmful pass writes the line before it removes the
        // content; a row decided moments ago may still be finished by its own request, so it waits for the next run.
        CancellationToken ct = CancellationToken.None;
        Directory.CreateDirectory(_root);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();
        Guid ended = UuidV7.Shared.Next();
        await InsertAttachmentAsync(ended, conversation, now.AddHours(-1), ScanStatus.Infected, scannedAt: now - FileSweeper.UnfinishedHarmfulMinimumAge - TimeSpan.FromMinutes(1), ct);
        WriteBlob(BlobKeys.Temporary(ended));
        Guid young = UuidV7.Shared.Next();
        await InsertAttachmentAsync(young, conversation, now, ScanStatus.Infected, scannedAt: now, ct);
        WriteBlob(BlobKeys.Final(young));
        var status = new FileShareStatus();
        FileSweeper sweeper = CreateSweeper(new ShareBlobStore(_root, status), status);

        FileSweepPassReport report = await sweeper.RunPassAsync(FileSweepPass.Harmful, ct);

        Assert.Equal((1, 1), (report.Count(FileSweepResult.Removed), report.Count(FileSweepResult.Waiting)));
        Assert.False(BlobExists(BlobKeys.Temporary(ended)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", ct, Id(ended)));
        using (JsonDocument line = JsonDocument.Parse(await AuditDataAsync(ended, ct) ?? "null"))
        {
            // The first run's finding was never stored: "not recorded".
            Assert.Equal(JsonValueKind.Null, line.RootElement.GetProperty("cause").ValueKind);
        }

        Assert.True(BlobExists(BlobKeys.Final(young)));
        Assert.Null(await AuditDataAsync(young, ct));

        // Its own finisher wrote the line meanwhile: the next run removes the content and writes no second line.
        await ExecuteAsync(
            "INSERT INTO audit_logs (id, at, action, target_type, target_id, data) VALUES (NEWID(), SYSUTCDATETIME(), N'file.harmful', N'attachment', @t, N'{}')",
            ct,
            new SqlParameter("@t", young.ToString("D")));
        FileSweepPassReport next = await sweeper.RunPassAsync(FileSweepPass.Harmful, ct);
        Assert.Equal(1, next.Count(FileSweepResult.Removed));
        Assert.False(BlobExists(BlobKeys.Final(young)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE target_id = @t", ct, new SqlParameter("@t", young.ToString("D"))));
    }

    [RequiresSqlServerFact]
    public async Task A_harmful_row_without_its_audit_line_that_was_condemned_or_cancelled_since_still_gets_it()
    {
        // The same ended process, then an ordinary follow-up: the sender deleted the message (the row is condemned), or the
        // client cancelled the upload after the part's 404 (the cancel deleted the objects). The condemned pass skips harmful
        // rows, so the harmful pass must still meet both and write the line; a cancelled row that has its line is marked at once.
        CancellationToken ct = CancellationToken.None;
        Directory.CreateDirectory(_root);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();
        DateTime old = now - FileSweeper.UnfinishedHarmfulMinimumAge - TimeSpan.FromMinutes(1);
        Guid condemned = UuidV7.Shared.Next();
        await InsertAttachmentAsync(condemned, conversation, now.AddHours(-1), ScanStatus.Infected, scannedAt: old, ct, deletedAt: now);
        WriteBlob(BlobKeys.Final(condemned));
        Guid cancelled = UuidV7.Shared.Next();
        await InsertAttachmentAsync(cancelled, conversation, now.AddHours(-1), ScanStatus.Infected, scannedAt: old, ct, deletedAt: now);
        Guid finished = UuidV7.Shared.Next();
        await InsertAttachmentAsync(finished, conversation, now.AddHours(-1), ScanStatus.Infected, scannedAt: old, ct, deletedAt: now);
        await ExecuteAsync(
            "INSERT INTO audit_logs (id, at, action, target_type, target_id, data) VALUES (NEWID(), SYSUTCDATETIME(), N'file.harmful', N'attachment', @t, N'{}')",
            ct,
            new SqlParameter("@t", finished.ToString("D")));

        // The cancel's last step, its objects already deleted.
        await new UploadStore(fixture.Resolve<SqlConnectionSource>()).FinishCancelAsync(conversation, [cancelled, finished], [], now, ct);
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NULL", ct, Id(cancelled)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", ct, Id(finished)));

        var status = new FileShareStatus();
        FileSweepPassReport report = await CreateSweeper(new ShareBlobStore(_root, status), status).RunPassAsync(FileSweepPass.Harmful, ct);

        Assert.Equal(2, report.Count(FileSweepResult.Removed));
        Assert.False(BlobExists(BlobKeys.Final(condemned)));
        foreach (Guid id in new[] { condemned, cancelled })
        {
            Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", ct, Id(id)));
            using JsonDocument line = JsonDocument.Parse(await AuditDataAsync(id, ct) ?? "null");
            Assert.Equal(JsonValueKind.Null, line.RootElement.GetProperty("cause").ValueKind);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_harmful_thumbnail_without_its_audit_line_whose_condemned_file_the_sweeper_removes_still_gets_it()
    {
        // The thumbnail's own verdict was harmful and its process ended before the line; within the harmful pass's wait
        // the uploader removed the file and the cancel could not finish (the share refused the delete, or its node ended),
        // so the condemned pass removes the file and its thumbnail's content. The thumbnail's row stays harmful; before,
        // it was marked content-gone there and the harmful pass never met it again: no line, ever.
        CancellationToken ct = CancellationToken.None;
        Directory.CreateDirectory(_root);
        Guid conversation = await fixture.CreateConversationAsync(ct);
        DateTime now = Now();
        Guid file = UuidV7.Shared.Next();
        await InsertAttachmentAsync(file, conversation, now.AddHours(-1), ScanStatus.Clean, scannedAt: now.AddHours(-1), ct, deletedAt: now);
        WriteBlob(BlobKeys.Final(file));
        Guid thumbnail = UuidV7.Shared.Next();
        await InsertAttachmentAsync(thumbnail, conversation, now.AddHours(-1), ScanStatus.Infected, scannedAt: now, ct, thumbnailOf: file);
        WriteBlob(BlobKeys.Final(thumbnail));
        var status = new FileShareStatus();
        FileSweeper sweeper = CreateSweeper(new ShareBlobStore(_root, status), status);

        // The harmful pass runs first and leaves the young thumbnail to its own finisher; the condemned pass removes the file.
        Assert.Equal(1, (await sweeper.RunPassAsync(FileSweepPass.Harmful, ct)).Count(FileSweepResult.Waiting));
        Assert.Equal(1, (await sweeper.RunPassAsync(FileSweepPass.Deleted, ct)).Count(FileSweepResult.Removed));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id", ct, Id(file)));
        Assert.False(BlobExists(BlobKeys.Final(thumbnail)));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NULL", ct, Id(thumbnail)));

        // Past the wait, the harmful pass writes the line ("not recorded") and only then marks the content gone.
        await ExecuteAsync(
            "UPDATE attachments SET scanned_at = @at WHERE id = @id",
            ct,
            Id(thumbnail),
            new SqlParameter("@at", SqlDbType.DateTime2) { Scale = 3, Value = now - FileSweeper.UnfinishedHarmfulMinimumAge - TimeSpan.FromMinutes(1) });
        Assert.Equal(1, (await sweeper.RunPassAsync(FileSweepPass.Harmful, ct)).Count(FileSweepResult.Removed));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id AND content_deleted_at IS NOT NULL", ct, Id(thumbnail)));
        using JsonDocument line = JsonDocument.Parse(await AuditDataAsync(thumbnail, ct) ?? "null");
        Assert.Equal(("thumbnail", JsonValueKind.Null), (line.RootElement.GetProperty("kind").GetString(), line.RootElement.GetProperty("cause").ValueKind));
    }

    private FileSweeper CreateSweeper(IBlobStore store, FileShareStatus status) =>
        new(
            store,
            status,
            new FileSweepStore(fixture.Resolve<SqlConnectionSource>()),
            Options.Create(new FilesOptions { ShareUnc = _root }),
            fixture.Clock,
            NullLogger<FileSweeper>.Instance,
            ContentLossKit.Create(fixture.Resolve<SqlConnectionSource>(), store));

    private DateTime Now()
    {
        DateTime now = fixture.Clock.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private void WriteBlob(string key)
    {
        string path = Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3, 4]);
    }

    private bool BlobExists(string key) => File.Exists(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));

    private Task InsertAttachmentAsync(Guid id, Guid conversation, DateTime createdAt, ScanStatus scan, DateTime? scannedAt, CancellationToken ct, DateTime? deletedAt = null, Guid? thumbnailOf = null) =>
        ExecuteAsync(
            """
            INSERT INTO attachments (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key,
                stored_at, file_name, media_type, size_bytes, scan_status, scanned_at, has_preview, created_at, deleted_at)
            VALUES (@id, CASE WHEN @of IS NULL THEN 0 ELSE 1 END, @of, @conversation, @conversation, NULL, NULL, @key,
                NULL, N'name', CASE WHEN @of IS NULL THEN 'application/pdf' ELSE 'image/jpeg' END,
                4, @scan, @scanned, 0, @created, @deleted);
            """,
            ct,
            Id(id),
            new SqlParameter("@of", SqlDbType.Binary, 16) { Value = thumbnailOf is { } of ? MessageIdStorage.ToBytes(of) : DBNull.Value },
            new SqlParameter("@conversation", SqlDbType.UniqueIdentifier) { Value = conversation },
            new SqlParameter("@key", SqlDbType.VarChar, 200) { Value = BlobKeys.Final(id) },
            new SqlParameter("@scan", SqlDbType.TinyInt) { Value = (byte)scan },
            new SqlParameter("@scanned", SqlDbType.DateTime2) { Scale = 3, Value = scannedAt is { } at ? at : DBNull.Value },
            new SqlParameter("@created", SqlDbType.DateTime2) { Scale = 3, Value = createdAt },
            new SqlParameter("@deleted", SqlDbType.DateTime2) { Scale = 3, Value = deletedAt is { } gone ? gone : DBNull.Value });

    private Task<string?> AuditDataAsync(Guid id, CancellationToken ct) =>
        fixture.ScalarAsync<string>(
            "SELECT data FROM audit_logs WHERE action = N'file.harmful' AND target_type = N'attachment' AND target_id = @t",
            ct,
            new SqlParameter("@t", id.ToString("D")));

    private async Task<T> ScalarAsync<T>(string sql, CancellationToken ct, params SqlParameter[] parameters) =>
        (await fixture.ScalarAsync<T>(sql, ct, parameters))!;

    private async Task ExecuteAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static SqlParameter Id(Guid id) => new("@id", SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) };

    /// <summary>
    /// The real writer; the caller's token is cancelled the moment its batch committed, before the writer reads its result
    /// row with the token it was given (as the real writer does after its COMMIT).
    /// </summary>
    private sealed class CancelAfterWrite(IAttachmentVerdictWriter inner, CancellationTokenSource caller) : IAttachmentVerdictWriter
    {
        public async Task<VerdictPublication?> WriteAsync(AttachmentVerdict verdict, CancellationToken cancellationToken)
        {
            VerdictPublication? publication = await inner.WriteAsync(verdict, CancellationToken.None);
            await caller.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return publication;
        }
    }

    /// <summary>A writer the test must never reach (the caller went away before the hand-over).</summary>
    private sealed class NoWrite : IAttachmentVerdictWriter
    {
        public Task<VerdictPublication?> WriteAsync(AttachmentVerdict verdict, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The verdict was handed to its writer after the caller went away.");
    }
}
