using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Files;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;
using Yanki.Server.Endpoints.Files;

namespace Yanki.IntegrationTests.Files;

/// <summary>
/// m4-share-outage-polish, the lead's decision 1: a download whose source the store reports unavailable after the response
/// started (the share went silent under a body that was flowing; laboratory record docs/m4-measurements.md §15.7, 1) is cut
/// and counted behind the endpoints' 503 gate (event 4040), and writes no unhandled-exception line; any other failure of
/// the send is still logged as before. Through the node's real pipeline on real Kestrel (exception handler, request
/// logging, the web server's own lines) and its real log file; real SQL; the share is a local folder whose reads fail
/// through the store seam.
/// </summary>
public sealed class DownloadOutageLogTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private const int FileBytes = 512 * 1024;
    private const int BytesBeforeTheFault = 192 * 1024;

    private readonly string _data = Path.Combine(Path.GetTempPath(), "yanki-tests", "dl-outage-" + Guid.NewGuid().ToString("N"));
    private long _seq;

    private string Share => Path.Combine(_data, "share");

    public void Dispose() => RoleHost.DeleteDataDirectory(_data);

    [RequiresSqlServerFact]
    public async Task A_download_the_outage_cuts_is_counted_behind_the_gate_and_logs_no_unhandled_exception()
    {
        Directory.CreateDirectory(Share);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var status = new FileShareStatus();
        var blobs = new FaultBlobStore(new ShareBlobStore(Share, status));
        (Guid conversation, Guid alice, Guid bob) = await PeopleAsync();
        Guid[] files = new Guid[5];
        for (int i = 0; i < files.Length; i++)
        {
            files[i] = await AddFileAsync(conversation, alice, RandomNumberGenerator.GetBytes(FileBytes));
        }

        // What the store raises when a read on a silent share exceeds its limit (ShareBlobStore.IoAsync), after the first
        // 192 KiB went out: the response has started.
        blobs.ReadFaultAfterBytes = BytesBeforeTheFault;
        blobs.ReadFault = static _ => new BlobStoreUnavailableException("A file share call (Read) did not return within 5 s.");

        await using (WebApplication node = await StartAsync(blobs, status, clock))
        {
            using HttpClient http = Client(node, bob);

            // Five at once, in the same second of the gate's clock: each is cut, none looks whole.
            long[] received = await Task.WhenAll(files.Select(file => CutAsync(http, conversation, file)));
            Assert.All(received, static bytes => Assert.InRange(bytes, 0, FileBytes - 1));

            // The first read already fails (the response has not started): the 503 an open that failed gets, without the
            // file's headers (no length, no year-long cache rule).
            blobs.ReadFaultAfterBytes = 0;
            using (HttpResponseMessage refused = await http.GetAsync(Url(conversation, files[0])))
            {
                Assert.Equal(503, (int)refused.StatusCode);
                Assert.Equal("""{"title":"Service Unavailable","status":503,"code":"unavailable"}""", await refused.Content.ReadAsStringAsync());
                Assert.False(refused.Headers.CacheControl?.Extensions.Any(static e => e.Name == "immutable") ?? false);
                Assert.Null(refused.Content.Headers.ContentDisposition);
            }

            // A second later the share is known down: the next 503's line counts the six it did not write.
            blobs.ReadFault = null;
            clock.Advance(TimeSpan.FromSeconds(1));
            status.ReportUnavailable();
            using (HttpResponseMessage known = await http.GetAsync(Url(conversation, files[1])))
            {
                Assert.Equal(503, (int)known.StatusCode);
            }

            await node.StopAsync();
        }

        string[] lines = await LogLinesAsync();
        string[] gate = [.. lines.Where(static l => l.Contains("\"EventId\":{\"Id\":4040,", StringComparison.Ordinal))];
        Assert.Equal(2, gate.Length);
        Assert.Contains("\"Outcome\":\"connection cut\"", gate[0], StringComparison.Ordinal);
        Assert.Contains("\"Outcome\":\"answered 503\"", gate[1], StringComparison.Ordinal);

        // A cut that loses the gate to a concurrent one can count itself before the winner collects the count, so the
        // split of the five unwritten between the two lines is timing; their sum is what the gate guarantees.
        long first = Suppressed(gate[0]);
        Assert.InRange(first, 0, 4);
        Assert.Equal(5, first + Suppressed(gate[1]));

        // Nothing else about the cut requests: no unhandled-exception line (the exception handler's, the web server's), no
        // "response has already started", no request line at Error, no stack. Each cut request's line is marked as cut and
        // written at Warning with the status it sent (m4-closing-debts); the two 503 answers' request lines are Warning too.
        string[] about = [.. lines.Where(static l => l.Contains("/attachments/", StringComparison.Ordinal))];
        string[] requestLines = [.. about.Where(static l => l.Contains("\"StatusCode\":", StringComparison.Ordinal))];
        Assert.All(about, static l => Assert.True(
            l.Contains("\"EventId\":{\"Id\":4040,", StringComparison.Ordinal) || l.Contains("\"StatusCode\":", StringComparison.Ordinal),
            l));
        Assert.All(requestLines, static l => Assert.Contains("\"@l\":\"Warning\"", l, StringComparison.Ordinal));
        string[] cutLines = [.. requestLines.Where(static l => l.Contains("\"ResponseCut\":\"file share unavailable\"", StringComparison.Ordinal))];
        Assert.Equal(5, cutLines.Length);
        Assert.All(cutLines, static l => Assert.Contains("\"StatusCode\":200", l, StringComparison.Ordinal));
        Assert.Equal(2, requestLines.Count(static l => l.Contains("\"StatusCode\":503", StringComparison.Ordinal)));
        Assert.Equal(7, requestLines.Length);
        Assert.DoesNotContain(requestLines, static l =>
            l.Contains("\"StatusCode\":503", StringComparison.Ordinal) && l.Contains("ResponseCut", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, static l =>
            l.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase)
            || l.Contains("has already started", StringComparison.Ordinal)
            || l.Contains(nameof(BlobStoreUnavailableException), StringComparison.Ordinal));
    }

    [RequiresSqlServerFact]
    public async Task A_send_that_fails_for_another_reason_is_still_logged_as_an_unhandled_exception()
    {
        Directory.CreateDirectory(Share);
        var status = new FileShareStatus();
        var blobs = new FaultBlobStore(new ShareBlobStore(Share, status));
        (Guid conversation, Guid alice, Guid bob) = await PeopleAsync();
        Guid file = await AddFileAsync(conversation, alice, RandomNumberGenerator.GetBytes(FileBytes));

        // A share error that is not the store's "unavailable" (the store's general failure of a call on one object).
        blobs.ReadFaultAfterBytes = BytesBeforeTheFault;
        blobs.ReadFault = static _ => new BlobStoreException("A file share call on the object failed (0x8007001F).");

        await using (WebApplication node = await StartAsync(blobs, status, new FakeTimeProvider(DateTimeOffset.UtcNow)))
        {
            using HttpClient http = Client(node, bob);
            Assert.InRange(await CutAsync(http, conversation, file), 0, FileBytes - 1);
            await node.StopAsync();
        }

        string[] lines = await LogLinesAsync();
        Assert.DoesNotContain(lines, static l => l.Contains("\"EventId\":{\"Id\":4040,", StringComparison.Ordinal));
        Assert.Contains(lines, static l =>
            l.Contains("\"@l\":\"Error\"", StringComparison.Ordinal)
            && l.Contains("An unhandled exception has occurred while executing the request.", StringComparison.Ordinal)
            && l.Contains(typeof(BlobStoreException).FullName!, StringComparison.Ordinal));

        // Its request line stays an Error and is not marked as cut (only the share's "unavailable" is a cut on purpose).
        string request = Assert.Single(lines, static l => l.Contains("/attachments/", StringComparison.Ordinal) && l.Contains("\"StatusCode\":", StringComparison.Ordinal));
        Assert.Contains("\"@l\":\"Error\"", request, StringComparison.Ordinal);
        Assert.DoesNotContain("ResponseCut", request, StringComparison.Ordinal);
    }

    /// <summary>Starts the download with headers only, then reads the body until it fails; returns the bytes received.</summary>
    private static async Task<long> CutAsync(HttpClient http, Guid conversation, Guid file)
    {
        using HttpResponseMessage response = await http.GetAsync(Url(conversation, file), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(FileBytes, response.Content.Headers.ContentLength);
        long received = 0;
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using Stream body = await response.Content.ReadAsStreamAsync();
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = await body.ReadAsync(buffer)) > 0)
            {
                received += read;
            }
        });
        return received;
    }

    private async Task<WebApplication> StartAsync(IBlobStore blobs, FileShareStatus status, TimeProvider gateClock)
    {
        var connections = fixture.Resolve<SqlConnectionSource>();
        var policy = new FilePolicyReader(connections, TimeProvider.System);
        WebApplication node = RoleHost.Build(
            "api",
            _data,
            services: null,
            servicesAfterModules: collection =>
            {
                ChatHostFixture.UseHeaderSessions(collection);
                collection.RemoveAll<DownloadEndpointServices>();

                // The endpoints' services with the node's own logger (its log file is what this test reads).
                collection.AddSingleton(sp => new DownloadEndpointServices(
                    gateClock,
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DownloadEndpointServices>>(),
                    connections,
                    blobs,
                    status,
                    policy));
            },
            $"Yanki:Database:ConnectionString={fixture.ConnectionString}",
            "Yanki:Database:CommandTimeoutSeconds=30",
            "Yanki:Node:Id=dl-outage-" + Guid.NewGuid().ToString("N")[..8]);
        await node.StartAsync();
        return node;
    }

    private static HttpClient Client(WebApplication node, Guid user)
    {
        var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(node), Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{user:D};0");
        return client;
    }

    private static long Suppressed(string line)
    {
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(line, "\"Suppressed\":(\\d+)[,}]");
        Assert.True(match.Success, line);
        return long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Uri Url(Guid conversation, Guid file) => new($"/api/v1/conversations/{conversation}/attachments/{file}", UriKind.Relative);

    private async Task<string[]> LogLinesAsync()
    {
        string directory = Path.Combine(_data, "logs");
        var text = new StringBuilder();
        foreach (string file in Directory.Exists(directory) ? Directory.GetFiles(directory, "*.log") : [])
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text.Append(await reader.ReadToEndAsync());
        }

        string[] lines = [.. text.ToString().Split('\n').Where(static l => l.Length > 0)];
        foreach (string line in lines)
        {
            output.WriteLine(line.Length > 600 ? line[..600] : line);
        }

        return lines;
    }

    private async Task<(Guid Conversation, Guid Alice, Guid Bob)> PeopleAsync()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "dlo-" + Guid.NewGuid().ToString("N")[..6] + "-", CancellationToken.None);
        Guid conversation = await fixture.CreateConversationAsync(CancellationToken.None);
        await using AsyncServiceScope scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        foreach (Guid user in users)
        {
            db.ConversationMembers.Add(new ConversationMember
            {
                ConversationId = conversation,
                UserId = user,
                Role = ConversationRole.Member,
                VisibleFromSeq = 1,
                JoinedAt = DateTime.UtcNow,
            });
        }

        await db.SaveChangesAsync(CancellationToken.None);
        return (conversation, users[0], users[1]);
    }

    /// <summary>A clean file bound to a live message of <paramref name="conversation"/>, its object on the share.</summary>
    private async Task<Guid> AddFileAsync(Guid conversation, Guid uploader, byte[] bytes)
    {
        Guid id = UuidV7.Shared.Next();
        string path = Path.Combine(Share, BlobKeys.Final(id).Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes);

        await using AsyncServiceScope scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
        DateTime now = DateTime.UtcNow;
        Guid message = UuidV7.Shared.Next();
        db.Messages.Add(new Message
        {
            ConversationId = conversation,
            Seq = ++_seq,
            Id = message,
            SenderId = uploader,
            Kind = MessageKind.File,
            ClientMsgId = Guid.NewGuid(),
            CreatedAt = now,
        });
        db.Attachments.Add(new Attachment
        {
            Id = id,
            Kind = AttachmentKind.File,
            ConversationId = conversation,
            UploaderId = uploader,
            MessageId = message,
            Position = 0,
            ObjectKey = BlobKeys.Final(id),
            StoredAt = now,
            FileName = "rapor.pdf",
            MediaType = "application/pdf",
            SizeBytes = bytes.Length,
            Sha256 = SHA256.HashData(bytes),
            ScanStatus = ScanStatus.Clean,
            ScannedAt = now,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(CancellationToken.None);
        return id;
    }
}
