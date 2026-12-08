using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Host;
using Yanki.Protocol.V1;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// Two or three production composition roots of <c>yanki.exe</c> in one test process (<see cref="RoleHost"/>, the
/// same sequence as <c>serve</c>, start-up validation included): each on its own real Kestrel client port and mesh
/// port, mutual TLS with self-signed certificates loaded from PFX files and pinned by thumbprint (nothing goes into a
/// certificate store), every module real, one shared SQL database. Clients connect over real WebSockets and HTTP.
/// </summary>
internal sealed class SeamCluster : IAsyncDisposable
{
    private readonly List<WebApplication> _nodes = [];
    private readonly List<string> _passwordVariables = [];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "yanki-tests", "seam-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper? _output;

    private SeamCluster(ITestOutputHelper? output)
    {
        _output = output;
    }

    public WebApplication this[int node] => _nodes[node];

    public int Count => _nodes.Count;

    /// <summary>
    /// Starts <paramref name="count"/> api nodes on the (already migrated) database of <paramref name="connectionString"/>.
    /// Node <c>i</c> pins the thumbprint of node <c>j</c> when <paramref name="pins"/> says so (default: every node).
    /// Node ids sort by index, so a lower index dials a higher one. With <paramref name="output"/>, every node's log lines
    /// (warnings and above) go to the test's output when the cluster is disposed: a failure then shows what each node said.
    /// </summary>
    public static async Task<SeamCluster> StartAsync(
        string connectionString,
        int count,
        Func<int, int, bool>? pins = null,
        ITestOutputHelper? output = null)
    {
        var cluster = new SeamCluster(output);
        try
        {
            await cluster.StartNodesAsync(connectionString, count, pins ?? (static (_, _) => true));
            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    private async Task StartNodesAsync(string connectionString, int count, Func<int, int, bool> pins)
    {
        Directory.CreateDirectory(_directory);

        // The write window of a mesh node must stay below the catch-up margin: bounded connect, no retry.
        var database = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 3, ConnectRetryCount = 0 };
        string suffix = Guid.NewGuid().ToString("N")[..6];
        var certificates = new X509Certificate2[count];
        var settings = new List<string>[count];
        try
        {
            for (int i = 0; i < count; i++)
            {
                certificates[i] = RoleHost.CreateNodeCertificate($"CN=node{i.ToString(CultureInfo.InvariantCulture)}.corp.example");
            }

            for (int i = 0; i < count; i++)
            {
                string password = Guid.NewGuid().ToString("N");
                string pfx = Path.Combine(_directory, $"mesh{i.ToString(CultureInfo.InvariantCulture)}.pfx");
                await File.WriteAllBytesAsync(pfx, certificates[i].Export(X509ContentType.Pfx, password));
                string variable = "YANKI_TEST_SEAM_PFX_" + Guid.NewGuid().ToString("N");
                Environment.SetEnvironmentVariable(variable, password);
                _passwordVariables.Add(variable);

                settings[i] =
                [
                    $"Yanki:Database:ConnectionString={database.ConnectionString}",
                    "Yanki:Database:CommandTimeoutSeconds=5",
                    $"Yanki:Node:Id=seam{i.ToString(CultureInfo.InvariantCulture)}-{suffix}",
                    "Yanki:Cluster:Enabled=true",
                    $"Yanki:Cluster:MeshPort={RoleHost.FreePort().ToString(CultureInfo.InvariantCulture)}",
                    "Yanki:Cluster:Certificate:Source=Pfx",
                    $"Yanki:Cluster:Certificate:PfxPath={pfx}",
                    $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={variable}",
                    "Yanki:Cluster:HeartbeatIntervalMs=500",
                    "Yanki:Cluster:LinkTimeoutMs=3000",
                    "Yanki:Cluster:NodeHeartbeatIntervalMs=1000",
                    "Yanki:Cluster:NodeAliveWindowMs=3000",
                    "Yanki:Cluster:ReconnectDelayMaxMs=500",
                    "Yanki:Logging:MinimumLevel=Warning",
                ];
                for (int peer = 0; peer < count; peer++)
                {
                    if (!pins(i, peer))
                    {
                        continue;
                    }

                    settings[i].Add($"Yanki:Cluster:AllowedPeerThumbprints:{peer.ToString(CultureInfo.InvariantCulture)}={certificates[peer].Thumbprint}");
                }
            }
        }
        finally
        {
            foreach (X509Certificate2? certificate in certificates)
            {
                certificate?.Dispose();
            }
        }

        for (int i = 0; i < count; i++)
        {
            string data = Path.Combine(_directory, "node" + i.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(data);
            WebApplication app = RoleHost.Build("api", data, [.. settings[i]]);
            _nodes.Add(app);
            await app.StartAsync();
        }

        // A node accepts no session from SQL before its first session end poll (K4) and answers 503 until then; wait for
        // it as SessionNodeHost does, so a test's first request does not race it (a slow runner lost that race). This waits
        // on an internal of the node: /readyz does not report this window today, so a load balancer would not wait for
        // it. Whether readiness should cover it is an open product question for the lead; this wait does not settle it.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        foreach (WebApplication node in _nodes)
        {
            var cache = node.Services.GetRequiredService<Yanki.Identity.Sessions.SessionCache>();
            while (!cache.PollSucceededOnce)
            {
                if (waited.Elapsed > FirstPollLimit)
                {
                    throw new TimeoutException("A seam node's first session end poll did not succeed within 30 s.");
                }

                await Task.Delay(10);
            }
        }
    }

    private static readonly TimeSpan FirstPollLimit = TimeSpan.FromSeconds(30);

    /// <summary>A real session for <paramref name="userId"/> (any node issues it: the session store is SQL).</summary>
    public async Task<string> IssueTokenAsync(Guid userId, CancellationToken cancellationToken)
    {
        IssuedSession session = await _nodes[0].Services.GetRequiredService<ISessionIssuer>().IssueAsync(
            new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null),
            cancellationToken);
        return session.Token;
    }

    /// <summary>Opens a WebSocket to <paramref name="node"/> and completes the handshake.</summary>
    public async Task<RealtimeTestClient> ConnectAsync(int node, string token, CancellationToken cancellationToken)
    {
        Uri address = RoleHost.ClientAddress(_nodes[node]);
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/ws" }.Uri, cancellationToken);
        var client = new RealtimeTestClient(socket);
        Owners.AddOrUpdate(client, this);
        await client.HandshakeAsync(token, cancellationToken);
        return client;
    }

    /// <summary>An HTTP client for <paramref name="node"/> carrying <paramref name="token"/>.</summary>
    public HttpClient Http(int node, string token)
    {
        var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(_nodes[node]), Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Creates a group through <c>POST /api/v1/conversations/group</c> on <paramref name="node"/>.</summary>
    public async Task<Guid> CreateGroupAsync(int node, string ownerToken, IEnumerable<Guid> members, CancellationToken cancellationToken)
    {
        using HttpClient http = Http(node, ownerToken);
        using HttpResponseMessage response = await http.PostAsJsonAsync(
            new Uri("/api/v1/conversations/group", UriKind.Relative),
            new { requestId = Guid.NewGuid(), memberUserIds = members.ToArray(), title = "seam" },
            cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"create group: {(int)response.StatusCode} {text}");
        using JsonDocument body = JsonDocument.Parse(text);
        return body.RootElement.GetProperty("conversation").GetProperty("id").GetGuid();
    }

    /// <summary>
    /// Sends a message and returns its <c>Ack</c>, skipping every other frame on the way. An <c>UNAVAILABLE</c> answer is
    /// retried as the protocol tells a client to ("Gönderim": the same <c>clientMsgId</c>, after a pause), at most
    /// <see cref="UnavailableRetries"/> times, each retry counted in the owning cluster's <see cref="SendRetries"/> and
    /// written to <paramref name="output"/> (else the cluster's) and to stderr. The node answers it when its database did
    /// not answer within the request budget; that this was the cause on the slow runner is inferred (reproduced with a
    /// row lock held past the budget, not observed there).
    /// Every other error fails the send at once.
    /// </summary>
    public static async Task<Ack> SendAsync(
        RealtimeTestClient client,
        Guid conversationId,
        string body,
        CancellationToken cancellationToken,
        ITestOutputHelper? output = null)
    {
        string clientMsgId = Guid.NewGuid().ToString("D");
        TimeSpan pause = TimeSpan.FromMilliseconds(250);
        for (int attempt = 0; ; attempt++)
        {
            string rid = Guid.NewGuid().ToString("D");
            await client.SendAsync(
                new ClientFrame
                {
                    Rid = rid,
                    SendMessage = new SendMessage { ConversationId = conversationId.ToString("D"), ClientMsgId = clientMsgId, Body = body },
                },
                cancellationToken);
            Error? error = null;
            while (error is null)
            {
                ServerFrame frame = await client.ExpectFrameAsync(cancellationToken);
                if (frame.BodyCase == ServerFrame.BodyOneofCase.Ack && frame.Ack.Rid == rid)
                {
                    return frame.Ack;
                }

                if (frame.BodyCase == ServerFrame.BodyOneofCase.Error && frame.Error.Rid == rid)
                {
                    error = frame.Error;
                }
            }

            Assert.True(
                error.Code == ErrorCode.Unavailable && attempt < UnavailableRetries,
                string.Create(CultureInfo.InvariantCulture, $"send failed after {attempt + 1} attempt(s): {error}"));
            // A retry must stay visible when the test passes: it is counted on the cluster that made the client (summed up
            // on dispose) and written to the test's output and to the process's stderr (the run's own output on CI).
            SeamCluster? owner = Owners.TryGetValue(client, out SeamCluster? found) ? found : null;
            if (owner is not null)
            {
                Interlocked.Increment(ref owner._sendRetries);
            }

            string line = string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow:O} seam send answered {error.Code}, retried with the same clientMsgId after {pause.TotalMilliseconds} ms");
            (output ?? owner?._output)?.WriteLine(line);
            await Console.Error.WriteLineAsync(line);
            await Task.Delay(pause, cancellationToken);
            pause *= 2;
        }
    }

    /// <summary>How many times <see cref="SendAsync"/> retries an <c>UNAVAILABLE</c> answer (pauses 0.25 s doubling: 7.75 s in all).</summary>
    internal const int UnavailableRetries = 5;

    /// <summary>The cluster each client of <see cref="ConnectAsync"/> belongs to, so a retried send is counted on it.</summary>
    private static readonly ConditionalWeakTable<RealtimeTestClient, SeamCluster> Owners = new();

    private int _sendRetries;

    /// <summary>How many sends on this cluster's clients answered <c>UNAVAILABLE</c> and were retried so far.</summary>
    public int SendRetries => Volatile.Read(ref _sendRetries);

    /// <summary>The next <c>MessageAppended</c> of <paramref name="conversationId"/>, skipping every other frame.</summary>
    public static async Task<MessageAppended> NextAppendedAsync(RealtimeTestClient client, Guid conversationId, CancellationToken cancellationToken)
    {
        string id = conversationId.ToString("D");
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(cancellationToken);
            // The message carries the frame (scoped or full) and the time, for a failure that does not repeat.
            Assert.True(frame.BodyCase != ServerFrame.BodyOneofCase.ResyncRequired, $"ResyncRequired at {DateTime.UtcNow:O}: {frame}");
            if (frame.BodyCase == ServerFrame.BodyOneofCase.MessageAppended && frame.MessageAppended.Message.ConversationId == id)
            {
                return frame.MessageAppended;
            }
        }
    }

    /// <summary>
    /// Sends a Ping and returns every frame that arrived before its Pong: what the server had queued for this
    /// connection up to now.
    /// </summary>
    public static async Task<List<ServerFrame>> BarrierAsync(RealtimeTestClient client, CancellationToken cancellationToken)
    {
        long ts = Random.Shared.NextInt64(1, long.MaxValue);
        await client.SendAsync(new ClientFrame { Ping = new Ping { Ts = ts } }, cancellationToken);
        var before = new List<ServerFrame>();
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(cancellationToken);
            if (frame.BodyCase == ServerFrame.BodyOneofCase.Pong && frame.Pong.Ts == ts)
            {
                return before;
            }

            before.Add(frame);
        }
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

        if (SendRetries > 0)
        {
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"WARNING: {SendRetries} seam send(s) answered UNAVAILABLE and were retried; the test passed only after retrying.");
            _output?.WriteLine(summary);
            await Console.Error.WriteLineAsync(summary);
        }

        WriteNodeLogs();
        RoleHost.DeleteDataDirectory(_directory);
    }

    /// <summary>
    /// Each node's log lines (the nodes log warnings and above) into the test's output, node by node: the first
    /// <see cref="MaxLinesPerTemplate"/> lines of each message template, then how many more there were (a refused peer
    /// redials twice a second, and its line must not hide the others).
    /// </summary>
    private void WriteNodeLogs()
    {
        if (_output is null)
        {
            return;
        }

        for (int i = 0; i < _nodes.Count; i++)
        {
            string node = "node" + i.ToString(CultureInfo.InvariantCulture);
            string logs = Path.Combine(_directory, node, "logs");
            if (!Directory.Exists(logs))
            {
                continue;
            }

            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string file in Directory.GetFiles(logs, "*.log"))
            {
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    while (reader.ReadLine() is { } line)
                    {
                        string template = TemplateOf(line);
                        int count = seen.GetValueOrDefault(template) + 1;
                        seen[template] = count;
                        if (count <= MaxLinesPerTemplate)
                        {
                            _output.WriteLine($"{node}: {line}");
                        }
                    }
                }
                catch (IOException ex)
                {
                    _output.WriteLine($"{node}: log not readable ({ex.GetType().Name})");
                }
            }

            foreach ((string template, int count) in seen.Where(entry => entry.Value > MaxLinesPerTemplate))
            {
                _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{node}: {count - MaxLinesPerTemplate} more of \"{template}\""));
            }
        }
    }

    /// <summary>The message template of a JSON log line, or the line itself.</summary>
    private static string TemplateOf(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.TryGetProperty("@mt", out JsonElement template) ? template.GetString() ?? line : line;
        }
        catch (JsonException)
        {
            return line;
        }
    }

    private const int MaxLinesPerTemplate = 3;
}
