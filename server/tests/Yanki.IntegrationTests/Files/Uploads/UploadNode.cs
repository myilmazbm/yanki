using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Files.Uploads;

/// <summary>
/// One production composition root of <c>yanki.exe</c> (<see cref="RoleHost"/>, the sequence of <c>serve</c>) on real
/// Kestrel, real SQL (a test database) and a local folder as the file share: the upload tests' node. Several nodes
/// may share the database and the folder (the upload protocol keeps everything of a session in SQL and on the share).
/// </summary>
internal sealed class UploadNode : IAsyncDisposable
{
    private readonly string _dataDirectory;

    private UploadNode(WebApplication app, string dataDirectory)
    {
        App = app;
        _dataDirectory = dataDirectory;
    }

    public WebApplication App { get; }

    public Uri Address => RoleHost.ClientAddress(App);

    /// <summary>The node's log folder (<see cref="NodeLogTrail.Watch"/>); deleted with the node.</summary>
    public string LogDirectory => Path.Combine(_dataDirectory, "logs");

    /// <summary>Starts a node with <paramref name="roles"/> on <paramref name="connectionString"/> and <paramref name="share"/>.</summary>
    public static Task<UploadNode> StartAsync(string connectionString, string share, string nodeId, string roles = "api", params string[] settings) =>
        StartAsync(connectionString, share, nodeId, roles, services: null, settings);

    /// <summary>As above, with <paramref name="services"/> registered before the modules' own (fakes the modules keep).</summary>
    public static async Task<UploadNode> StartAsync(string connectionString, string share, string nodeId, string roles, Action<IServiceCollection>? services, params string[] settings)
    {
        string data = Path.Combine(Path.GetTempPath(), "yanki-tests", "upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(data);
        WebApplication app = RoleHost.Build(
            roles,
            data,
            services,
            [
                $"Yanki:Database:ConnectionString={connectionString}",
                "Yanki:Database:CommandTimeoutSeconds=30",
                $"Yanki:Files:ShareUnc={share}",
                "Yanki:Files:ShareProbeIntervalSeconds=5",
                $"Yanki:Node:Id={nodeId}",

                // Warnings and above (every reason of a 503, and the 5xx request line): a failed test's output shows them
                // (NodeTrail).
                "Yanki:Logging:MinimumLevel=Warning",
                .. settings,
            ]);
        try
        {
            await app.StartAsync(CancellationToken.None);

            // A node accepts no session from SQL before its first session end poll (K4) and answers 503 until then; its
            // readiness says so. Wait for /readyz as a load balancer does (SeamCluster does the same): the two-node test's
            // first request to a node it had just started again lost that race on a starved run.
            using var probe = new HttpClient { BaseAddress = RoleHost.ClientAddress(app) };
            await Readiness.WaitAsync(probe);
        }
        catch
        {
            await app.DisposeAsync();
            RoleHost.DeleteDataDirectory(data);
            throw;
        }

        return new UploadNode(app, data);
    }

    /// <summary>A real session for <paramref name="userId"/> (the session store is SQL, so every node accepts it).</summary>
    public async Task<string> IssueTokenAsync(Guid userId)
    {
        IssuedSession session = await App.Services.GetRequiredService<ISessionIssuer>().IssueAsync(
            new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null),
            CancellationToken.None);
        return session.Token;
    }

    /// <summary>An HTTP client for this node carrying <paramref name="token"/>.</summary>
    public HttpClient Http(string token)
    {
        var client = new HttpClient { BaseAddress = Address, Timeout = TimeSpan.FromSeconds(120) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>
    /// The orderly stop a service stop or Ctrl+C gives: the drain, then the web server waits for the requests in flight up
    /// to the node's shutdown time and cuts the rest. The node is disposed afterwards with <see cref="CrashAsync"/>.
    /// </summary>
    public Task StopAsync() => App.StopAsync(CancellationToken.None);

    /// <summary>
    /// The node goes away as a process that dies does: no orderly stop (no drain, no wait for requests in flight); its
    /// listener and every connection end at once, and nothing of its memory (gates, timers) survives.
    /// </summary>
    public async ValueTask CrashAsync()
    {
        await App.DisposeAsync();
        RoleHost.DeleteDataDirectory(_dataDirectory);
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(CancellationToken.None);
        await App.DisposeAsync();
        RoleHost.DeleteDataDirectory(_dataDirectory);
    }
}

/// <summary>The client side of the upload protocol as the tests drive it.</summary>
internal static class UploadClient
{
    /// <summary>One answer.</summary>
    internal sealed record Answer(int Status, string Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;

        public string? Code => Body.Length > 0 && Json.TryGetProperty("code", out JsonElement code) ? code.GetString() : null;

        public JsonElement Upload => Json.GetProperty("upload");
    }

    /// <summary>The <c>Content-Digest</c> of <paramref name="bytes"/>.</summary>
    public static string Digest(ReadOnlySpan<byte> bytes) => "sha-256=:" + Convert.ToBase64String(SHA256.HashData(bytes)) + ":";

    /// <summary>Deterministic content of <paramref name="size"/> bytes.</summary>
    public static byte[] Content(int size, int seed)
    {
        byte[] bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Part <paramref name="part"/> (1-based) of <paramref name="file"/>.</summary>
    public static ReadOnlyMemory<byte> Part(byte[] file, int part)
    {
        int start = (part - 1) * FileContract.PartBytes;
        return file.AsMemory(start, Math.Min(FileContract.PartBytes, file.Length - start));
    }

    public static async Task<Answer> SendAsync(HttpClient http, string method, string path, string? json = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await http.SendAsync(request, CancellationToken.None);
        return new Answer((int)response.StatusCode, await response.Content.ReadAsStringAsync(CancellationToken.None));
    }

    public static Task<Answer> OpenAsync(HttpClient http, object body) =>
        SendAsync(http, "POST", "/api/v1/uploads", JsonSerializer.Serialize(body));

    /// <summary>Opens a file upload and returns its id (asserting 201).</summary>
    public static async Task<Guid> OpenFileAsync(HttpClient http, Guid conversationId, long size, string name = "rapor.pdf", string mediaType = "application/pdf")
    {
        Answer answer = await OpenAsync(http, new { conversationId, name, mediaType, size = size.ToString(CultureInfo.InvariantCulture) });
        Assert.True(answer.Status == 201, $"open: {answer.Status} {answer.Body}");
        return answer.Upload.GetProperty("id").GetGuid();
    }

    public static async Task<Answer> PutPartAsync(HttpClient http, Guid id, int part, ReadOnlyMemory<byte> bytes, string? digest = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/uploads/{id:D}/parts/{part.ToString(CultureInfo.InvariantCulture)}", UriKind.Relative))
        {
            Content = new ReadOnlyMemoryContent(bytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("Content-Digest", digest ?? Digest(bytes.Span));
        using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
        return new Answer((int)response.StatusCode, await response.Content.ReadAsStringAsync(CancellationToken.None));
    }

    public static Task<Answer> GetAsync(HttpClient http, Guid id) => SendAsync(http, "GET", $"/api/v1/uploads/{id:D}");

    public static Task<Answer> CompleteAsync(HttpClient http, Guid id) => SendAsync(http, "POST", $"/api/v1/uploads/{id:D}/complete");

    public static Task<Answer> CancelAsync(HttpClient http, Guid id) => SendAsync(http, "DELETE", $"/api/v1/uploads/{id:D}");

    /// <summary>The recorded part numbers of a state answer.</summary>
    public static int[] ReceivedParts(Answer state) =>
        state.Upload.GetProperty("receivedParts").EnumerateArray().Select(static p => p.GetInt32()).ToArray();

    /// <summary>
    /// Creates a group of <paramref name="members"/> through the chat API and returns its id. A <c>503 unavailable</c> (for
    /// example a session lookup on a node whose SQL answers slowly) is tried again as the protocol tells a client to: the
    /// same <c>requestId</c> after a pause (the create is idempotent on it), at most <see cref="CreateGroupRetries"/> times,
    /// each retry written to the process's stderr (the run's own output on CI), so a run that needed one says so.
    /// </summary>
    public static async Task<Guid> CreateGroupAsync(HttpClient owner, params Guid[] members)
    {
        var request = new { requestId = Guid.NewGuid(), memberUserIds = members, title = "dosyalar" };
        TimeSpan pause = TimeSpan.FromMilliseconds(250);
        for (int attempt = 0; ; attempt++)
        {
            using HttpResponseMessage response = await owner.PostAsJsonAsync(
                new Uri("/api/v1/conversations/group", UriKind.Relative),
                request,
                CancellationToken.None);
            string text = await response.Content.ReadAsStringAsync(CancellationToken.None);
            if (response.IsSuccessStatusCode)
            {
                using JsonDocument body = JsonDocument.Parse(text);
                return body.RootElement.GetProperty("conversation").GetProperty("id").GetGuid();
            }

            Assert.True(
                (int)response.StatusCode == 503 && attempt < CreateGroupRetries && new Answer(503, text).Code == "unavailable",
                string.Create(CultureInfo.InvariantCulture, $"create group after {attempt + 1} attempt(s): {(int)response.StatusCode} {text}"));
            await Console.Error.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow:O} WARNING: create group answered 503 unavailable (retry {attempt + 1} of at most {CreateGroupRetries}), tried again with the same requestId after {pause.TotalMilliseconds} ms"));
            await Task.Delay(pause);
            pause *= 2;
        }
    }

    /// <summary>How many times <see cref="CreateGroupAsync"/> retries a <c>503 unavailable</c> (pauses 0.25 s doubling: 7.75 s in all).</summary>
    internal const int CreateGroupRetries = 5;

    /// <summary>The path of <paramref name="key"/> under <paramref name="share"/>.</summary>
    public static string PathOf(string share, string key) => Path.Combine(share, key.Replace('/', Path.DirectorySeparatorChar));
}
