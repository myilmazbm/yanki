using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Data.FileDownloads;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;
using Yanki.Server.Endpoints.Files;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// The download and the preview (docs/protocol.md "İndirme ve önizleme (T11)", M4 exit criterion 4) through the real host,
/// the real SQL read and a share in a temporary folder. Rows are seeded directly (the upload, the send and the scan are
/// other packages'); every refusal of the protocol is pinned once and compared with its look-alike: status, body and every
/// header but <c>Date</c>.
/// </summary>
public sealed class FileDownloadTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private const string NotFound = """{"title":"Not Found","status":404,"code":"not_found"}""";
    private const string FileUnavailable = """{"title":"Conflict","status":409,"code":"file_unavailable"}""";
    private const string Unavailable = """{"title":"Service Unavailable","status":503,"code":"unavailable"}""";

    private readonly string _share = Path.Combine(Path.GetTempPath(), "yanki-download-" + Guid.NewGuid().ToString("N"));
    private long _seq;

    [RequiresSqlServerFact]
    public async Task A_member_gets_the_file_with_the_protocols_headers_and_ranges()
    {
        using Scenario s = await ScenarioAsync();
        byte[] bytes = RandomNumberGenerator.GetBytes(1_000);
        const string name = "rapor \"son\"\\;çay\r.pdf";
        Guid file = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean, name: name, mediaType: "application/pdf");
        byte[] thumbnail = RandomNumberGenerator.GetBytes(300);
        await AddThumbnailAsync(s, file, s.AliceId, thumbnail, ScanStatus.Clean, "image/webp");
        string etag = "\"" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + "\"";

        Answer whole = await GetAsync(s.Bob, Url(s, file));
        Assert.Equal(200, whole.Status);
        Assert.Equal(bytes, whole.Bytes);
        Assert.Equal("application/pdf", whole.Header("Content-Type"));
        Assert.Equal(
            "attachment; filename=\"rapor _son____ay_.pdf\"; filename*=UTF-8''rapor%20%22son%22%5C%3B%C3%A7ay%0D.pdf",
            whole.Header("Content-Disposition"));
        Assert.Equal(etag, whole.Header("ETag"));
        Assert.Equal("bytes", whole.Header("Accept-Ranges"));
        Assert.Equal("nosniff", whole.Header("X-Content-Type-Options"));
        Assert.Equal("private, max-age=31536000, immutable", whole.Header("Cache-Control"));

        // Range (RFC 9110): one range is 206; an unsatisfiable one 416 with the size; several are ignored; If-Range by ETag.
        Answer part = await GetAsync(s.Bob, Url(s, file), ("Range", "bytes=10-19"));
        Assert.Equal((206, "bytes 10-19/1000"), (part.Status, part.Header("Content-Range")));
        Assert.Equal(bytes[10..20], part.Bytes);
        Answer beyond = await GetAsync(s.Bob, Url(s, file), ("Range", "bytes=1000-"));
        Assert.Equal((416, "bytes */1000"), (beyond.Status, beyond.Header("Content-Range")));
        Assert.Equal(200, (await GetAsync(s.Bob, Url(s, file), ("Range", "bytes=0-1,5-6"))).Status);
        Assert.Equal(206, (await GetAsync(s.Bob, Url(s, file), ("Range", "bytes=0-1"), ("If-Range", etag))).Status);
        Assert.Equal(200, (await GetAsync(s.Bob, Url(s, file), ("Range", "bytes=0-1"), ("If-Range", "\"other\""))).Status);

        // A stored type off the allow-list goes out as octet-stream, still as an attachment.
        Guid html = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean, name: "a.html", mediaType: "text/html");
        Answer htmlAnswer = await GetAsync(s.Bob, Url(s, html));
        Assert.Equal(("application/octet-stream", "attachment; filename=\"a.html\"; filename*=UTF-8''a.html"), (htmlAnswer.Header("Content-Type"), htmlAnswer.Header("Content-Disposition")));

        // The preview: the thumbnail, inline, with its own type and digest.
        Answer preview = await GetAsync(s.Bob, Url(s, file) + "/preview");
        Assert.Equal((200, "image/webp", "inline"), (preview.Status, preview.Header("Content-Type"), preview.Header("Content-Disposition")));
        Assert.Equal(thumbnail, preview.Bytes);
        Assert.Equal("\"" + Convert.ToHexStringLower(SHA256.HashData(thumbnail)) + "\"", preview.Header("ETag"));
    }

    [RequiresSqlServerFact]
    public async Task Every_refusal_looks_like_its_look_alike_and_nothing_of_a_refused_file_leaves()
    {
        using Scenario s = await ScenarioAsync();
        byte[] bytes = RandomNumberGenerator.GetBytes(64);

        // The 404s: the reference is an id that exists nowhere, in a conversation that exists nowhere.
        Answer nowhere = await GetAsync(s.Bob, $"/api/v1/conversations/{Guid.NewGuid()}/attachments/{UuidV7.Shared.Next()}");
        Assert.Equal((404, NotFound), (nowhere.Status, nowhere.Text));
        Assert.Equal(nowhere, await GetAsync(s.Bob, "/api/v1/conversations/not-an-id/attachments/x"));

        Guid clean = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        await AddThumbnailAsync(s, clean, s.AliceId, bytes, ScanStatus.Clean, "image/png");
        Assert.Equal(nowhere, await GetAsync(s.Outsider, Url(s, clean)));                              // not a member
        Assert.Equal(nowhere, await GetAsync(s.Outsider, Url(s, clean) + "/preview"));
        Assert.Equal(nowhere, await GetAsync(s.Bob, $"/api/v1/conversations/{s.Other}/attachments/{clean}")); // another conversation of his

        Guid early = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        await AddThumbnailAsync(s, early, s.AliceId, bytes, ScanStatus.Clean, "image/png");
        await AddMemberAsync(s.Conversation, s.Late, visibleFromSeq: _seq + 1);
        Assert.Equal(200, (await GetAsync(s.Bob, Url(s, early))).Status);
        Assert.Equal(200, (await GetAsync(s.Bob, Url(s, early) + "/preview")).Status);
        Assert.Equal(nowhere, await GetAsync(s.Client(s.Late), Url(s, early)));                                  // below the bound
        Assert.Equal(nowhere, await GetAsync(s.Client(s.Late), Url(s, early) + "/preview"));
        Assert.Equal(200, (await GetAsync(s.Client(s.Late), Url(s, await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean)))).Status);

        Guid deleted = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean, messageDeleted: true);
        await AddThumbnailAsync(s, deleted, s.AliceId, bytes, ScanStatus.Clean, "image/png");
        Assert.Equal(nowhere, await GetAsync(s.Alice, Url(s, deleted)));                               // message deleted
        Assert.Equal(nowhere, await GetAsync(s.Bob, Url(s, deleted)));
        Assert.Equal(nowhere, await GetAsync(s.Alice, Url(s, deleted) + "/preview"));
        Assert.Equal(nowhere, await GetAsync(s.Bob, Url(s, deleted) + "/preview"));

        Guid unbound = await AddFileAsync(s, s.BobId, bytes, ScanStatus.Clean, bound: false);
        Assert.Equal(nowhere, await GetAsync(s.Alice, Url(s, unbound)));                               // never bound
        Assert.Equal(nowhere, await GetAsync(s.Bob, Url(s, unbound)));                                 // not even to its uploader

        // The preview's own 404: a clean file whose thumbnail is still being scanned.
        Guid pendingThumbnail = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        await AddThumbnailAsync(s, pendingThumbnail, s.AliceId, bytes, ScanStatus.Pending, "image/png");
        Assert.Equal(200, (await GetAsync(s.Bob, Url(s, pendingThumbnail))).Status);
        Assert.Equal(nowhere, await GetAsync(s.Bob, Url(s, pendingThumbnail) + "/preview"));

        // The 409s: every state that does not let the file out answers the same, to everyone in the conversation,
        // the sender included; Range and If-Range change nothing.
        Guid harmful = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Infected, contentDeleted: true);
        Answer refused = await GetAsync(s.Alice, Url(s, harmful));
        Assert.Equal((409, FileUnavailable), (refused.Status, refused.Text));
        Assert.Equal(refused, await GetAsync(s.Bob, Url(s, harmful), ("Range", "bytes=0-0")));
        Assert.Equal(nowhere, await GetAsync(s.Alice, Url(s, harmful) + "/preview"));
        Assert.Equal(nowhere, await GetAsync(s.Outsider, Url(s, harmful)));

        Guid harmfulStillThere = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Infected);
        Assert.Equal(refused, await GetAsync(s.Alice, Url(s, harmfulStillThere)));
        Assert.Equal(refused, await GetAsync(s.Bob, Url(s, await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Failed))));
        Assert.Equal(refused, await GetAsync(s.Bob, Url(s, await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Pending))));

        // Content already removed under a row that says clean (the operator's fault): 409, never a 200 with nothing.
        Guid gone = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        File.Delete(Path.Combine(_share, BlobKeys.Final(gone)));
        Assert.Equal(refused, await GetAsync(s.Bob, Url(s, gone)));

        // The same fault on a thumbnail: the preview has no 409 in the contract, so it is the "no preview" 404.
        Guid thumbnailGone = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        File.Delete(Path.Combine(_share, BlobKeys.Final(await AddThumbnailAsync(s, thumbnailGone, s.AliceId, bytes, ScanStatus.Clean, "image/png"))));
        Assert.Equal(nowhere, await GetAsync(s.Bob, Url(s, thumbnailGone) + "/preview"));

        // Not scanned (K5): refused while the policy says no, served once it says yes (the policy is read per request
        // through the reader's cache; the admin write invalidates it on its node, as here). The policy row is shared by
        // the class's tests: it is turned off again whatever happens here.
        Guid notScanned = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Skipped);
        Assert.Equal(refused, await GetAsync(s.Bob, Url(s, notScanned)));
        try
        {
            await SetUnscannedDownloadAsync(s, allowed: true);
            Answer served = await GetAsync(s.Bob, Url(s, notScanned));
            Assert.Equal(200, served.Status);
            Assert.Equal(bytes, served.Bytes);
            Assert.Equal(refused, await GetAsync(s.Bob, Url(s, harmfulStillThere)));
        }
        finally
        {
            await SetUnscannedDownloadAsync(s, allowed: false);
        }

        Assert.Equal(refused, await GetAsync(s.Bob, Url(s, notScanned)));
    }

    [RequiresSqlServerFact]
    public async Task A_stored_file_or_thumbnail_the_file_system_refuses_ends_harmful_and_answers_as_harmful()
    {
        // m4-files-av (d) 1: the server's real-time protection refuses the stored object at the open (a definition
        // update after the file was called clean). The file ends harmful by the documented path; the answer is the
        // harmful file's (409 file_unavailable) and the preview's (404), not 503.
        using Scenario s = await ScenarioAsync();
        byte[] bytes = RandomNumberGenerator.GetBytes(200);
        Guid file = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        Guid other = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        Guid thumbnail = await AddThumbnailAsync(s, other, s.AliceId, RandomNumberGenerator.GetBytes(100), ScanStatus.Clean, "image/png");
        s.Faults.Fault = (op, key) => op == FaultBlobStore.Ops.Read && (key == BlobKeys.Final(file) || key == BlobKeys.Final(thumbnail))
            ? new BlobInfectedException("refused")
            : null;

        Assert.Equal((409, FileUnavailable), Pair(await GetAsync(s.Bob, Url(s, file))));
        Assert.Equal((404, NotFound), Pair(await GetAsync(s.Bob, Url(s, other) + "/preview")));
        s.Faults.Fault = null;

        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NOT NULL",
            CancellationToken.None,
            new SqlParameter("@id", MessageIdStorage.ToBytes(file))));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2",
            CancellationToken.None,
            new SqlParameter("@id", MessageIdStorage.ToBytes(thumbnail))));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 1 AND has_preview = 0",
            CancellationToken.None,
            new SqlParameter("@id", MessageIdStorage.ToBytes(other))));
        Assert.False(File.Exists(Path.Combine(_share, BlobKeys.Final(file))));
        Assert.Equal(2, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = N'file.harmful' AND target_id IN (@a, @b) AND data LIKE N'%\"cause\":\"file-system\"%'",
            CancellationToken.None,
            new SqlParameter("@a", file.ToString("D")),
            new SqlParameter("@b", thumbnail.ToString("D"))));

        // ... and from now on every member gets the harmful file's answer from SQL, before the share is touched.
        Assert.Equal((409, FileUnavailable), Pair(await GetAsync(s.Bob, Url(s, file))));
    }

    [RequiresSqlServerFact]
    public async Task A_send_the_file_system_refuses_after_it_began_ends_the_file_harmful_and_is_cut()
    {
        // The lead's decision 4 on m4-files-av: the object opened, the response started, then a read is refused as infected
        // (ERROR_VIRUS_INFECTED as the raw stream raises it, through the store seam; no virus test text). The file ends
        // harmful by the same path as everywhere else and the response is cut: the client never gets a whole-looking file.
        using Scenario s = await ScenarioAsync(watchAborts: true);
        byte[] bytes = RandomNumberGenerator.GetBytes(512 * 1024);
        Guid file = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        s.Faults.ReadFaultAfterBytes = 192 * 1024;
        s.Faults.ReadFault = key => key == BlobKeys.Final(file) ? new IOException("refused", unchecked((int)0x800700E1)) : null;

        using (HttpResponseMessage response = await s.Bob.GetAsync(new Uri(Url(s, file), UriKind.Relative), HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(200, (int)response.StatusCode);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using Stream body = await response.Content.ReadAsStreamAsync(CancellationToken.None);
                await body.CopyToAsync(Stream.Null, CancellationToken.None);
            });
        }

        // Cut by the server itself (the client's failed read alone does not show it: a rethrow fails it too).
        Assert.Equal(new[] { true }, await s.SendsAbortedAsync(1));
        s.Faults.ReadFault = null;
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @id AND scan_status = 2 AND content_deleted_at IS NOT NULL",
            CancellationToken.None,
            new SqlParameter("@id", MessageIdStorage.ToBytes(file))));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = N'file.harmful' AND target_id = @t AND data LIKE N'%\"cause\":\"file-system\"%' AND data LIKE N'%\"site\":\"download\"%'",
            CancellationToken.None,
            new SqlParameter("@t", file.ToString("D"))));
        Assert.False(File.Exists(Path.Combine(_share, BlobKeys.Final(file))));

        // The next request is refused from SQL.
        Assert.Equal((409, FileUnavailable), Pair(await GetAsync(s.Bob, Url(s, file))));
    }

    [RequiresSqlServerFact]
    public async Task A_refused_send_is_cut_even_when_ending_the_file_fails()
    {
        // The same refusal, but ending the file harmful fails on the way (here the content's delete throws what no path
        // expects; SQL going away would do the same): the response is still cut, so the shortened body never looks whole.
        using Scenario s = await ScenarioAsync(watchAborts: true);
        byte[] bytes = RandomNumberGenerator.GetBytes(512 * 1024);
        Guid file = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        s.Faults.ReadFaultAfterBytes = 192 * 1024;
        s.Faults.ReadFault = key => key == BlobKeys.Final(file) ? new IOException("refused", unchecked((int)0x800700E1)) : null;
        s.Faults.Fault = (op, key) => op == FaultBlobStore.Ops.Delete && key == BlobKeys.Final(file) ? new InvalidOperationException("ending failed") : null;

        using (HttpResponseMessage response = await s.Bob.GetAsync(new Uri(Url(s, file), UriKind.Relative), HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(200, (int)response.StatusCode);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using Stream body = await response.Content.ReadAsStreamAsync(CancellationToken.None);
                await body.CopyToAsync(Stream.Null, CancellationToken.None);
            });
        }

        Assert.Equal(new[] { true }, await s.SendsAbortedAsync(1));
        s.Faults.ReadFault = null;
        s.Faults.Fault = null;
    }

    [RequiresSqlServerFact]
    public async Task A_share_that_is_down_answers_503_only_after_the_404s_and_409s()
    {
        using Scenario s = await ScenarioAsync();
        byte[] bytes = RandomNumberGenerator.GetBytes(64);
        Guid clean = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Clean);
        await AddThumbnailAsync(s, clean, s.AliceId, bytes, ScanStatus.Clean, "image/png");
        Guid harmful = await AddFileAsync(s, s.AliceId, bytes, ScanStatus.Infected);

        // An object another handle holds without sharing (the share's sharing violation): 503, not a 500.
        await using (new FileStream(Path.Combine(_share, BlobKeys.Final(clean)), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal((503, Unavailable), Pair(await GetAsync(s.Bob, Url(s, clean))));
        }

        s.Status.ReportUnavailable();

        Assert.Equal((503, Unavailable), Pair(await GetAsync(s.Bob, Url(s, clean))));
        Assert.Equal((503, Unavailable), Pair(await GetAsync(s.Bob, Url(s, clean) + "/preview")));
        Assert.Equal((404, NotFound), Pair(await GetAsync(s.Outsider, Url(s, clean))));
        Assert.Equal((409, FileUnavailable), Pair(await GetAsync(s.Bob, Url(s, harmful))));
    }

    /// <summary>
    /// Diagnostic numbers for the report (docs/m4-plan.md §5): the authorization read's cost, a 100 MiB download's memory
    /// on the host, a ranged read. Runs only with <c>YANKI_MEASURE_DOWNLOAD=1</c>.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Measure_the_download()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("YANKI_MEASURE_DOWNLOAD"), "1", StringComparison.Ordinal))
        {
            return;
        }

        using Scenario s = await ScenarioAsync();
        var reader = new SqlAttachmentDownloadReader(fixture.Resolve<SqlConnectionSource>());
        Guid small = await AddFileAsync(s, s.AliceId, RandomNumberGenerator.GetBytes(64), ScanStatus.Clean);
        await AddThumbnailAsync(s, small, s.AliceId, RandomNumberGenerator.GetBytes(64), ScanStatus.Clean, "image/png");
        Guid missing = UuidV7.Shared.Next();

        foreach ((string what, Func<Task<AttachmentDownloadRow?>> read) in new (string, Func<Task<AttachmentDownloadRow?>>)[]
        {
            ("file, member", () => reader.ReadFileAsync(s.Conversation, small, s.BobId, CancellationToken.None)),
            ("preview, member", () => reader.ReadPreviewAsync(s.Conversation, small, s.BobId, CancellationToken.None)),
            ("file, outsider", () => reader.ReadFileAsync(s.Conversation, small, s.OutsiderId, CancellationToken.None)),
            ("file, member, no such id", () => reader.ReadFileAsync(s.Conversation, missing, s.BobId, CancellationToken.None)),
        })
        {
            for (int i = 0; i < 200; i++)
            {
                await read();
            }

            (long readsBefore, long executionsBefore) = await StatementStatsAsync();
            var micros = new double[2_000];
            for (int i = 0; i < micros.Length; i++)
            {
                long started = Stopwatch.GetTimestamp();
                await read();
                micros[i] = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            }

            (long readsAfter, long executionsAfter) = await StatementStatsAsync();
            Array.Sort(micros);

            // The sums count only while the statements' plans stay cached (the rows of sys.dm_exec_query_stats go with
            // them): executions counted other than the calls made mean the cache dropped a plan during the run, and the
            // difference of the sums is then not a measurement.
            long executions = executionsAfter - executionsBefore;
            string reads = executions == micros.Length
                ? string.Create(CultureInfo.InvariantCulture, $"{(readsAfter - readsBefore) / (double)executions:F1} logical reads per call")
                : string.Create(CultureInfo.InvariantCulture, $"logical reads not measured: the plan cache did not keep the statement's plan for the run ({executions} executions counted, {micros.Length} calls)");
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"read {what}: p50 {micros[1_000]:F0} us, p99 {micros[1_980]:F0} us, max {micros[^1]:F0} us, {reads} (2000 sequential calls, LocalDB, one connection pool)"));
        }

        const int size = 100 * 1024 * 1024;
        byte[] content = new byte[size];
        RandomNumberGenerator.Fill(content);
        Guid big = await AddFileAsync(s, s.AliceId, content, ScanStatus.Clean);
        content = [];
        await MeasureTransferAsync(s, big, rangeHeader: null, "100 MiB whole");
        await MeasureTransferAsync(s, big, "bytes=52428800-53477375", "1 MiB range at 50 MiB");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_share))
            {
                Directory.Delete(_share, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort: a reader handle released a moment late.
        }
    }

    private static (int, string) Pair(Answer answer) => (answer.Status, answer.Text);

    private static string Url(Scenario s, Guid attachment) => $"/api/v1/conversations/{s.Conversation}/attachments/{attachment}";

    private async Task<(long Reads, long Executions)> StatementStatsAsync()
    {
        // Both statements of the reader (they alone name IX_messages_id in a hint), summed: one runs per case. The plan's
        // own database attribute keeps other databases' runs of the same statements on the shared instance out.
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        await using var stats = new SqlCommand(
            """
            SELECT ISNULL(SUM(qs.total_logical_reads), 0), ISNULL(SUM(qs.execution_count), 0)
            FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = N'dbid' AND CONVERT(int, pa.value) = DB_ID()
              AND st.text LIKE '%FORCESEEK (IX_messages_id (id))%' AND st.text NOT LIKE '%dm_exec_query_stats%';
            """,
            connection);
        await using SqlDataReader rows = await stats.ExecuteReaderAsync(CancellationToken.None);
        await rows.ReadAsync(CancellationToken.None);
        return (rows.GetInt64(0), rows.GetInt64(1));
    }

    private async Task MeasureTransferAsync(Scenario s, Guid file, string? rangeHeader, string what)
    {
        for (int round = 0; round < 3; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            long heapBefore = GC.GetTotalMemory(forceFullCollection: false);
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            long privateBefore = process.PrivateMemorySize64;
            long peakHeap = heapBefore;
            long started = Stopwatch.GetTimestamp();

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Url(s, file), UriKind.Relative));
            if (rangeHeader is not null)
            {
                request.Headers.TryAddWithoutValidation("Range", rangeHeader);
            }

            using HttpResponseMessage response = await s.Bob.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
            await using Stream body = await response.Content.ReadAsStreamAsync(CancellationToken.None);
            byte[] buffer = new byte[64 * 1024];
            long received = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, CancellationToken.None)) > 0)
            {
                received += read;
                if ((received & ((8 * 1024 * 1024) - 1)) < read)
                {
                    peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(forceFullCollection: false));
                }
            }

            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            process.Refresh();
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{what} round {round + 1}: status {(int)response.StatusCode}, {received} bytes in {ms:F0} ms; allocated {(GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / 1024.0:F0} KiB (whole process, client and host); managed heap peak +{(peakHeap - heapBefore) / 1024.0 / 1024.0:F1} MiB; private bytes {(process.PrivateMemorySize64 - privateBefore) / 1024.0 / 1024.0:+0.0;-0.0} MiB (in-memory TestServer, local folder share)"));
        }
    }

    /// <param name="watchAborts">
    /// Records, for every request, whether the server had aborted it when its pipeline returned (<see cref="Scenario.SendsAbortedAsync"/>):
    /// an outermost middleware, so the measured download runs without it.
    /// </param>
    private async Task<Scenario> ScenarioAsync(bool watchAborts = false)
    {
        Directory.CreateDirectory(_share);
        Guid[] users = await fixture.CreateUsersAsync(4, "dl-" + Guid.NewGuid().ToString("N")[..6] + "-", CancellationToken.None);
        Guid conversation = await fixture.CreateConversationAsync(CancellationToken.None);
        Guid other = await fixture.CreateConversationAsync(CancellationToken.None);
        await AddMemberAsync(conversation, users[0], 1);
        await AddMemberAsync(conversation, users[1], 1);
        await AddMemberAsync(other, users[1], 1);

        var status = new FileShareStatus();
        var connections = fixture.Resolve<SqlConnectionSource>();
        var policy = new FilePolicyReader(connections, TimeProvider.System);
        var blobs = new FaultBlobStore(new ShareBlobStore(_share, status));
        var services = new DownloadEndpointServices(
            TimeProvider.System,
            NullLogger<DownloadEndpointServices>.Instance,
            connections,
            blobs,
            status,
            policy,
            ContentLossKit.Create(connections, blobs));

        var aborted = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        var factory = new YankiApplicationFactory();
        WebApplicationFactory<Yanki.Server.Program> host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(collection =>
        {
            ChatHostFixture.UseHeaderSessions(collection);
            collection.RemoveAll<DownloadEndpointServices>();
            collection.AddSingleton(services);
            if (watchAborts)
            {
                collection.AddSingleton<IStartupFilter>(new AbortWatch(aborted));
            }
        }));
        return new Scenario(factory, host, status, policy, conversation, other, users[0], users[1], users[2], users[3]) { Faults = blobs, Aborts = aborted };
    }

    private async Task AddMemberAsync(Guid conversation, Guid user, long visibleFromSeq)
    {
        await using AsyncServiceScope scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        db.ConversationMembers.Add(new ConversationMember
        {
            ConversationId = conversation,
            UserId = user,
            Role = ConversationRole.Member,
            VisibleFromSeq = visibleFromSeq,
            JoinedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<Guid> AddFileAsync(
        Scenario s,
        Guid uploader,
        byte[] bytes,
        ScanStatus state,
        string name = "dosya.png",
        string mediaType = "image/png",
        bool bound = true,
        bool messageDeleted = false,
        bool contentDeleted = false)
    {
        Guid id = UuidV7.Shared.Next();
        string key = BlobKeys.Final(id);
        if (!contentDeleted)
        {
            string path = Path.Combine(_share, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, CancellationToken.None);
        }

        await using AsyncServiceScope scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        DateTime now = DateTime.UtcNow;
        Guid? messageId = null;
        if (bound)
        {
            messageId = UuidV7.Shared.Next();
            db.Messages.Add(new Message
            {
                ConversationId = s.Conversation,
                Seq = ++_seq,
                Id = messageId.Value,
                SenderId = uploader,
                Kind = MessageKind.File,
                ClientMsgId = Guid.NewGuid(),
                CreatedAt = now,
                DeletedAt = messageDeleted ? now : null,
            });
        }

        db.Attachments.Add(new Attachment
        {
            Id = id,
            Kind = AttachmentKind.File,
            ConversationId = s.Conversation,
            UploaderId = uploader,
            MessageId = messageId,
            Position = bound ? (byte)0 : null,
            ObjectKey = key,
            StoredAt = now,
            FileName = name,
            MediaType = mediaType,
            SizeBytes = bytes.Length,
            Sha256 = state == ScanStatus.Pending ? null : SHA256.HashData(bytes),
            ScanStatus = state,
            ScannedAt = state == ScanStatus.Pending ? null : now,
            CreatedAt = now,
            ContentDeletedAt = contentDeleted ? now : null,
        });
        await db.SaveChangesAsync(CancellationToken.None);
        return id;
    }

    private async Task<Guid> AddThumbnailAsync(Scenario s, Guid file, Guid uploader, byte[] bytes, ScanStatus state, string mediaType)
    {
        Guid id = UuidV7.Shared.Next();
        string key = BlobKeys.Final(id);
        string path = Path.Combine(_share, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, CancellationToken.None);

        await using AsyncServiceScope scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        DateTime now = DateTime.UtcNow;
        db.Attachments.Add(new Attachment
        {
            Id = id,
            Kind = AttachmentKind.Thumbnail,
            ThumbnailOf = file,
            ConversationId = s.Conversation,
            UploaderId = uploader,
            ObjectKey = key,
            StoredAt = now,
            MediaType = mediaType,
            SizeBytes = bytes.Length,
            Sha256 = SHA256.HashData(bytes),
            ScanStatus = state,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(CancellationToken.None);

        // The scan job's write on the file row (T9): has_preview only for a clean thumbnail.
        await fixture.ScalarAsync<int>(
            "UPDATE attachments SET has_preview = @p WHERE id = @id; SELECT @@ROWCOUNT;",
            CancellationToken.None,
            new SqlParameter("@p", state == ScanStatus.Clean),
            new SqlParameter("@id", MessageIdStorage.ToBytes(file)));
        return id;
    }

    private async Task SetUnscannedDownloadAsync(Scenario s, bool allowed)
    {
        await fixture.ScalarAsync<int>(
            """
            MERGE file_policy AS p USING (SELECT CAST(1 AS tinyint) AS id) AS k ON p.id = k.id
            WHEN MATCHED THEN UPDATE SET allow_unscanned_download = @allowed, updated_at = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (id, max_file_bytes, blocked_extensions, allow_unscanned_download, updated_at)
                VALUES (1, 104857600, 'exe', @allowed, SYSUTCDATETIME());
            SELECT @@ROWCOUNT;
            """,
            CancellationToken.None,
            new SqlParameter("@allowed", allowed));
        s.Policy.Invalidate();
    }

    private static async Task<Answer> GetAsync(HttpClient client, string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        foreach ((string name, string value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using HttpResponseMessage response = await client.SendAsync(request, CancellationToken.None);
        byte[] body = await response.Content.ReadAsByteArrayAsync(CancellationToken.None);
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The raw values, as sent (the typed views reorder Cache-Control's directives, for one).
        foreach (KeyValuePair<string, HeaderStringValues> header in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
        {
            if (!string.Equals(header.Key, "Date", StringComparison.OrdinalIgnoreCase))
            {
                all[header.Key] = string.Join(", ", header.Value);
            }
        }

        return new Answer((int)response.StatusCode, body, string.Join("\n", all.Select(static h => h.Key + ": " + h.Value)));
    }

    /// <summary>What a client can observe of a response, Date aside; two answers are equal when nothing tells them apart.</summary>
    private sealed record Answer(int Status, byte[] Bytes, string Headers)
    {
        public string Text => System.Text.Encoding.UTF8.GetString(Bytes);

        public string? Header(string name) =>
            Headers.Split('\n').Select(static l => l.Split(": ", 2)).FirstOrDefault(p => string.Equals(p[0], name, StringComparison.OrdinalIgnoreCase))?[1];

        public bool Equals(Answer? other) =>
            other is not null && Status == other.Status && Bytes.AsSpan().SequenceEqual(other.Bytes) && Headers == other.Headers;

        public override int GetHashCode() => HashCode.Combine(Status, Headers);

        public override string ToString() => $"{Status}\n{Headers}\n{Text}";
    }

    private sealed class Scenario(
        YankiApplicationFactory factory,
        WebApplicationFactory<Yanki.Server.Program> host,
        FileShareStatus status,
        FilePolicyReader policy,
        Guid conversation,
        Guid other,
        Guid alice,
        Guid bob,
        Guid outsider,
        Guid late) : IDisposable
    {
        private readonly Dictionary<Guid, HttpClient> _clients = [];

        public FileShareStatus Status => status;

        /// <summary>The share as the endpoints see it (m4-files-av: a call can be made to fail as a file system does).</summary>
        public FaultBlobStore Faults { get; init; } = null!;

        /// <summary>Filled by <see cref="AbortWatch"/> when the scenario watches aborts.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<bool> Aborts { get; init; } = null!;

        /// <summary>
        /// Whether each download request so far was aborted by the server (requests of other routes left out), once at least
        /// <paramref name="count"/> have returned: a cut fails the client's read at once, before the server's pipeline returns.
        /// </summary>
        public async Task<bool[]> SendsAbortedAsync(int count)
        {
            var waited = Stopwatch.StartNew();
            while (Aborts.Count < count && waited.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(20);
            }

            return [.. Aborts];
        }

        public FilePolicyReader Policy => policy;

        public Guid Conversation => conversation;

        /// <summary>A conversation Bob is a member of and Alice is not.</summary>
        public Guid Other => other;

        public Guid AliceId => alice;

        public Guid BobId => bob;

        public Guid OutsiderId => outsider;

        public HttpClient Alice => Client(alice);

        public HttpClient Bob => Client(bob);

        public HttpClient Outsider => Client(outsider);

        /// <summary>Added after the messages seeded so far: their bound lies above them.</summary>
        public Guid Late => late;

        public HttpClient Client(Guid user)
        {
            if (!_clients.TryGetValue(user, out HttpClient? client))
            {
                client = host.CreateClient();
                client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{user:D};0");
                _clients[user] = client;
            }

            return client;
        }

        public void Dispose()
        {
            foreach (HttpClient client in _clients.Values)
            {
                client.Dispose();
            }

            host.Dispose();
            factory.Dispose();
        }
    }

    /// <summary>
    /// The outermost middleware: after the pipeline returns or throws, records whether the request was aborted by then. On
    /// the test server only <see cref="Microsoft.AspNetCore.Http.HttpContext.Abort"/> cancels the request at that moment
    /// (the host aborts a failed request only after its pipeline has returned, and the client is still waiting to read).
    /// </summary>
    private sealed class AbortWatch(System.Collections.Concurrent.ConcurrentQueue<bool> aborted) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, inner) =>
            {
                try
                {
                    await inner(context);
                }
                finally
                {
                    if (context.Request.Path.Value?.Contains("/attachments/", StringComparison.Ordinal) == true)
                    {
                        aborted.Enqueue(context.RequestAborted.IsCancellationRequested);
                    }
                }
            });
            next(app);
        };
    }
}
