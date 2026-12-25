using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;
using SessionAuthMethod = Yanki.Core.Domain.SessionAuthMethod;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Core.Sessions;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Files.Scanning;
using Yanki.Files.Sweeping;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Files;
using Yanki.IntegrationTests.Files.Uploads;
using Yanki.IntegrationTests.Host;
using Yanki.Protocol.V1;
using Yanki.Server;
using Yanki.Server.Hosting;
using Yanki.Testing.Realtime;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// M4 (m4-files-integration, section C): the whole path of a file through the real composition root of <c>yanki.exe</c>
/// (<c>Modules.AddModules</c> as <c>serve</c> composes it, real Kestrel, real WebSockets, real SQL, a local folder as the
/// share), each case once: what no wave-1 package could run alone. The scanner is a fake that calls a buffer harmful when
/// it holds a harmless marker, and the scanner proof is made with a fake sample: no antivirus test string is created on
/// this machine. The node announces level 4 through the test seam; the build's level stays 3.
/// </summary>
public sealed class FilePathTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes("YANKI-FAKE-HARMFUL-MARKER");

    private readonly string _share = Path.Combine(Path.GetTempPath(), "yanki-tests", "path-share-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_share);

    /// <summary>
    /// A clean file and its thumbnail, from the open to another member's download and preview. The two checks are held
    /// until the message is sent, so the state reaches the reader as changes of the delivered message (the other order is
    /// <see cref="A_file_not_scanned_is_served_only_while_the_policy_allows_it"/>'s).
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_clean_file_goes_from_the_open_to_another_members_download()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = cts.Token;
        var share = new GatedBlobStore(new ShareBlobStore(_share));
        share.Hold(IsFinalKey);
        await using Node node = await Node.StartAsync(
            fixture, _share, NodeFeatureLevel.M4, "all", proof: true, services => services.AddSingleton<IBlobStore>(share), ct);
        (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-clean-", ct);
        using HttpClient aliceHttp = await node.HttpAsync(alice, ct);
        using HttpClient bobHttp = await node.HttpAsync(bob, ct);
        await using Reader aliceWs = await node.ConnectAsync(alice, ct);
        await using Reader bobWs = await node.ConnectAsync(bob, ct);

        byte[] content = UploadClient.Content(3 * 1024 * 1024 + 17, seed: 1);
        Guid file = await UploadAsync(aliceHttp, conversation, content, "foto.png", "image/png", ct);
        byte[] thumbnailBytes = UploadClient.Content(2000, seed: 2);
        Guid thumbnail = await UploadThumbnailAsync(aliceHttp, file, thumbnailBytes, ct);

        // Both checks have started and wait at the hold (it honours the node's stop if the test ends here): the message
        // is sent while both rows are pending.
        await WaitAsync(() => Task.FromResult(share.HeldCalls >= 2), ct);
        Ack ack = await SendAsync(aliceWs, conversation, "rapor", [file], ct);
        ChatMessage appended = (await NextAsync(bobWs, ServerFrame.BodyOneofCase.MessageAppended, ct)).MessageAppended.Message;
        Assert.Equal((MessageKind.File, ack.Id, AttachmentState.Unspecified), (appended.Kind, appended.Id, Assert.Single(appended.Attachments).State));
        share.ReleaseHeld();

        // Both the file and the thumbnail are checked; the message changes until it shows clean with a preview.
        ChatMessage shown = await ShownUntilAsync(bobWs, ack.Id, static a => a.State == AttachmentState.Clean && a.HasPreview, ct, delivered: appended);
        Assert.True(shown.Rev >= 1);
        Assert.Equal(file.ToString("D"), Assert.Single(shown.Attachments).Id);

        (int status, byte[] body) = await GetAsync(bobHttp, $"/api/v1/conversations/{conversation:D}/attachments/{file:D}", ct);
        Assert.Equal(200, status);
        Assert.Equal(content, body);
        (int previewStatus, byte[] preview) = await GetAsync(bobHttp, $"/api/v1/conversations/{conversation:D}/attachments/{file:D}/preview", ct);
        Assert.Equal(200, previewStatus);
        Assert.Equal(thumbnailBytes, preview);
        Assert.Equal(SHA256.HashData(content), await ShaAsync(file, ct));

        // The sessions go, with their parts: each check job deletes its own as its last step, after its verdict is written
        // and published (docs/data-model.md, upload_sessions), so a reader can see "clean" and download a moment before
        // that (a CI runner did). Only the job deletes them here: the sweeper's first pass comes three minutes after start
        // and a completed session expires a day after its open, both far beyond this test's time-out.
        await WaitAsync(
            async () => await CountAsync(
                "SELECT (SELECT COUNT(*) FROM upload_sessions WHERE id IN (@a, @b)) + (SELECT COUNT(*) FROM upload_parts WHERE session_id IN (@a, @b))",
                ct,
                Id("@a", file),
                Id("@b", thumbnail)) == 0,
            ct);
    }

    /// <summary>
    /// A file the (fake) scanner calls harmful after its message was sent: nobody gets it, the sender included; its
    /// content is gone; the audit row stays. The check is held until the send: a verdict before it makes the send itself
    /// refuse the file (step 8), which is not this test's case.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_harmful_file_reaches_nobody_and_leaves_its_row_and_audit_line()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = cts.Token;
        var share = new GatedBlobStore(new ShareBlobStore(_share));
        share.Hold(IsFinalKey);
        await using Node node = await Node.StartAsync(
            fixture, _share, NodeFeatureLevel.M4, "all", proof: true, services => services.AddSingleton<IBlobStore>(share), ct);
        (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-harm-", ct);
        using HttpClient aliceHttp = await node.HttpAsync(alice, ct);
        using HttpClient bobHttp = await node.HttpAsync(bob, ct);
        await using Reader aliceWs = await node.ConnectAsync(alice, ct);
        await using Reader bobWs = await node.ConnectAsync(bob, ct);

        byte[] content = UploadClient.Content(200_000, seed: 3);
        Marker.CopyTo(content, 150_000);
        Guid file = await UploadAsync(aliceHttp, conversation, content, "belge.bin", "application/octet-stream", ct);
        await WaitAsync(() => Task.FromResult(share.HeldCalls >= 1), ct);
        Ack ack = await SendAsync(aliceWs, conversation, string.Empty, [file], ct);
        share.ReleaseHeld();

        ChatMessage shown = await ShownUntilAsync(bobWs, ack.Id, static a => a.State == AttachmentState.Harmful, ct);
        Assert.False(Assert.Single(shown.Attachments).HasPreview);
        foreach (HttpClient client in new[] { aliceHttp, bobHttp })
        {
            (int status, byte[] body) = await GetAsync(client, $"/api/v1/conversations/{conversation:D}/attachments/{file:D}", ct);
            Assert.Equal(409, status);
            Assert.Contains("file_unavailable", Encoding.UTF8.GetString(body), StringComparison.Ordinal);
        }

        await WaitAsync(async () => await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @a AND content_deleted_at IS NOT NULL", ct, Id("@a", file)) == 1, ct);
        Assert.False(File.Exists(UploadClient.PathOf(_share, BlobKeys.Final(file))));
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @a AND scan_status = 2", ct, Id("@a", file)));
        Assert.Equal(1, await CountAsync(
            "SELECT COUNT(*) FROM audit_logs WHERE action = N'file.harmful' AND target_type = N'attachment' AND target_id = @t",
            ct,
            new SqlParameter("@t", file.ToString("D"))));
    }

    /// <summary>
    /// Scanning off: the file and its thumbnail end not scanned; neither is served until the policy allows it (K5). Both
    /// orders of check and send: the first file's checks end before its message is sent (the order a slow machine made by
    /// chance on CI), so the delivered message carries the state; the second file's checks are held until its message is
    /// sent, so the state reaches the reader as a change of the delivered message.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_file_not_scanned_is_served_only_while_the_policy_allows_it()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = cts.Token;
        await SetUnscannedDownloadAsync(false, ct);
        var share = new GatedBlobStore(new ShareBlobStore(_share));
        await using Node node = await Node.StartAsync(
            fixture,
            _share,
            NodeFeatureLevel.M4,
            "all",
            proof: false,
            services => services.AddSingleton<IBlobStore>(share),
            ct,
            "Yanki:Files:ScanWithAmsi=false");
        (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-unscanned-", ct);
        using HttpClient aliceHttp = await node.HttpAsync(alice, ct);
        using HttpClient bobHttp = await node.HttpAsync(bob, ct);
        await using Reader aliceWs = await node.ConnectAsync(alice, ct);
        await using Reader bobWs = await node.ConnectAsync(bob, ct);

        byte[] content = UploadClient.Content(50_000, seed: 4);
        Guid file = await UploadAsync(aliceHttp, conversation, content, "foto.png", "image/png", ct);
        byte[] thumbnailBytes = UploadClient.Content(1000, seed: 5);
        Guid thumbnail = await UploadThumbnailAsync(aliceHttp, file, thumbnailBytes, ct);
        await WaitAsync(
            async () => await CountAsync(
                "SELECT COUNT(*) FROM attachments WHERE (id = @a AND scan_status = 4 AND has_preview = 1) OR (id = @b AND scan_status = 4)",
                ct,
                Id("@a", file),
                Id("@b", thumbnail)) == 2,
            ct);
        Ack ack = await SendAsync(aliceWs, conversation, string.Empty, [file], ct);
        ChatMessage shown = await ShownUntilAsync(bobWs, ack.Id, static a => a.State == AttachmentState.NotScanned && a.HasPreview, ct);
        Assert.Equal(0L, shown.Rev);

        // The other order: both checks wait at the hold while the message is sent; the not-scanned verdict written after
        // the send takes a rev and reaches the reader as a change.
        share.Hold(IsFinalKey);
        Guid late = await UploadAsync(aliceHttp, conversation, UploadClient.Content(40_000, seed: 10), "foto2.png", "image/png", ct);
        await UploadThumbnailAsync(aliceHttp, late, UploadClient.Content(900, seed: 11), ct);
        await WaitAsync(() => Task.FromResult(share.HeldCalls >= 2), ct);
        Ack lateAck = await SendAsync(aliceWs, conversation, string.Empty, [late], ct);
        ChatMessage lateAppended = (await NextAsync(bobWs, ServerFrame.BodyOneofCase.MessageAppended, ct)).MessageAppended.Message;
        Assert.Equal((lateAck.Id, AttachmentState.Unspecified), (lateAppended.Id, Assert.Single(lateAppended.Attachments).State));
        share.ReleaseHeld();
        ChatMessage lateShown = await ShownUntilAsync(
            bobWs, lateAck.Id, static a => a.State == AttachmentState.NotScanned && a.HasPreview, ct, delivered: lateAppended);
        Assert.True(lateShown.Rev >= 1);

        string download = $"/api/v1/conversations/{conversation:D}/attachments/{file:D}";
        Assert.Equal(409, (await GetAsync(bobHttp, download, ct)).Status);
        Assert.Equal(404, (await GetAsync(bobHttp, download + "/preview", ct)).Status);

        // The administrator allows unscanned downloads (the admin route invalidates the node's cache the same way). The
        // policy row is shared by the class's tests: it is turned off again whatever happens here.
        try
        {
            await SetUnscannedDownloadAsync(true, ct);
            node.App.Services.GetRequiredService<FilePolicyReader>().Invalidate();
            (int status, byte[] body) = await GetAsync(bobHttp, download, ct);
            Assert.Equal(200, status);
            Assert.Equal(content, body);
            (int previewStatus, byte[] preview) = await GetAsync(bobHttp, download + "/preview", ct);
            Assert.Equal(200, previewStatus);
            Assert.Equal(thumbnailBytes, preview);
        }
        finally
        {
            await SetUnscannedDownloadAsync(false, CancellationToken.None);
        }

        node.App.Services.GetRequiredService<FilePolicyReader>().Invalidate();
        Assert.Equal(409, (await GetAsync(bobHttp, download, ct)).Status);
    }

    /// <summary>
    /// Closing audit, line 10 (G1-G3): the service records its own share check, with its own identity, where doctor reads
    /// it; a share that hangs instead of failing makes the node say "unavailable" at the probe's time-out, the node stays
    /// ready, the file routes answer 503 without waiting on the share, and chat goes on: a text message, a file message
    /// binding an upload completed before the outage, and <c>/sync</c>.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task The_service_records_its_share_check_and_a_share_that_hangs_stops_files_but_not_chat()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        CancellationToken ct = cts.Token;
        var share = new GatedBlobStore(new ShareBlobStore(_share));
        await using Node node = await Node.StartAsync(
            fixture,
            _share,
            NodeFeatureLevel.M4,
            "api,worker",
            proof: true,
            services => services.AddSingleton<IBlobStore>(share),
            ct,
            "Yanki:Files:ShareProbeIntervalSeconds=5",
            "Yanki:Files:ShareProbeTimeoutSeconds=1");
        try
        {
            (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-hang-", ct);
            using HttpClient aliceHttp = await node.HttpAsync(alice, ct);
            using HttpClient bobHttp = await node.HttpAsync(bob, ct);
            await using Reader aliceWs = await node.ConnectAsync(alice, ct);
            string nodeId = node.App.Services.GetRequiredService<INodeInfo>().NodeId;
            IFileShareStatus status = node.App.Services.GetRequiredService<IFileShareStatus>();

            // G1: the running service's own record, with the process's identity, as doctor reads it.
            var records = new FileShareCheckStore(fixture.Resolve<Yanki.Data.SqlConnectionSource>());
            await WaitAsync(async () => (await records.ReadAsync(nodeId, ct)) is { Check.Available: true }, ct);
            (Core.Domain.FileShareCheck record, _) = (await records.ReadAsync(nodeId, ct))!.Value;
            Assert.Equal(ProcessIdentityName(), record.Identity);
            Assert.NotNull(record.LatencyMs);

            // Before the outage: a file sent and clean (its download will meet the outage), and one completed and clean
            // but not sent yet (the outage's file message binds it), and an upload opened but not finished. A check that a
            // slow machine holds over the 1 s limit makes the node answer 503 until the next one: these calls outlive it.
            Guid sent = await UploadAsync(aliceHttp, conversation, UploadClient.Content(5_000, seed: 11), "a.txt", "text/plain", ct, status);
            await SendAsync(aliceWs, conversation, "a", [sent], ct);
            Guid completed = await UploadAsync(aliceHttp, conversation, UploadClient.Content(6_000, seed: 12), "b.txt", "text/plain", ct, status);
            await WaitAsync(async () => await CountAsync("SELECT COUNT(*) FROM attachments WHERE id IN (@a, @b) AND scan_status = 1", ct, Id("@a", sent), Id("@b", completed)) == 2, ct);
            Guid open = await OpenUploadAsync(aliceHttp, conversation, 1_000, "c.txt", "text/plain", status, ct);

            // The share hangs: at the probe's time-out the node says unavailable, and records the time-out. It was available
            // until then, so what follows is the hang's doing and not an earlier slow check's.
            await WaitAsync(() => Task.FromResult(status.State == FileShareState.Available), ct);
            share.Hang();
            await WaitAsync(() => Task.FromResult(status.State == FileShareState.Unavailable), ct);
            await WaitAsync(async () => (await records.ReadAsync(nodeId, ct)) is { Check.Available: false }, ct);
            Assert.Equal(Core.Domain.ShareProbeStep.Timeout, (await records.ReadAsync(nodeId, ct))!.Value.Check.FailedStep);

            using var anonymous = new HttpClient { BaseAddress = RoleHost.ClientAddress(node.App), Timeout = TimeSpan.FromSeconds(10) };
            (int readyStatus, byte[] ready) = await GetAsync(anonymous, "/readyz", ct);
            Assert.Equal(200, readyStatus);
            Assert.Equal("Degraded", JsonDocument.Parse(ready).RootElement.GetProperty("status").GetString());

            // The file routes answer 503 at once: none of them waits on the hung share.
            var clock = Stopwatch.StartNew();
            Assert.Equal(503, (await UploadClient.OpenAsync(aliceHttp, new { conversationId = conversation, name = "d.txt", mediaType = "text/plain", size = 1 })).Status);
            Assert.Equal(503, (await UploadClient.PutPartAsync(aliceHttp, open, 1, UploadClient.Content(1_000, seed: 13), cancellationToken: ct)).Status);
            Assert.Equal(503, (await GetAsync(bobHttp, $"/api/v1/conversations/{conversation:D}/attachments/{sent:D}", ct)).Status);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the file routes took {clock.Elapsed.TotalMilliseconds:0} ms");

            // Chat goes on: a text message, a file message binding the upload completed before the outage, /sync.
            Ack text = await SendAsync(aliceWs, conversation, "metin", [], ct);
            Assert.False(string.IsNullOrEmpty(text.Id));
            Ack fileMessage = await SendAsync(aliceWs, conversation, "dosya", [completed], ct);
            Assert.False(string.IsNullOrEmpty(fileMessage.Id));
            Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @a AND message_id IS NOT NULL", ct, Id("@a", completed)));
            (int syncStatus, _) = await GetAsync(bobHttp, "/api/v1/sync", ct);
            Assert.Equal(200, syncStatus);
        }
        finally
        {
            share.Release();
        }
    }

    /// <summary>A deleted message's file is unreachable at once and removed by the sweeper after the waiting time (0 here).</summary>
    [RequiresSqlServerFact]
    public async Task A_deleted_messages_file_is_unreachable_at_once_and_removed_after_the_wait()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = cts.Token;
        await using Node node = await Node.StartAsync(fixture, _share, NodeFeatureLevel.M4, "all", proof: true, ct: ct, "Yanki:Files:DeletedContentGraceDays=0");
        (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-delete-", ct);
        using HttpClient aliceHttp = await node.HttpAsync(alice, ct);
        using HttpClient bobHttp = await node.HttpAsync(bob, ct);
        await using Reader aliceWs = await node.ConnectAsync(alice, ct);
        await using Reader bobWs = await node.ConnectAsync(bob, ct);

        byte[] content = UploadClient.Content(10_000, seed: 6);
        Guid file = await UploadAsync(aliceHttp, conversation, content, "not.txt", "text/plain", ct);
        Ack ack = await SendAsync(aliceWs, conversation, "x", [file], ct);
        await ShownUntilAsync(bobWs, ack.Id, static a => a.State == AttachmentState.Clean, ct);
        string download = $"/api/v1/conversations/{conversation:D}/attachments/{file:D}";
        Assert.Equal(200, (await GetAsync(bobHttp, download, ct)).Status);

        string rid = Guid.NewGuid().ToString("D");
        await aliceWs.Client.SendAsync(
            new ClientFrame { Rid = rid, DeleteMessage = new DeleteMessage { ConversationId = conversation.ToString("D"), MessageId = ack.Id } },
            ct);
        await AnswerAsync(aliceWs, rid, ct);

        // At once: every member, the sender included, gets the one 404; the content is still on the share (the wait).
        Assert.Equal(404, (await GetAsync(bobHttp, download, ct)).Status);
        Assert.Equal(404, (await GetAsync(aliceHttp, download, ct)).Status);
        Assert.True(File.Exists(UploadClient.PathOf(_share, BlobKeys.Final(file))));

        // The sweeper's pass over condemned rows (its first run waits three minutes after start; the test runs it now).
        FileSweepPassReport report = await node.App.Services.GetRequiredService<FileSweeper>().RunPassAsync(FileSweepPass.Deleted, ct);
        Assert.Equal(FileSweepOutcome.Complete, report.Outcome);
        Assert.False(File.Exists(UploadClient.PathOf(_share, BlobKeys.Final(file))));
        Assert.Equal(0, await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @a", ct, Id("@a", file)));
    }

    /// <summary>
    /// The node that wrote the verdict is stopped before any publication (a worker-only node never publishes): the
    /// publication job committed with the verdict still reaches the members through an api node.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_verdict_written_by_a_node_that_then_stops_is_still_published()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = cts.Token;
        await using Node api = await Node.StartAsync(fixture, _share, NodeFeatureLevel.M4, "api", proof: false, ct: ct);
        (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-stop-", ct);
        using HttpClient aliceHttp = await api.HttpAsync(alice, ct);
        await using Reader aliceWs = await api.ConnectAsync(alice, ct);
        await using Reader bobWs = await api.ConnectAsync(bob, ct);

        byte[] content = UploadClient.Content(20_000, seed: 7);
        Guid file = await UploadAsync(aliceHttp, conversation, content, "a.txt", "text/plain", ct);
        Ack ack = await SendAsync(aliceWs, conversation, "y", [file], ct);

        Node worker = await Node.StartAsync(fixture, _share, NodeFeatureLevel.M4, "worker", proof: true, ct: ct);
        try
        {
            await WaitAsync(async () => await CountAsync("SELECT COUNT(*) FROM attachments WHERE id = @a AND scan_status = 1", ct, Id("@a", file)) == 1, ct);
        }
        finally
        {
            await worker.DisposeAsync();
        }

        Assert.Equal(1, await CountAsync(
            "SELECT COUNT(*) FROM jobs WHERE type = N'file-verdict-publish' AND payload LIKE N'%' + @m + N'%'",
            ct,
            new SqlParameter("@m", Guid.Parse(ack.Id).ToString("N"))));
        ChatMessage shown = await ShownUntilAsync(bobWs, ack.Id, static a => a.State == AttachmentState.Clean, ct);
        Assert.True(shown.Rev >= 1);
    }

    /// <summary>
    /// A node announcing level 3 beside one announcing level 4 on the same database: the file sent through the level-4
    /// node is read whole (kind, attachments, state) from the level-3 node's history and downloaded there; the level-3
    /// node's Welcome announces no M4 field. The level gates the announcement only.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_level_3_node_beside_a_level_4_node_serves_the_same_file_message()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = cts.Token;
        await using Node level4 = await Node.StartAsync(fixture, _share, NodeFeatureLevel.M4, "all", proof: true, ct: ct);
        await using Node level3 = await Node.StartAsync(fixture, _share, NodeFeatureLevel.M3, "api", proof: false, ct: ct);
        (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-levels-", ct);
        using HttpClient aliceHttp = await level4.HttpAsync(alice, ct);
        using HttpClient bobOn3 = await level3.HttpAsync(bob, ct);
        await using Reader aliceWs = await level4.ConnectAsync(alice, ct);
        await using Reader bobWs3 = await level3.ConnectAsync(bob, ct);
        Welcome welcome3 = level3.LastWelcome!;

        byte[] content = UploadClient.Content(30_000, seed: 8);
        Guid file = await UploadAsync(aliceHttp, conversation, content, "liste.pdf", "application/pdf", ct);
        Ack ack = await SendAsync(aliceWs, conversation, "bak", [file], ct);
        await ShownUntilAsync(aliceWs, ack.Id, static a => a.State == AttachmentState.Clean, ct);

        Assert.Equal((3u, 0u), (welcome3.FeatureLevel, welcome3.Limits.MaxFileBytes));
        (int historyStatus, byte[] history) = await GetAsync(bobOn3, $"/api/v1/conversations/{conversation:D}/messages", ct);
        Assert.Equal(200, historyStatus);
        using JsonDocument page = JsonDocument.Parse(history);
        JsonElement message = page.RootElement.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("id").GetString() == ack.Id);
        Assert.Equal("MESSAGE_KIND_FILE", message.GetProperty("kind").GetString());
        JsonElement attachment = Assert.Single(message.GetProperty("attachments").EnumerateArray().ToArray());
        Assert.Equal(("ATTACHMENT_STATE_CLEAN", "liste.pdf"), (attachment.GetProperty("state").GetString(), attachment.GetProperty("name").GetString()));
        (int downloadStatus, byte[] downloaded) = await GetAsync(bobOn3, $"/api/v1/conversations/{conversation:D}/attachments/{file:D}", ct);
        Assert.Equal(200, downloadStatus);
        Assert.Equal(content, downloaded);
        Assert.True(bobWs3.Client.Socket.State == WebSocketState.Open);
    }

    /// <summary>
    /// Diagnostic numbers (section C3), not a criterion: one 100 MiB file from its first part to "clean" on the reading
    /// client, by phase, on one api,worker node over loopback HTTP with a local folder as the share and the fake scanner (its
    /// verdict is fake, it reads the real buffer). Run with <c>YANKI_FILES_MEASURE=1</c>.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Measure_one_100_MiB_file_from_the_first_part_to_clean()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("YANKI_FILES_MEASURE"), "1", StringComparison.Ordinal))
        {
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        CancellationToken ct = cts.Token;
        await using Node node = await Node.StartAsync(fixture, _share, NodeFeatureLevel.M4, "api,worker", proof: true, ct: ct);
        (Guid conversation, Guid alice, Guid bob) = await GroupAsync("path-measure-", ct);
        using HttpClient aliceHttp = await node.HttpAsync(alice, ct);
        await using Reader aliceWs = await node.ConnectAsync(alice, ct);
        await using Reader bobWs = await node.ConnectAsync(bob, ct);

        byte[] content = UploadClient.Content(100 * 1024 * 1024, seed: 9);
        Guid file = await UploadClient.OpenFileAsync(aliceHttp, conversation, content.Length, "buyuk.bin", "application/octet-stream");
        int parts = (content.Length + FileContract.PartBytes - 1) / FileContract.PartBytes;
        var clock = Stopwatch.StartNew();
        for (int part = 1; part <= parts; part++)
        {
            UploadClient.Answer put = await UploadClient.PutPartAsync(aliceHttp, file, part, UploadClient.Part(content, part), cancellationToken: ct);
            Assert.Equal(204, put.Status);
        }

        TimeSpan partsDone = clock.Elapsed;
        Assert.Equal(200, (await UploadClient.CompleteAsync(aliceHttp, file)).Status);
        TimeSpan completed = clock.Elapsed;
        Ack sent = await SendAsync(aliceWs, conversation, string.Empty, [file], ct);
        TimeSpan acked = clock.Elapsed;
        await ShownUntilAsync(bobWs, sent.Id, static a => a.State == AttachmentState.Clean, ct);
        TimeSpan clean = clock.Elapsed;

        double ms(TimeSpan t) => Math.Round(t.TotalMilliseconds, 1);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"parts {parts} x 8 MiB: {ms(partsDone)} ms; complete: {ms(completed - partsDone)} ms; send+ack: {ms(acked - completed)} ms; " +
            $"ack to clean on the reader (job claim, read, hash, scan, verdict, publication): {ms(clean - acked)} ms; total {ms(clean)} ms"));
    }

    /// <summary>
    /// Uploads a file and returns its id. With <paramref name="share"/> its calls are tried again on 503
    /// (<see cref="OnHealthyShareAsync"/>); without it each call has one attempt.
    /// </summary>
    private static async Task<Guid> UploadAsync(
        HttpClient http, Guid conversation, byte[] content, string name, string mediaType, CancellationToken ct, IFileShareStatus? share = null)
    {
        Guid id = await OpenUploadAsync(http, conversation, content.Length, name, mediaType, share, ct);
        int parts = (content.Length + FileContract.PartBytes - 1) / FileContract.PartBytes;
        for (int part = 1; part <= parts; part++)
        {
            int number = part;
            UploadClient.Answer put = await OnHealthyShareAsync(
                share, () => UploadClient.PutPartAsync(http, id, number, UploadClient.Part(content, number), cancellationToken: ct), ct);
            Assert.True(put.Status == 204, $"part {part}: {put.Status} {put.Body}");
        }

        UploadClient.Answer complete = await OnHealthyShareAsync(share, () => UploadClient.CompleteAsync(http, id), ct);
        Assert.True(complete.Status == 200, $"complete: {complete.Status} {complete.Body}");
        return id;
    }

    private static async Task<Guid> OpenUploadAsync(
        HttpClient http, Guid conversation, long size, string name, string mediaType, IFileShareStatus? share, CancellationToken ct)
    {
        UploadClient.Answer answer = await OnHealthyShareAsync(
            share,
            () => UploadClient.OpenAsync(http, new { conversationId = conversation, name, mediaType, size = size.ToString(CultureInfo.InvariantCulture) }),
            ct);
        Assert.True(answer.Status == 201, $"open: {answer.Status} {answer.Body}");
        return answer.Upload.GetProperty("id").GetGuid();
    }

    /// <summary>
    /// A file request on a share that is meant to work, on a node whose short share limit runs on the real clock: a 503 is
    /// tried again once the node says the share is available, at most <see cref="HealthyShareAttempts"/> times in all, each
    /// retry written to stderr (as <see cref="ShareSilenceTests"/> does). The last answer is returned whatever it is, so a
    /// node that keeps answering 503 fails its assertion. Without <paramref name="share"/> there is one attempt.
    /// </summary>
    private static async Task<UploadClient.Answer> OnHealthyShareAsync(IFileShareStatus? share, Func<Task<UploadClient.Answer>> send, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            UploadClient.Answer answer = await send();
            if (share is null || answer.Status != 503 || attempt == HealthyShareAttempts)
            {
                return answer;
            }

            await Console.Error.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow:O} WARNING: FilePathTests, before the hang: a file request answered 503 (attempt {attempt} of at most {HealthyShareAttempts}), tried again"));
            await WaitAsync(() => Task.FromResult(share.State == FileShareState.Available), ct);
        }
    }

    private const int HealthyShareAttempts = 3;

    private static async Task<Guid> UploadThumbnailAsync(HttpClient http, Guid file, byte[] content, CancellationToken ct)
    {
        UploadClient.Answer open = await UploadClient.OpenAsync(
            http, new { previewOf = file.ToString("D"), mediaType = "image/png", size = content.Length.ToString(CultureInfo.InvariantCulture) });
        Assert.True(open.Status == 201, $"thumbnail open: {open.Status} {open.Body}");
        Guid id = open.Upload.GetProperty("id").GetGuid();
        Assert.Equal(204, (await UploadClient.PutPartAsync(http, id, 1, content, cancellationToken: ct)).Status);
        UploadClient.Answer complete = await UploadClient.CompleteAsync(http, id);
        Assert.True(complete.Status == 200, $"thumbnail complete: {complete.Status} {complete.Body}");
        return id;
    }

    private static async Task<Ack> SendAsync(Reader reader, Guid conversation, string body, Guid[] attachments, CancellationToken ct)
    {
        string rid = Guid.NewGuid().ToString("D");
        var send = new SendMessage { ConversationId = conversation.ToString("D"), ClientMsgId = Guid.NewGuid().ToString("D"), Body = body };
        send.AttachmentIds.AddRange(attachments.Select(static a => a.ToString("D")));
        await reader.Client.SendAsync(new ClientFrame { Rid = rid, SendMessage = send }, ct);
        return await AnswerAsync(reader, rid, ct);
    }

    private static async Task<Ack> AnswerAsync(Reader reader, string rid, CancellationToken ct)
    {
        ServerFrame frame = await reader.TakeAsync(
            f => (f.BodyCase == ServerFrame.BodyOneofCase.Ack && f.Ack.Rid == rid) || (f.BodyCase == ServerFrame.BodyOneofCase.Error && f.Error.Rid == rid),
            ct);
        Assert.False(frame.BodyCase == ServerFrame.BodyOneofCase.Error, $"error {frame.Error?.Code}");
        return frame.Ack;
    }

    private static Task<ServerFrame> NextAsync(Reader reader, ServerFrame.BodyOneofCase body, CancellationToken ct) =>
        reader.TakeAsync(f => f.BodyCase == body, ct);

    /// <summary>
    /// Message <paramref name="messageId"/> as this reader has it once its single attachment satisfies
    /// <paramref name="done"/>: the state it was delivered with (its <c>MessageAppended</c>, or <paramref name="delivered"/>
    /// when the test took that frame already) or a later <c>MessageChanged</c>, the highest rev holding (the clients' rev
    /// rule). Both are needed: a check that ends before the send leaves no change to wait for, the delivered message carries
    /// its state (docs/protocol.md, send step 10; "Tarama sonucunun yazımı").
    /// </summary>
    private static async Task<ChatMessage> ShownUntilAsync(
        Reader reader, string messageId, Func<Attachment, bool> done, CancellationToken ct, ChatMessage? delivered = null)
    {
        ChatMessage? current = delivered;
        while (current is null || current.Attachments.Count != 1 || !done(current.Attachments[0]))
        {
            ServerFrame frame = await reader.TakeAsync(f => MessageOf(f)?.Id == messageId, ct);
            ChatMessage message = MessageOf(frame)!;
            if (current is null || message.Rev >= current.Rev)
            {
                current = message;
            }
        }

        return current;
    }

    private static ChatMessage? MessageOf(ServerFrame frame) => frame.BodyCase switch
    {
        ServerFrame.BodyOneofCase.MessageAppended => frame.MessageAppended.Message,
        ServerFrame.BodyOneofCase.MessageChanged => frame.MessageChanged.Message,
        _ => null,
    };

    /// <summary>A completed file's key (what the file check asks the share about first).</summary>
    private static bool IsFinalKey(string key) => key.StartsWith(BlobKeys.FinalPrefix, StringComparison.Ordinal);

    private static async Task<(int Status, byte[] Body)> GetAsync(HttpClient http, string path, CancellationToken ct)
    {
        using HttpResponseMessage response = await http.GetAsync(new Uri(path, UriKind.Relative), ct);
        return ((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(ct));
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        while (!await condition())
        {
            await Task.Delay(100, ct);
        }
    }

    private async Task<(Guid Conversation, Guid Alice, Guid Bob)> GroupAsync(string prefix, CancellationToken ct)
    {
        Guid[] users = await fixture.CreateUsersAsync(2, prefix, ct);
        GroupCreateResult created = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), [users[1]], "dosyalar"), ct);
        return (created.Conversation!.Id, users[0], users[1]);
    }

    private Task<int> SetUnscannedDownloadAsync(bool allowed, CancellationToken ct) =>
        CountAsync(
            "MERGE file_policy AS p USING (SELECT 1 AS id) AS s ON p.id = s.id " +
            "WHEN NOT MATCHED THEN INSERT (id, max_file_bytes, blocked_extensions, allow_unscanned_download, updated_at) VALUES (1, 104857600, 'exe', @a, SYSUTCDATETIME()) " +
            "WHEN MATCHED THEN UPDATE SET allow_unscanned_download = @a; SELECT 0;",
            ct,
            new SqlParameter("@a", allowed));

    private async Task<byte[]?> ShaAsync(Guid id, CancellationToken ct) =>
        await fixture.ScalarAsync<byte[]>("SELECT sha256 FROM attachments WHERE id = @a", ct, Id("@a", id));

    private async Task<int> CountAsync(string sql, CancellationToken ct, params SqlParameter[] parameters) =>
        await fixture.ScalarAsync<int>(sql, ct, parameters);

    /// <summary>This process's Windows identity, as the service records it (<c>DOMAIN\name</c>).</summary>
    private static string ProcessIdentityName()
    {
        if (!OperatingSystem.IsWindows())
        {
            return $@"{Environment.UserDomainName}\{Environment.UserName}";
        }

        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.Name;
    }

    private static SqlParameter Id(string name, Guid id) => new(name, System.Data.SqlDbType.Binary, 16) { Value = MessageIdStorage.ToBytes(id) };

    /// <summary>The fake scanner: "harmful" when the buffer holds <see cref="Marker"/>, otherwise no detection.</summary>
    private sealed class FakeScanner : IMalwareScanner
    {
        public static readonly ScannerProvider Provider = new("{00000000-0000-0000-0000-0000000000AA} Fake provider", "1.0.0.0 fake.dll");

        public ScannerProvider? ReadProvider() => Provider;

        public ScanResult Scan(ScanBuffer buffer, string contentName)
        {
            byte[] block = new byte[1 << 20];
            long overlap = Marker.Length - 1;
            for (long offset = 0; offset < buffer.Length; offset += block.Length - overlap)
            {
                int count = (int)Math.Min(block.Length, buffer.Length - offset);
                buffer.Read(offset, block, 0, count);
                if (block.AsSpan(0, count).IndexOf(Marker) >= 0)
                {
                    return new ScanResult(ScanVerdict.Malware, 0, AmsiResults.Detected);
                }

                if (offset + count >= buffer.Length)
                {
                    break;
                }
            }

            return new ScanResult(ScanVerdict.NoDetection, 0, AmsiResults.NotDetected);
        }
    }

    private sealed class FakeSample : IScannerTestSample
    {
        public byte[] CreateBytes() => (byte[])Marker.Clone();
    }

    /// <summary>One node of the real composition root on the fixture's database and the test's share, with the fake scanner.</summary>
    private sealed class Node : IAsyncDisposable
    {
        private readonly string _directory;

        private Node(WebApplication app, string directory)
        {
            App = app;
            _directory = directory;
        }

        public WebApplication App { get; }

        public Welcome? LastWelcome { get; private set; }

        public static Task<Node> StartAsync(
            YankiDatabaseFixture fixture, string share, int level, string roles, bool proof, CancellationToken ct, params string[] settings) =>
            StartAsync(fixture, share, level, roles, proof, services: null, ct, settings);

        /// <summary>As above, with <paramref name="services"/> registered before the modules (their TryAdd keeps them).</summary>
        public static async Task<Node> StartAsync(
            YankiDatabaseFixture fixture,
            string share,
            int level,
            string roles,
            bool proof,
            Action<IServiceCollection>? services,
            CancellationToken ct,
            params string[] settings)
        {
            Directory.CreateDirectory(share);
            string directory = Path.Combine(Path.GetTempPath(), "yanki-tests", "path-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var arguments = new HostStartupArguments(
                ConfigFile: null,
                Roles: roles,
                Urls: ["http://127.0.0.1:0"],
                Settings:
                [
                    $"Yanki:Database:ConnectionString={fixture.ConnectionString}",
                    "Yanki:Database:MigrateOnStartup=false",
                    "Yanki:Database:CommandTimeoutSeconds=30",
                    $"Yanki:Node:Id=path-{Guid.NewGuid().ToString("N")[..8]}",
                    $"Yanki:Files:ShareUnc={share}",
                    "Yanki:Server:AllowInsecureHttp=true",
                    "Yanki:Server:Certificate:Source=DevCert",
                    "Yanki:Server:DrainSeconds=0",
                    "Yanki:Realtime:AllowDevTokens=false",
                    "Yanki:Logging:Console=false",
                    "Yanki:Logging:EventLog=false",
                    "Yanki:Logging:MinimumLevel=Warning",
                    $"Yanki:Logging:Directory={Path.Combine(directory, "logs")}",
                    $"Yanki:Search:IndexDirectory={Path.Combine(directory, "search")}",
                    .. settings,
                ],
                HostSettings: ["--environment", "Production"])
            {
                DataDirectory = directory,
            };

            WebApplicationBuilder builder = YankiHostFactory.CreateBuilder(arguments);

            // Before the modules: their TryAdd keeps these (no AMSI call, no test string).
            builder.Services.AddSingleton<IMalwareScanner, FakeScanner>();
            builder.Services.AddSingleton<IScannerTestSample, FakeSample>();
            services?.Invoke(builder.Services);
            Modules.AddModules(builder);
            FeatureLevelTestHost.UseFeatureLevel(builder.Services, level);
            builder.Services.AddHostedService<DrainHostedService>();

            WebApplication app = builder.Build();
            YankiHostFactory.ValidateStartup(app);
            YankiHostFactory.ConfigureApplication(app);
            Modules.MapModules(app);
            try
            {
                if (proof)
                {
                    // What `yanki doctor --prove-scanner` does, with the fake sample at the end of a buffer of the file limit.
                    ProofAttempt attempt = await app.Services.GetRequiredService<ScannerProofAction>().RunAsync(ct);
                    Assert.True(attempt.Detected, attempt.Message);
                }

                await app.StartAsync(ct);
            }
            catch
            {
                await app.DisposeAsync();
                RoleHost.DeleteDataDirectory(directory);
                throw;
            }

            return new Node(app, directory);
        }

        public async Task<string> TokenAsync(Guid userId, CancellationToken ct) =>
            (await App.Services.GetRequiredService<ISessionIssuer>().IssueAsync(
                new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null), ct)).Token;

        public async Task<HttpClient> HttpAsync(Guid userId, CancellationToken ct)
        {
            var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(App), Timeout = TimeSpan.FromSeconds(120) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(userId, ct));
            return client;
        }

        public async Task<Reader> ConnectAsync(Guid userId, CancellationToken ct)
        {
            string token = await TokenAsync(userId, ct);
            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(RoleHost.ClientAddress(App)) { Scheme = "ws", Path = "/ws" }.Uri, ct);
            var client = new RealtimeTestClient(socket);
            LastWelcome = await client.HandshakeAsync(token, ct);
            return new Reader(client);
        }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync(CancellationToken.None);
            await App.DisposeAsync();
            RoleHost.DeleteDataDirectory(_directory);
        }
    }

    /// <summary>
    /// One connection as the test reads it: a frame read while looking for another is kept, in arrival order, for a later
    /// look instead of being dropped (the sender's own <c>MessageAppended</c> may come before its <c>Ack</c>).
    /// </summary>
    private sealed class Reader(RealtimeTestClient client) : IAsyncDisposable
    {
        private readonly List<ServerFrame> _kept = [];

        public RealtimeTestClient Client => client;

        /// <summary>The first frame, kept or new, that <paramref name="match"/> selects.</summary>
        public async Task<ServerFrame> TakeAsync(Func<ServerFrame, bool> match, CancellationToken ct)
        {
            int index = _kept.FindIndex(f => match(f));
            if (index >= 0)
            {
                ServerFrame kept = _kept[index];
                _kept.RemoveAt(index);
                return kept;
            }

            while (true)
            {
                ServerFrame frame = await client.ExpectFrameAsync(ct);
                if (match(frame))
                {
                    return frame;
                }

                _kept.Add(frame);
            }
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
