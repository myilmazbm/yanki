using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Sweeping;
using Yanki.Files.Uploads;
using Yanki.IntegrationTests.Data;
using Yanki.Server.AdminFiles;
using static Yanki.IntegrationTests.Files.Uploads.UploadClient;

namespace Yanki.IntegrationTests.Files.Uploads;

/// <summary>
/// The upload routes (docs/protocol.md "Yükleme (T8)") on a real node, real SQL and a local folder as the share: the
/// cases where a regression would hide (a part twice and out of order, a wrong digest, complete twice, complete with a
/// part missing, complete finding the file in place, another user's upload, the unbound limit, expiry, the share gone).
/// </summary>
public sealed class UploadEndpointTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const int P = FileContract.PartBytes;

    [RequiresSqlServerFact]
    public async Task Parts_arrive_in_any_order_and_twice_and_complete_is_repeatable_and_never_reads_the_file()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2);
        HttpClient alice = setup.Clients[0];
        HttpClient bob = setup.Clients[1];
        byte[] file = Content((2 * P) + 1_048_576, seed: 1);
        Guid id = await OpenFileAsync(alice, setup.Conversation, file.Length);

        // Out of order, then the same part again: the repeat is answered from SQL (another digest is a conflict and
        // writes nothing: the stored file's hash below proves it).
        Assert.Equal(204, (await PutPartAsync(alice, id, 3, Part(file, 3))).Status);
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, Part(file, 1))).Status);
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, Part(file, 1))).Status);
        byte[] other = Content(P, seed: 2);
        Answer conflict = await PutPartAsync(alice, id, 1, other);
        Assert.Equal((409, "conflict"), (conflict.Status, conflict.Code));

        // The part's own 400s: number out of range, digest not in the exact form, a body of another length.
        Assert.Equal(400, (await PutPartAsync(alice, id, 0, Part(file, 1))).Status);
        Assert.Equal(400, (await PutPartAsync(alice, id, 4, Part(file, 3))).Status);
        Assert.Equal(400, (await PutPartAsync(alice, id, 2, Part(file, 2), digest: "sha-256=" + Convert.ToBase64String(SHA256.HashData(Part(file, 2).Span)))).Status);
        Assert.Equal(400, (await PutPartAsync(alice, id, 2, Part(file, 2)[..1000])).Status);

        // Complete before every part is recorded; the state says what is missing.
        Assert.Equal((409, "parts_missing"), Pair(await CompleteAsync(alice, id)));
        Assert.Equal(new[] { 1, 3 }, ReceivedParts(await GetAsync(alice, id)));

        // A wrong digest records nothing; the next correct send of that part succeeds.
        Answer mismatch = await PutPartAsync(alice, id, 2, Part(file, 2), Digest(other));
        Assert.Equal((422, "part_digest_mismatch"), (mismatch.Status, mismatch.Code));
        Assert.Equal(new[] { 1, 3 }, ReceivedParts(await GetAsync(alice, id)));
        Assert.Equal(204, (await PutPartAsync(alice, id, 2, Part(file, 2))).Status);

        // Another user, even a member of the conversation, sees nothing of it.
        Assert.Equal(404, (await GetAsync(bob, id)).Status);
        Assert.Equal(404, (await PutPartAsync(bob, id, 1, Part(file, 1))).Status);
        Assert.Equal(404, (await CompleteAsync(bob, id)).Status);
        Assert.Equal(404, (await CancelAsync(bob, id)).Status);

        Answer completed = await CompleteAsync(alice, id);
        Assert.Equal(200, completed.Status);
        Assert.True(completed.Upload.GetProperty("completed").GetBoolean());
        Assert.Equal(new[] { 1, 2, 3 }, ReceivedParts(completed));
        Assert.Equal(id, completed.Upload.GetProperty("attachment").GetProperty("id").GetGuid());
        Assert.False(completed.Upload.GetProperty("attachment").TryGetProperty("state", out _));
        Assert.Equal(completed.Body, (await CompleteAsync(alice, id)).Body);

        // The stored file is the source; the temporary object is gone; one check job, also after the repeat.
        string final = PathOf(setup.Share, BlobKeys.Final(id));
        Assert.Equal(SHA256.HashData(file), SHA256.HashData(await File.ReadAllBytesAsync(final)));
        Assert.False(File.Exists(PathOf(setup.Share, BlobKeys.Temporary(id))));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key = @key", CancellationToken.None, new SqlParameter("@key", FileJobs.CheckDedupeKey(id))));

        // Once the check job removed the session and its part rows, a part is answered from SQL as received, not as a
        // share failure (the temporary object is gone).
        await ExecuteAsync("DELETE FROM upload_sessions WHERE id = @id", id);
        Assert.Equal(204, (await PutPartAsync(alice, id, 2, Part(file, 2))).Status);
        Assert.Equal(new[] { 1, 2, 3 }, ReceivedParts(await GetAsync(alice, id)));

        // A complete that stopped after the move and before its row: the repeat finds the file in place and finishes it.
        await ExecuteAsync("UPDATE attachments SET stored_at = NULL WHERE id = @id", id);
        Assert.False((await GetAsync(alice, id)).Upload.TryGetProperty("completed", out _));
        Assert.Equal(200, (await CompleteAsync(alice, id)).Status);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND stored_at IS NOT NULL", CancellationToken.None, IdParameter(id)));

        // A bound file lives with its message: no cancel. Unbound, the cancel removes rows and object.
        await ExecuteAsync("UPDATE attachments SET message_id = CONVERT(binary(16), NEWID()), position = 0 WHERE id = @id", id);
        Assert.Equal((409, "conflict"), Pair(await CancelAsync(alice, id)));
        Assert.True((await GetAsync(alice, id)).Upload.GetProperty("bound").GetBoolean());
        await ExecuteAsync("UPDATE attachments SET message_id = NULL, position = NULL WHERE id = @id", id);
        Assert.Equal(204, (await CancelAsync(alice, id)).Status);
        Assert.Equal(404, (await GetAsync(alice, id)).Status);
        Assert.False(File.Exists(final));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT (SELECT COUNT(*) FROM attachments WHERE id = @id) + (SELECT COUNT(*) FROM upload_sessions WHERE id = @id)",
            CancellationToken.None,
            IdParameter(id)));
    }

    [RequiresSqlServerFact]
    public async Task Open_answers_in_the_protocols_order()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 3);
        HttpClient alice = setup.Clients[0];
        HttpClient carol = setup.Clients[2];
        Guid conversation = setup.Conversation;
        string size = "10";

        // The format step.
        foreach (object body in new object[]
        {
            new { conversationId = conversation, name = "a.txt", mediaType = "text/plain" },
            new { conversationId = conversation, name = "a.txt", mediaType = "text/plain", size = "0" },
            new { conversationId = conversation, name = "a.txt", mediaType = "Text/Plain", size },
            new { conversationId = conversation, name = "a\u0007.txt", mediaType = "text/plain", size },
            new { conversationId = conversation, name = "a.png", mediaType = "image/png", size, width = 10 },
            new { conversationId = conversation, name = "a.png", mediaType = "image/png", size, previewOf = Guid.NewGuid() },
            new { previewOf = Guid.NewGuid(), mediaType = "image/gif", size },
        })
        {
            Assert.Equal((400, "bad_request"), Pair(await OpenAsync(alice, body)));
        }

        // Not a member: 404 whatever follows; archived: 403; then the limits and the block list.
        Assert.Equal(404, (await OpenAsync(carol, new { conversationId = conversation, name = "a.exe", mediaType = "text/plain", size })).Status);
        Assert.Equal(404, (await OpenAsync(alice, new { conversationId = Guid.NewGuid(), name = "a.txt", mediaType = "text/plain", size })).Status);
        Assert.Equal((422, "limit_exceeded"), Pair(await OpenAsync(alice, new { conversationId = conversation, name = "a.exe", mediaType = "text/plain", size = FileContract.DefaultMaxFileBytes + 1 })));
        Assert.Equal((422, "file_type_blocked"), Pair(await OpenAsync(alice, new { conversationId = conversation, name = "kur.EXE. ", mediaType = "application/octet-stream", size })));

        // A thumbnail: of the caller's own file only, at most 256 KiB, and one completed thumbnail per file.
        Guid fileId = await OpenFileAsync(alice, conversation, 10, "resim.png", "image/png");
        Assert.Equal(404, (await OpenAsync(carol, new { previewOf = fileId, mediaType = "image/png", size })).Status);
        Assert.Equal((422, "limit_exceeded"), Pair(await OpenAsync(alice, new { previewOf = fileId, mediaType = "image/webp", size = FileContract.MaxThumbnailBytes + 1 })));
        Guid[] thumbnails = new Guid[2];
        byte[] small = Content(10, seed: 3);
        for (int i = 0; i < 2; i++)
        {
            Answer opened = await OpenAsync(alice, new { previewOf = fileId, mediaType = "image/webp", size });
            Assert.Equal(201, opened.Status);
            Assert.Equal(fileId, opened.Upload.GetProperty("previewOf").GetGuid());
            Assert.False(opened.Upload.TryGetProperty("name", out _));
            thumbnails[i] = opened.Upload.GetProperty("id").GetGuid();
            Assert.Equal(204, (await PutPartAsync(alice, thumbnails[i], 1, small)).Status);
        }

        Assert.Equal(200, (await CompleteAsync(alice, thumbnails[0])).Status);
        Assert.Equal((409, "conflict"), Pair(await CompleteAsync(alice, thumbnails[1])));

        // The file's expiry is the thumbnail's 410; an archived conversation is 403 (after 404 and 410).
        await ExecuteAsync("UPDATE upload_sessions SET expires_at = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE id = @id", fileId);
        Assert.Equal((410, "upload_expired"), Pair(await OpenAsync(alice, new { previewOf = fileId, mediaType = "image/png", size })));
        await ExecuteAsync("UPDATE conversations SET archived = 1 WHERE id = @conversation", conversation);
        Assert.Equal((403, "forbidden"), Pair(await OpenAsync(alice, new { conversationId = conversation, name = "a.exe", mediaType = "text/plain", size = FileContract.DefaultMaxFileBytes + 1 })));
    }

    [RequiresSqlServerFact]
    public async Task The_unbound_limit_counts_files_and_thumbnails_by_number_and_by_bytes()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2);
        HttpClient alice = setup.Clients[0];
        HttpClient bob = setup.Clients[1];
        const long Hundred = 100L * 1024 * 1024;

        // Bytes: 40 files of 100 MiB and a completed thumbnail of 256 KiB; 4 GiB is 4,096 MiB.
        var files = new List<Guid>();
        for (int i = 0; i < 40; i++)
        {
            files.Add(await OpenFileAsync(alice, setup.Conversation, Hundred, $"film{i}.mp4", "video/mp4"));
        }

        Answer thumbnail = await OpenAsync(alice, new { previewOf = files[0], mediaType = "image/jpeg", size = FileContract.MaxThumbnailBytes });
        Guid thumbnailId = thumbnail.Upload.GetProperty("id").GetGuid();
        byte[] picture = Content(FileContract.MaxThumbnailBytes, seed: 4);
        Assert.Equal(204, (await PutPartAsync(alice, thumbnailId, 1, picture)).Status);
        Assert.Equal(200, (await CompleteAsync(alice, thumbnailId)).Status);
        Assert.Equal((422, "limit_exceeded"), Pair(await OpenAsync(alice, new { conversationId = setup.Conversation, name = "b.bin", mediaType = "application/octet-stream", size = 96L * 1024 * 1024 })));
        _ = await OpenFileAsync(alice, setup.Conversation, (96L * 1024 * 1024) - FileContract.MaxThumbnailBytes, "c.bin", "application/octet-stream");

        // Number: 99 files and a thumbnail are 100; a cancel frees a place.
        Guid first = await OpenFileAsync(bob, setup.Conversation, 1, "0.txt", "text/plain");
        for (int i = 1; i < 99; i++)
        {
            _ = await OpenFileAsync(bob, setup.Conversation, 1, $"{i}.txt", "text/plain");
        }

        Assert.Equal(201, (await OpenAsync(bob, new { previewOf = first, mediaType = "image/png", size = 1 })).Status);
        Assert.Equal((422, "limit_exceeded"), Pair(await OpenAsync(bob, new { conversationId = setup.Conversation, name = "x.txt", mediaType = "text/plain", size = 1 })));
        Assert.Equal(204, (await CancelAsync(bob, first)).Status);
        _ = await OpenFileAsync(bob, setup.Conversation, 1, "y.txt", "text/plain");
    }

    [RequiresSqlServerFact]
    public async Task An_expired_upload_is_refused_everywhere_and_can_still_be_cancelled()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2);
        HttpClient alice = setup.Clients[0];
        byte[] bytes = Content(100, seed: 5);

        Guid open = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        await ExecuteAsync("UPDATE upload_sessions SET expires_at = DATEADD(second, -1, SYSUTCDATETIME()) WHERE id = @id", open);
        Assert.Equal((410, "upload_expired"), Pair(await PutPartAsync(alice, open, 1, bytes)));
        Assert.Equal((410, "upload_expired"), Pair(await GetAsync(alice, open)));
        Assert.Equal((410, "upload_expired"), Pair(await CompleteAsync(alice, open)));
        Assert.Equal(204, (await CancelAsync(alice, open)).Status);
        Assert.Equal(404, (await GetAsync(alice, open)).Status);

        // A completed upload no message bound ends seven days after its completion.
        Guid done = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, done, 1, bytes)).Status);
        Answer completed = await CompleteAsync(alice, done);
        DateTimeOffset expires = completed.Upload.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(5), TimeSpan.FromDays(7) + TimeSpan.FromMinutes(5));
        await ExecuteAsync("UPDATE attachments SET created_at = DATEADD(day, -8, created_at) WHERE id = @id", done);
        Assert.Equal((410, "upload_expired"), Pair(await CompleteAsync(alice, done)));
        Assert.Equal(204, (await CancelAsync(alice, done)).Status);
    }

    [RequiresSqlServerFact]
    public async Task With_the_share_gone_open_part_and_complete_answer_503_and_go_on_once_it_is_back()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2);
        HttpClient alice = setup.Clients[0];
        byte[] bytes = Content(1000, seed: 6);
        Guid id = await OpenFileAsync(alice, setup.Conversation, bytes.Length);

        // A part while the share is gone: the order still holds (a wrong digest is 422), then 503; nothing recorded.
        await setup.TakeShareAwayAsync();
        Assert.Equal(422, (await PutPartAsync(alice, id, 1, bytes, Digest(Content(1000, seed: 7)))).Status);
        Assert.Equal((503, "unavailable"), Pair(await PutPartAsync(alice, id, 1, bytes)));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM upload_parts WHERE session_id = @id", CancellationToken.None, IdParameter(id)));

        // An open while the share is gone leaves no session behind.
        int sessions = await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM upload_sessions", CancellationToken.None);
        Assert.Equal(503, (await OpenAsync(alice, new { conversationId = setup.Conversation, name = "a.txt", mediaType = "text/plain", size = 1 })).Status);
        Assert.Equal(sessions, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM upload_sessions", CancellationToken.None));

        await setup.BringShareBackAsync();
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, bytes)).Status);

        // A complete while the share is gone: 503 (its final key may be recorded already); the repeat finishes it.
        await setup.TakeShareAwayAsync();
        Assert.Equal((503, "unavailable"), Pair(await CompleteAsync(alice, id)));
        await setup.BringShareBackAsync();
        Answer completed = await CompleteAsync(alice, id);
        Assert.Equal(200, completed.Status);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(PathOf(setup.Share, BlobKeys.Final(id))));
    }

    [RequiresSqlServerFact]
    public async Task The_state_read_says_unavailable_from_the_shares_known_state_and_touches_no_object_of_the_upload()
    {
        // The question a client waiting on 503 unavailable asks instead of sending a part again (docs/protocol.md "Yükleme
        // (T8)"): answered from the node's known share state, never by looking at the share for this upload.
        await using var setup = await Setup.StartAsync(fixture, users: 2, faults: true);
        HttpClient alice = setup.Clients[0];
        byte[] bytes = Content(1000, seed: 8);
        Guid id = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Guid done = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, done, 1, bytes)).Status);
        Assert.Equal(200, (await CompleteAsync(alice, done)).Status);
        Assert.False((await GetAsync(alice, id)).Upload.TryGetProperty("unavailable", out _));

        var touched = new System.Collections.Concurrent.ConcurrentQueue<string>();
        setup.Faults!.Fault = (op, key) =>
        {
            if (key == BlobKeys.Temporary(id) || key == BlobKeys.Final(id))
            {
                touched.Enqueue(op);
            }

            return null;
        };

        // The known state, not the share: held unavailable while the share is in place, the answer still says so (a read
        // that probed the share, itself or through the monitor, would find it and leave the flag out).
        IFileShareStatus status = setup.Node.App.Services.GetRequiredService<IFileShareStatus>();
        bool held = false;
        for (int attempt = 0; attempt < 5 && !held; attempt++)
        {
            await setup.WaitForShareStateAsync(FileShareState.Available);
            status.ReportUnavailable();
            Answer known = await GetAsync(alice, id);

            // Only the node's own probe makes it available again; if one finished meanwhile the answer proves nothing.
            held = status.State == FileShareState.Unavailable;
            if (held)
            {
                Assert.True(known.Upload.GetProperty("unavailable").GetBoolean());
            }
        }

        Assert.True(held);
        await setup.WaitForShareStateAsync(FileShareState.Available);
        Assert.False((await GetAsync(alice, id)).Upload.TryGetProperty("unavailable", out _));

        await setup.TakeShareAwayAsync();
        await setup.WaitForShareStateAsync(FileShareState.Unavailable);
        Answer waiting = await GetAsync(alice, id);
        Assert.Equal(200, waiting.Status);
        Assert.True(waiting.Upload.GetProperty("unavailable").GetBoolean());
        Assert.Empty(touched);

        // A completed upload needs nothing of the share: no flag.
        Assert.False((await GetAsync(alice, done)).Upload.TryGetProperty("unavailable", out _));

        // The part the flag stands for is indeed refused, and once the node knows the share is back the flag is gone.
        Assert.Equal((503, "unavailable"), Pair(await PutPartAsync(alice, id, 1, bytes)));
        await setup.BringShareBackAsync();
        Assert.False((await GetAsync(alice, id)).Upload.TryGetProperty("unavailable", out _));
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, bytes)).Status);
    }

    [RequiresSqlServerFact]
    public async Task A_file_the_file_system_refuses_at_complete_ends_harmful_and_the_upload_answers_404()
    {
        // m4-files-av (d) 1: the server's real-time protection refuses the assembled file at the move (ERROR_VIRUS_INFECTED
        // through the store seam; no virus test text anywhere). Not 503 "retry" for ever: the file ends harmful by the
        // documented path and the upload no longer exists.
        await using var setup = await Setup.StartAsync(fixture, users: 2, faults: true);
        HttpClient alice = setup.Clients[0];
        byte[] bytes = Content(1000, seed: 21);
        Guid id = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, bytes)).Status);

        setup.Faults!.Fault = (op, key) => op == FaultBlobStore.Ops.Move && key == BlobKeys.Temporary(id) ? new BlobInfectedException("refused") : null;
        Assert.Equal(404, (await CompleteAsync(alice, id)).Status);
        setup.Faults.Fault = null;

        Assert.Equal(404, (await CompleteAsync(alice, id)).Status);
        Assert.Equal(404, (await GetAsync(alice, id)).Status);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NOT NULL AND stored_at IS NULL",
            CancellationToken.None,
            IdParameter(id)));
        Assert.False(File.Exists(PathOf(setup.Share, BlobKeys.Temporary(id))));
        string? data = await fixture.ScalarAsync<string>(
            "SELECT data FROM audit_logs WHERE action = N'file.harmful' AND target_type = N'attachment' AND target_id = @t",
            CancellationToken.None,
            new SqlParameter("@t", id.ToString("D")));
        using System.Text.Json.JsonDocument line = System.Text.Json.JsonDocument.Parse(data!);
        Assert.Equal(("file-system", "complete"), (line.RootElement.GetProperty("cause").GetString(), line.RootElement.GetProperty("site").GetString()));
    }

    [RequiresSqlServerFact]
    public async Task A_repeated_complete_finishes_a_file_the_check_decided_before_its_complete_could_mark_it_stored()
    {
        // The move succeeded but the complete stopped before marking the row stored (SQL failed, the client went away); a
        // minute later the check job's orphan pass judged the file at its final key. The repeat the protocol allows still
        // finishes the row: only content that is gone or refused makes the upload "no longer exist" (m4-files-av (d)).
        await using var setup = await Setup.StartAsync(fixture, users: 2);
        HttpClient alice = setup.Clients[0];
        byte[] bytes = Content(1000, seed: 24);
        Guid id = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, bytes)).Status);
        Assert.Equal(200, (await CompleteAsync(alice, id)).Status);
        await ExecuteAsync("UPDATE attachments SET stored_at = NULL, scan_status = 1 WHERE id = @id", id);

        Assert.Equal(200, (await CompleteAsync(alice, id)).Status);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND stored_at IS NOT NULL AND scan_status = 1",
            CancellationToken.None,
            IdParameter(id)));
    }

    [RequiresSqlServerFact]
    public async Task Content_gone_from_a_reachable_share_ends_the_upload_at_once_and_a_share_that_cannot_answer_still_gets_503()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2, faults: true);
        HttpClient alice = setup.Clients[0];

        // m4-files-av (d) 2: the recorded part's temporary object is simply not there (the server's protection took it),
        // the share answers: complete is 404 (the upload no longer exists) and the attachment "could not be scanned"
        // with its own reason, at once.
        byte[] bytes = Content(1000, seed: 22);
        Guid gone = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, gone, 1, bytes)).Status);
        File.Delete(PathOf(setup.Share, BlobKeys.Temporary(gone)));
        Assert.Equal(404, (await CompleteAsync(alice, gone)).Status);
        Assert.Equal(404, (await GetAsync(alice, gone)).Status);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 3 AND scan_detail = 6 AND content_deleted_at IS NOT NULL",
            CancellationToken.None,
            IdParameter(gone)));

        // (d) 3: the move found nothing, but the share then cannot answer the careful look (a flapping share): not judged
        // gone; 503 as an outage, the attachment still pending, and the repeat finds it once the share answers.
        Guid flapping = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, flapping, 1, bytes)).Status);
        string temporary = PathOf(setup.Share, BlobKeys.Temporary(flapping));
        File.Move(temporary, temporary + ".aside");
        setup.Faults!.Fault = (op, key) => op == FaultBlobStore.Ops.Read && key == BlobKeys.Temporary(flapping)
            ? new BlobStoreUnavailableException("the share does not answer")
            : null;
        Assert.Equal((503, "unavailable"), Pair(await CompleteAsync(alice, flapping)));
        setup.Faults.Fault = null;
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 0", CancellationToken.None, IdParameter(flapping)));
        File.Move(temporary + ".aside", temporary);
        Assert.Equal(200, (await CompleteAsync(alice, flapping)).Status);
    }

    [RequiresSqlServerFact]
    public async Task A_part_whose_temporary_object_is_refused_or_gone_ends_the_upload_with_404()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2, faults: true);
        HttpClient alice = setup.Clients[0];
        byte[] file = Content(P + 10, seed: 23);

        // Refused as infected when the next part opens it: the upload ends (404), an audit line says why, and the file is in
        // the harmful list like any other harmful file (the lead's decision on m4-files-av, F3): its row is written harmful
        // at once, with what the open declared, no hash, no content, no message, and nothing takes it as work.
        Guid refused = await OpenFileAsync(alice, setup.Conversation, file.Length);
        Assert.Equal(204, (await PutPartAsync(alice, refused, 1, Part(file, 1))).Status);
        setup.Faults!.Fault = (op, key) => op == FaultBlobStore.Ops.Writer && key == BlobKeys.Temporary(refused) ? new BlobInfectedException("refused") : null;
        Assert.Equal(404, (await PutPartAsync(alice, refused, 2, Part(file, 2))).Status);
        setup.Faults.Fault = null;
        Assert.Equal(404, (await GetAsync(alice, refused)).Status);
        Assert.Equal(404, (await CompleteAsync(alice, refused)).Status);
        Assert.Equal(404, (await PutPartAsync(alice, refused, 2, Part(file, 2))).Status);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = N'file.harmful' AND target_id = @t AND data LIKE N'%\"cause\":\"file-system\"%' AND data LIKE N'%\"site\":\"part\"%'",
            CancellationToken.None,
            new SqlParameter("@t", refused.ToString("D"))));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND kind = 0 AND scan_status = 2 AND stored_at IS NULL AND message_id IS NULL"
            + " AND sha256 IS NULL AND content_deleted_at IS NOT NULL AND deleted_at IS NULL",
            CancellationToken.None,
            IdParameter(refused)));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM upload_sessions WHERE id = @id", CancellationToken.None, IdParameter(refused)));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key = @key", CancellationToken.None, new SqlParameter("@key", FileJobs.CheckDedupeKey(refused))));
        Assert.False(File.Exists(PathOf(setup.Share, BlobKeys.Temporary(refused))));

        var admin = new AdminFileStore(fixture.Resolve<SqlConnectionSource>(), TimeProvider.System);
        AdminFileRow? listed = null;
        AdminFilePosition? after = null;
        do
        {
            AdminFilePage page = await admin.ListAsync(AdminFileListState.Harmful, after, 500, CancellationToken.None);
            listed = page.Rows.FirstOrDefault(row => row.Id == refused);
            after = page.Next;
        }
        while (listed is null && after is not null);

        Assert.NotNull(listed);
        Assert.Equal((setup.UserIds[0], (long)file.Length, "application/pdf", (byte[]?)null), (listed.UploaderId, listed.SizeBytes, listed.MediaType, listed.Sha256));
        Assert.NotNull(listed.ContentDeletedAt);

        // No message can take it.
        AppendResult bind = await fixture.Resolve<IChatMessageWriter>().AppendAsync(
            new ChatAppendRequest(setup.Conversation, setup.UserIds[0], Guid.NewGuid(), "x", null, AttachmentIds: [refused]), CancellationToken.None);
        Assert.Equal(AppendStatus.AttachmentRejected, bind.Status);

        // Refused while its temporary object cannot be deleted (another part's writer still holds it, or the share blinks
        // for that one call): the row is harmful but its content is not marked deleted, so the sweeper's harmful pass
        // (which reads exactly such rows) deletes the object later instead of nothing ever touching it again.
        Guid held = await OpenFileAsync(alice, setup.Conversation, file.Length);
        Assert.Equal(204, (await PutPartAsync(alice, held, 1, Part(file, 1))).Status);
        setup.Faults.Fault = (op, key) => key != BlobKeys.Temporary(held) ? null : op switch
        {
            FaultBlobStore.Ops.Writer => new BlobInfectedException("refused"),
            FaultBlobStore.Ops.Delete => new BlobBusyException("another writer holds it"),
            _ => null,
        };
        Assert.Equal(404, (await PutPartAsync(alice, held, 2, Part(file, 2))).Status);
        setup.Faults.Fault = null;
        Assert.True(File.Exists(PathOf(setup.Share, BlobKeys.Temporary(held))));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NULL AND deleted_at IS NULL"
            + " AND object_key = @key",
            CancellationToken.None,
            IdParameter(held),
            new SqlParameter("@key", BlobKeys.Final(held))));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = N'file.harmful' AND target_id = @t", CancellationToken.None, new SqlParameter("@t", held.ToString("D"))));

        // Gone from a share that answers: the same end, no 503 for the client to retry for a day.
        Guid gone = await OpenFileAsync(alice, setup.Conversation, file.Length);
        Assert.Equal(204, (await PutPartAsync(alice, gone, 1, Part(file, 1))).Status);
        File.Delete(PathOf(setup.Share, BlobKeys.Temporary(gone)));
        Assert.Equal(404, (await PutPartAsync(alice, gone, 2, Part(file, 2))).Status);
        Assert.Equal(404, (await GetAsync(alice, gone)).Status);
    }

    [RequiresSqlServerFact]
    public async Task A_complete_whose_check_job_cannot_be_enqueued_answers_503_and_its_repeat_enqueues_one_job()
    {
        // A short command timeout, so an enqueue blocked on the queue's table fails as SQL does when it blips (-2).
        await using var setup = await Setup.StartAsync(fixture, users: 2, "Yanki:Database:CommandTimeoutSeconds=3");
        HttpClient alice = setup.Clients[0];
        byte[] bytes = Content(1000, seed: 8);
        Guid id = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, bytes)).Status);

        await using (SqlConnection holder = await fixture.OpenAsync(CancellationToken.None))
        {
            await using var hold = (SqlTransaction)await holder.BeginTransactionAsync(CancellationToken.None);
            await using (var command = new SqlCommand("SELECT COUNT(*) FROM jobs WITH (TABLOCKX, HOLDLOCK);", holder, hold))
            {
                await command.ExecuteScalarAsync(CancellationToken.None);
            }

            Assert.Equal((503, "unavailable"), Pair(await CompleteAsync(alice, id)));
            await hold.RollbackAsync(CancellationToken.None);
        }

        Assert.Equal(200, (await CompleteAsync(alice, id)).Status);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM jobs WHERE dedupe_key = @key", CancellationToken.None, new SqlParameter("@key", FileJobs.CheckDedupeKey(id))));
    }

    [RequiresSqlServerFact]
    public async Task A_cancel_the_share_refuses_leaves_the_row_condemned_out_of_the_limit_for_the_sweeper_to_finish()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2);
        HttpClient alice = setup.Clients[0];
        byte[] bytes = Content(1000, seed: 9);
        Guid id = await OpenFileAsync(alice, setup.Conversation, bytes.Length);
        Assert.Equal(204, (await PutPartAsync(alice, id, 1, bytes)).Status);
        Assert.Equal(200, (await CompleteAsync(alice, id)).Status);

        // The completed file fills the byte limit up to 500 bytes (its declared size counts, not its content).
        await ExecuteAsync($"UPDATE attachments SET size_bytes = {FileContract.MaxUnboundUploadBytesPerUser - 500} WHERE id = @id", id);
        object next = new { conversationId = setup.Conversation, name = "b.txt", mediaType = "text/plain", size = "1000" };
        Assert.Equal((422, "limit_exceeded"), Pair(await OpenAsync(alice, next)));

        // A handle without delete sharing: the share refuses the final file's delete. The cancel still answers 204.
        string final = PathOf(setup.Share, BlobKeys.Final(id));
        await using (new FileStream(final, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(204, (await CancelAsync(alice, id)).Status);
        }

        // Condemned, not deleted: the file is still there, the row says so, the upload is 404 everywhere, and the limit
        // no longer counts it.
        Assert.True(File.Exists(final));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND deleted_at IS NOT NULL", CancellationToken.None, IdParameter(id)));
        Assert.Equal(404, (await GetAsync(alice, id)).Status);
        Assert.Equal(404, (await CancelAsync(alice, id)).Status);
        Assert.Equal(201, (await OpenAsync(alice, next)).Status);

        // The sweeper's pass over condemned rows finishes it: the content, then the row.
        IServiceProvider services = setup.Node.App.Services;
        var sweeper = new FileSweeper(
            services.GetRequiredService<IBlobStore>(),
            services.GetRequiredService<IFileShareStatus>(),
            new FileSweepStore(services.GetRequiredService<SqlConnectionSource>()),
            Options.Create(new FilesOptions { ShareUnc = setup.Share, DeletedContentGraceDays = 0 }),
            TimeProvider.System,
            NullLogger<FileSweeper>.Instance);
        FileSweepPassReport report = await sweeper.RunPassAsync(FileSweepPass.Deleted, CancellationToken.None);
        Assert.Equal(1, report.Count(FileSweepResult.Removed));
        Assert.False(File.Exists(final));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id", CancellationToken.None, IdParameter(id)));
    }

    [RequiresSqlServerFact]
    public async Task A_thumbnail_whose_file_is_gone_cannot_complete()
    {
        await using var setup = await Setup.StartAsync(fixture, users: 2);
        HttpClient alice = setup.Clients[0];
        Guid file = await OpenFileAsync(alice, setup.Conversation, 10, "resim.png", "image/png");
        Answer opened = await OpenAsync(alice, new { previewOf = file, mediaType = "image/png", size = "10" });
        Guid thumbnail = opened.Upload.GetProperty("id").GetGuid();
        Assert.Equal(204, (await PutPartAsync(alice, thumbnail, 1, Content(10, seed: 10))).Status);

        // The file's session ends without a row (as the sweeper fences an expired one); the thumbnail's stays open.
        await ExecuteAsync("UPDATE upload_sessions SET state = 2 WHERE id = @id", file);

        // 404 on the route, and in the complete's own transaction too (where a cancel or a fence racing the route's read
        // is caught); nothing is written.
        Assert.Equal(404, (await CompleteAsync(alice, thumbnail)).Status);
        var store = new UploadStore(setup.Node.App.Services.GetRequiredService<SqlConnectionSource>());
        Guid user = await fixture.ScalarAsync<Guid>("SELECT uploader_id FROM upload_sessions WHERE id = @id", CancellationToken.None, IdParameter(thumbnail));
        Assert.Equal(
            BeginComplete.NotFound,
            await store.BeginCompleteAsync(thumbnail, user, BlobKeys.Final(thumbnail), DateTime.UtcNow, insert: true, CancellationToken.None));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @id", CancellationToken.None, IdParameter(thumbnail)));
    }

    private static (int, string?) Pair(Answer answer) => (answer.Status, answer.Code);

    private static SqlParameter IdParameter(Guid id) => new("@id", System.Data.SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) };

    private async Task ExecuteAsync(string sql, Guid id)
    {
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add(IdParameter(id));
        command.Parameters.Add(new SqlParameter("@conversation", System.Data.SqlDbType.UniqueIdentifier) { Value = id });
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>A node, a share folder, users with sessions (at least two) and a group of the first two.</summary>
    private sealed class Setup : IAsyncDisposable
    {
        private UploadNode _node = null!;

        public string Share { get; } = Path.Combine(Path.GetTempPath(), "yanki-tests", "share-" + Guid.NewGuid().ToString("N"));

        public List<HttpClient> Clients { get; } = [];

        public List<Guid> UserIds { get; } = [];

        public Guid Conversation { get; private set; }

        public UploadNode Node => _node;

        /// <summary>The share as the node sees it, when started with <c>faults</c>.</summary>
        public FaultBlobStore? Faults { get; private set; }

        private string Away => Share + "-away";

        public static Task<Setup> StartAsync(YankiDatabaseFixture fixture, int users, params string[] settings) =>
            StartAsync(fixture, users, faults: false, settings);

        public static async Task<Setup> StartAsync(YankiDatabaseFixture fixture, int users, bool faults, params string[] settings)
        {
            var setup = new Setup();
            Directory.CreateDirectory(setup.Share);
            try
            {
                Action<IServiceCollection>? services = !faults ? null : collection => collection.AddSingleton<IBlobStore>(sp => setup.Faults = new FaultBlobStore(
                    new ShareBlobStore(sp.GetRequiredService<IOptions<FilesOptions>>(), sp.GetRequiredService<IFileShareStatus>())));
                setup._node = await UploadNode.StartAsync(fixture.ConnectionString, setup.Share, "upload-" + Guid.NewGuid().ToString("N")[..8], "api", services, settings);
                Guid[] ids = await fixture.CreateUsersAsync(users, "up-" + Guid.NewGuid().ToString("N")[..6] + "-", CancellationToken.None);
                foreach (Guid user in ids)
                {
                    setup.UserIds.Add(user);
                    setup.Clients.Add(setup._node.Http(await setup._node.IssueTokenAsync(user)));
                }

                setup.Conversation = await CreateGroupAsync(setup.Clients[0], ids[1]);
                return setup;
            }
            catch
            {
                await setup.DisposeAsync();
                throw;
            }
        }

        /// <summary>The share's root disappears (an outage: the store reports it, the probe sees it).</summary>
        public async Task TakeShareAwayAsync()
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Move(Share, Away);
                    return;
                }
                catch (IOException) when (attempt < 50)
                {
                    // The probe's object may be open for a moment.
                    await Task.Delay(100);
                }
            }
        }

        /// <summary>The root is back; waits until the node's probe saw it.</summary>
        public async Task BringShareBackAsync()
        {
            Directory.Move(Away, Share);
            await WaitForShareStateAsync(FileShareState.Available);
        }

        /// <summary>Waits (at most 20 s) until the node's known share state is <paramref name="state"/>.</summary>
        public async Task WaitForShareStateAsync(FileShareState state)
        {
            IFileShareStatus status = _node.App.Services.GetRequiredService<IFileShareStatus>();
            for (int i = 0; i < 200 && status.State != state; i++)
            {
                await Task.Delay(100);
            }

            Assert.Equal(state, status.State);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (HttpClient client in Clients)
            {
                client.Dispose();
            }

            if (_node is not null)
            {
                await _node.DisposeAsync();
            }

            foreach (string folder in new[] { Share, Away })
            {
                try
                {
                    if (Directory.Exists(folder))
                    {
                        Directory.Delete(folder, recursive: true);
                    }
                }
                catch (IOException)
                {
                    // Best effort, under temp.
                }
            }
        }
    }
}
