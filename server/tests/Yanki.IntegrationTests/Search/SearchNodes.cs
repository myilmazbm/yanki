using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// Production composition roots (<see cref="RoleHost"/>) with chosen roles on one SQL database, for the search path end
/// to end: real Kestrel client ports, and with more than one node a mesh with mutual TLS (self-signed certificates in PFX
/// files, pinned by thumbprint; nothing goes into a certificate store). Every index directory is under this object's
/// temporary folder, deleted on dispose.
/// </summary>
internal sealed class SearchNodes : IAsyncDisposable
{
    private readonly List<WebApplication> _nodes = [];
    private readonly List<string> _passwordVariables = [];

    private SearchNodes()
    {
    }

    /// <summary>The folder every node's data (logs, index) is under.</summary>
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "yanki-tests", "search-e2e-" + Guid.NewGuid().ToString("N"));

    public WebApplication this[int node] => _nodes[node];

    /// <summary>The index directory of node <paramref name="node"/> (RoleHost puts it under the node's data folder).</summary>
    public string IndexDirectory(int node) => Path.Combine(Folder, "node" + node.ToString(CultureInfo.InvariantCulture), "search");

    /// <summary>
    /// Starts one node per entry of <paramref name="roles"/>. With more than one node the mesh is on and every node pins
    /// every other's certificate. <paramref name="beforeStart"/> runs for each node after its folder exists.
    /// </summary>
    public static async Task<SearchNodes> StartAsync(
        YankiDatabaseFixture fixture, string[] roles, Action<int, string>? beforeStart = null, params string[] settings)
    {
        var nodes = new SearchNodes();
        try
        {
            await nodes.StartNodesAsync(fixture, roles, beforeStart, settings);
            return nodes;
        }
        catch
        {
            await nodes.DisposeAsync();
            throw;
        }
    }

    private async Task StartNodesAsync(YankiDatabaseFixture fixture, string[] roles, Action<int, string>? beforeStart, string[] extra)
    {
        Directory.CreateDirectory(Folder);
        var database = new SqlConnectionStringBuilder(fixture.ConnectionString) { ConnectTimeout = 3, ConnectRetryCount = 0 };
        string suffix = Guid.NewGuid().ToString("N")[..6];
        bool mesh = roles.Length > 1;
        var certificates = new X509Certificate2[roles.Length];
        var settings = new List<string>[roles.Length];
        try
        {
            for (int i = 0; i < roles.Length; i++)
            {
                certificates[i] = RoleHost.CreateNodeCertificate($"CN=search{i.ToString(CultureInfo.InvariantCulture)}.corp.example");
            }

            for (int i = 0; i < roles.Length; i++)
            {
                settings[i] =
                [
                    $"Yanki:Database:ConnectionString={database.ConnectionString}",
                    "Yanki:Database:CommandTimeoutSeconds=5",
                    $"Yanki:Node:Id=search{i.ToString(CultureInfo.InvariantCulture)}-{suffix}",
                    "Yanki:Search:RequestsPerSecond=100000",
                    "Yanki:Search:Burst=100000",
                    "Yanki:Logging:MinimumLevel=Warning",
                ];
                if (mesh)
                {
                    string password = Guid.NewGuid().ToString("N");
                    string pfx = Path.Combine(Folder, $"mesh{i.ToString(CultureInfo.InvariantCulture)}.pfx");
                    await File.WriteAllBytesAsync(pfx, certificates[i].Export(X509ContentType.Pfx, password));
                    string variable = "YANKI_TEST_SEARCH_PFX_" + Guid.NewGuid().ToString("N");
                    Environment.SetEnvironmentVariable(variable, password);
                    _passwordVariables.Add(variable);
                    settings[i].AddRange(
                    [
                        "Yanki:Cluster:Enabled=true",
                        $"Yanki:Cluster:MeshPort={RoleHost.FreePort().ToString(CultureInfo.InvariantCulture)}",
                        "Yanki:Cluster:Certificate:Source=Pfx",
                        $"Yanki:Cluster:Certificate:PfxPath={pfx}",
                        $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={variable}",
                        "Yanki:Cluster:HeartbeatIntervalMs=500",
                        "Yanki:Cluster:NodeHeartbeatIntervalMs=1000",
                        "Yanki:Cluster:NodeAliveWindowMs=3000",
                    ]);
                    for (int peer = 0; peer < roles.Length; peer++)
                    {
                        settings[i].Add($"Yanki:Cluster:AllowedPeerThumbprints:{peer.ToString(CultureInfo.InvariantCulture)}={certificates[peer].Thumbprint}");
                    }
                }

                settings[i].AddRange(extra);
            }
        }
        finally
        {
            foreach (X509Certificate2? certificate in certificates)
            {
                certificate?.Dispose();
            }
        }

        for (int i = 0; i < roles.Length; i++)
        {
            string data = Path.Combine(Folder, "node" + i.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(data);
            beforeStart?.Invoke(i, data);
            WebApplication app = RoleHost.Build(roles[i], data, [.. settings[i]]);
            _nodes.Add(app);
            await app.StartAsync();
        }
    }

    /// <summary>A real session of <paramref name="userId"/> (the session store is SQL; any node issues it).</summary>
    public async Task<string> TokenAsync(Guid userId)
    {
        IssuedSession session = await _nodes[0].Services.GetRequiredService<ISessionIssuer>().IssueAsync(
            new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null),
            CancellationToken.None);
        return session.Token;
    }

    /// <summary>An HTTP client of node <paramref name="node"/> carrying <paramref name="token"/>.</summary>
    public HttpClient Http(int node, string token)
    {
        var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(_nodes[node]), Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            await _nodes[i].StopAsync(CancellationToken.None);
            await _nodes[i].DisposeAsync();
        }

        foreach (string variable in _passwordVariables)
        {
            Environment.SetEnvironmentVariable(variable, null);
        }

        for (int attempt = 0; attempt < 5 && Directory.Exists(Folder); attempt++)
        {
            try
            {
                Directory.Delete(Folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A memory-mapped index file or a log file can outlive its owner for a moment.
                await Task.Delay(200);
            }
        }
    }
}

/// <summary>One answer of <c>GET /api/v1/search</c> as the tests read it.</summary>
internal sealed record SearchAnswer(int Status, IReadOnlyList<SearchAnswerHit> Hits, string? NextCursor)
{
    public static async Task<SearchAnswer> GetAsync(HttpClient client, string query)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/v1/search?" + query, UriKind.Relative));
        string text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return new SearchAnswer((int)response.StatusCode, [], null);
        }

        using JsonDocument body = JsonDocument.Parse(text);
        var hits = body.RootElement.GetProperty("results").EnumerateArray()
            .Select(static r => new SearchAnswerHit(
                r.GetProperty("messageId").GetGuid(),
                r.GetProperty("conversationId").GetGuid(),
                long.Parse(r.GetProperty("seq").GetString()!, CultureInfo.InvariantCulture),
                r.GetProperty("snippet").GetString()!))
            .ToList();
        string? next = body.RootElement.TryGetProperty("nextCursor", out JsonElement cursor) && cursor.ValueKind == JsonValueKind.String
            ? cursor.GetString()
            : null;
        return new SearchAnswer(200, hits, string.IsNullOrEmpty(next) ? null : next);
    }

    /// <summary>Asks until the answer is 200 and <paramref name="done"/> holds; the time it took.</summary>
    public static async Task<(SearchAnswer Answer, TimeSpan Took)> WaitAsync(HttpClient client, string query, Func<SearchAnswer, bool> done, TimeSpan timeout)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            SearchAnswer answer = await GetAsync(client, query);
            if (answer.Status == 200 && done(answer))
            {
                return (answer, watch.Elapsed);
            }

            Assert.True(watch.Elapsed < timeout, $"waited {watch.Elapsed} for '{query}'; last status {answer.Status}, {answer.Hits.Count} hits");
            await Task.Delay(20);
        }
    }
}

/// <summary>One hit of <see cref="SearchAnswer"/>.</summary>
internal sealed record SearchAnswerHit(Guid MessageId, Guid ConversationId, long Seq, string Snippet);

/// <summary>Conversations and messages written through the product's own data services (the send batch).</summary>
internal static class SearchSeed
{
    public static async Task<Guid> GroupAsync(YankiDatabaseFixture fixture, Guid owner, params Guid[] members) =>
        (await fixture.Resolve<IConversationWriter>().CreateGroupAsync(new GroupCreateRequest(owner, Guid.NewGuid(), members, "search"), CancellationToken.None))
        .Conversation!.Id;

    /// <summary>Sends through the send batch; the fixture's clock moves a little first, so the stored times (the order) differ.</summary>
    public static async Task<(Guid Id, long Seq)> SendAsync(YankiDatabaseFixture fixture, Guid conversation, Guid sender, string body)
    {
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(10));
        AppendResult result = await fixture.Resolve<IChatMessageWriter>().AppendAsync(
            new ChatAppendRequest(conversation, sender, Guid.NewGuid(), body, null), CancellationToken.None);
        return (result.Message!.Id, result.Message.Seq);
    }
}
