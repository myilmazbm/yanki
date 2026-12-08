using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.Protocol.V1;
using Yanki.Testing;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// The end-to-end smoke of docs/m2-plan.md (m2-integration): two real <c>yanki.exe</c> processes on one LocalDB
/// database, joined by the mesh (PFX certificates pinned by thumbprint; nothing in a certificate store). A client on
/// each node; a message crosses both ways; one process is killed; the other keeps serving, and the client of the
/// dead node resumes on the survivor with its <c>since</c> cursor and gets what it missed by replay.
/// </summary>
public sealed class TwoProcessSmokeTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "yanki-tests", "smoke-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a killed process may hold its log file a moment longer.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [RequiresSqlServerFact]
    public async Task Two_processes_carry_a_message_and_the_survivor_resumes_the_client_of_the_killed_one()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        CancellationToken ct = cts.Token;
        Directory.CreateDirectory(_directory);
        Guid[] users = await fixture.CreateUsersAsync(2, "smoke-", ct);
        (Guid alice, Guid bob) = (users[0], users[1]);

        var database = new SqlConnectionStringBuilder(fixture.ConnectionString) { ConnectTimeout = 3, ConnectRetryCount = 0 };
        (string aliceToken, string bobToken) = await IssueTokensAsync(database.ConnectionString, alice, bob, ct);

        using X509Certificate2 certA = RoleHost.CreateNodeCertificate("CN=smoke-a.corp.example");
        using X509Certificate2 certB = RoleHost.CreateNodeCertificate("CN=smoke-b.corp.example");
        string suffix = Guid.NewGuid().ToString("N")[..6];
        await using YankiProcess a = await YankiProcess.StartAsync(_directory, "a" + suffix, certA, [certA, certB], database.ConnectionString, ct);
        await using YankiProcess b = await YankiProcess.StartAsync(_directory, "b" + suffix, certB, [certA, certB], database.ConnectionString, ct);
        await Task.WhenAll(a.WaitReadyAsync(ct), b.WaitReadyAsync(ct));
        Assert.Equal("a" + suffix, await NodeIdAsync(a.Client, ct));
        Assert.Equal("b" + suffix, await NodeIdAsync(b.Client, ct));

        Guid conversation = await CreateGroupAsync(a.Client, aliceToken, bob, ct);
        RealtimeTestClient onA = await ConnectAsync(a.Client, aliceToken, since: null, ct);
        RealtimeTestClient onB = await ConnectAsync(b.Client, bobToken, since: null, ct);
        try
        {
            // A message crosses each way, live once the link is up.
            long seq = await CrossLiveAsync(onA, onB, conversation, ct);
            Ack back = await SeamCluster.SendAsync(onB, conversation, "back", ct);
            Assert.Equal(seq + 1, back.Seq);
            Assert.Equal(back.Seq, (await AppendedFromAsync(onA, conversation, back.Seq, ct)).Message.Seq);
            long bobWatermark = back.Seq;

            // Kill b. The operating system closes its sockets; a keeps serving.
            b.Kill();
            await onB.DisposeAsync();
            Ack missed = await SeamCluster.SendAsync(onA, conversation, "while b was down", ct);
            Assert.Equal(bobWatermark + 1, missed.Seq);

            // Bob's client resumes on the survivor with its cursor: the missed message by replay, then live.
            onB = await ConnectAsync(a.Client, bobToken, since: new Dictionary<Guid, long> { [conversation] = bobWatermark }, ct);
            MessageAppended replayed = await SeamCluster.NextAppendedAsync(onB, conversation, ct);
            Assert.Equal(missed.Seq, replayed.Message.Seq);
            Assert.Equal(DeliveryPath.Replay, replayed.Path);
            ServerFrame complete = await NextOfAsync(onB, ServerFrame.BodyOneofCase.ReplayComplete, ct);
            Assert.Contains(complete.ReplayComplete.Cursors, c => c.ConversationId == conversation.ToString("D") && c.ThroughSeq == missed.Seq);

            Ack after = await SeamCluster.SendAsync(onA, conversation, "after", ct);
            MessageAppended live = await AppendedFromAsync(onB, conversation, after.Seq, ct);
            Assert.Equal(after.Seq, live.Message.Seq);
            Assert.Equal(DeliveryPath.Unspecified, live.Path);
            Assert.True(a.IsRunning, a.Output);
        }
        finally
        {
            await onA.DisposeAsync();
            await onB.DisposeAsync();
        }
    }

    private async Task<(string Alice, string Bob)> IssueTokensAsync(string connectionString, Guid alice, Guid bob, CancellationToken ct)
    {
        // A composition root that is built, never started, issues the sessions (the store is SQL).
        string data = Path.Combine(_directory, "issuer");
        Directory.CreateDirectory(data);
        await using WebApplication issuer = RoleHost.Build("worker", data, $"Yanki:Database:ConnectionString={connectionString}");
        var sessions = issuer.Services.GetRequiredService<ISessionIssuer>();
        async Task<string> IssueAsync(Guid user) => (await sessions.IssueAsync(
            new SessionIssueRequest(user, SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null), ct)).Token;
        return (await IssueAsync(alice), await IssueAsync(bob));
    }

    private static async Task<string?> NodeIdAsync(Uri node, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = node };
        using JsonDocument ping = JsonDocument.Parse(await http.GetStringAsync(new Uri("/api/v1/ping", UriKind.Relative), ct));
        return ping.RootElement.GetProperty("nodeId").GetString();
    }

    private static async Task<Guid> CreateGroupAsync(Uri node, string token, Guid member, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = node };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await http.PostAsJsonAsync(
            new Uri("/api/v1/conversations/group", UriKind.Relative),
            new { requestId = Guid.NewGuid(), memberUserIds = new[] { member }, title = "smoke" },
            ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        using JsonDocument body = JsonDocument.Parse(text);
        return body.RootElement.GetProperty("conversation").GetProperty("id").GetGuid();
    }

    private static async Task<RealtimeTestClient> ConnectAsync(Uri node, string token, Dictionary<Guid, long>? since, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new UriBuilder(node) { Scheme = "ws", Path = "/ws" }.Uri, ct);
        var client = new RealtimeTestClient(socket);
        ClientFrame hello = RealtimeTestClient.HelloFrame(token, rid: Guid.NewGuid().ToString("D"));
        foreach ((Guid conversation, long seq) in since ?? [])
        {
            hello.Hello.Since[conversation.ToString("D")] = seq;
        }

        await client.SendAsync(hello, ct);
        ServerFrame welcome = await client.ExpectFrameAsync(ct);
        Assert.Equal(ServerFrame.BodyOneofCase.Welcome, welcome.BodyCase);
        return client;
    }

    /// <summary>Sends from <paramref name="from"/> until a message reaches <paramref name="to"/> on the live path; returns its seq.</summary>
    private static async Task<long> CrossLiveAsync(RealtimeTestClient from, RealtimeTestClient to, Guid conversation, CancellationToken ct)
    {
        while (true)
        {
            Ack ack = await SeamCluster.SendAsync(from, conversation, "hello", ct);
            MessageAppended appended;
            do
            {
                appended = await SeamCluster.NextAppendedAsync(to, conversation, ct);
            }
            while (appended.Message.Seq < ack.Seq);

            if (appended.Path == DeliveryPath.Unspecified)
            {
                return ack.Seq;
            }

            await Task.Delay(200, ct);
        }
    }

    /// <summary>The first <c>MessageAppended</c> at or above <paramref name="seq"/> (a sender also gets its own).</summary>
    private static async Task<MessageAppended> AppendedFromAsync(RealtimeTestClient client, Guid conversation, long seq, CancellationToken ct)
    {
        while (true)
        {
            MessageAppended appended = await SeamCluster.NextAppendedAsync(client, conversation, ct);
            if (appended.Message.Seq >= seq)
            {
                return appended;
            }
        }
    }

    private static async Task<ServerFrame> NextOfAsync(RealtimeTestClient client, ServerFrame.BodyOneofCase kind, CancellationToken ct)
    {
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            if (frame.BodyCase == kind)
            {
                return frame;
            }
        }
    }

    /// <summary>One <c>yanki.exe serve</c> child process: api role, plain HTTP client port, mesh on.</summary>
    private sealed class YankiProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _output = new();
        private readonly IDisposable? _trail;

        private YankiProcess(Process process, Uri client, IDisposable? trail)
        {
            _process = process;
            Client = client;
            _trail = trail;
        }

        public Uri Client { get; }

        public bool IsRunning => !_process.HasExited;

        public string Output
        {
            get
            {
                lock (_output)
                {
                    return _output.ToString();
                }
            }
        }

        public static async Task<YankiProcess> StartAsync(
            string root,
            string nodeId,
            X509Certificate2 certificate,
            X509Certificate2[] peers,
            string connectionString,
            CancellationToken ct)
        {
            string data = Path.Combine(root, nodeId);
            Directory.CreateDirectory(data);
            string password = Guid.NewGuid().ToString("N");
            string pfx = Path.Combine(data, "mesh.pfx");
            await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pfx, password), ct);
            int clientPort = RoleHost.FreePort();
            int meshPort = RoleHost.FreePort();

            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "yanki.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = data,
            };
            string[] arguments =
            [
                "serve",
                "--environment", "Production",
                "--data-dir", data,
                "--role", "api",
                "--urls", $"http://127.0.0.1:{clientPort.ToString(CultureInfo.InvariantCulture)}",
                "--set", $"Yanki:Database:ConnectionString={connectionString}",
                "--set", "Yanki:Database:MigrateOnStartup=false",
                "--set", "Yanki:Server:AllowInsecureHttp=true",
                "--set", "Yanki:Server:Certificate:Source=DevCert",
                "--set", "Yanki:Server:DrainSeconds=0",
                "--set", "Yanki:Realtime:AllowDevTokens=false",
                "--set", "Yanki:Logging:EventLog=false",
                "--set", "Yanki:Logging:MinimumLevel=Warning",
                "--set", $"Yanki:Node:Id={nodeId}",
                "--set", "Yanki:Cluster:Enabled=true",
                "--set", $"Yanki:Cluster:MeshPort={meshPort.ToString(CultureInfo.InvariantCulture)}",
                "--set", "Yanki:Cluster:MeshListenAddress=127.0.0.1",
                "--set", "Yanki:Cluster:Certificate:Source=Pfx",
                "--set", $"Yanki:Cluster:Certificate:PfxPath={pfx}",
                "--set", "Yanki:Cluster:Certificate:PfxPasswordEnvVar=YANKI_SMOKE_MESH_PFX_PASSWORD",
                "--set", "Yanki:Cluster:HeartbeatIntervalMs=500",
                "--set", "Yanki:Cluster:LinkTimeoutMs=3000",
                "--set", "Yanki:Cluster:NodeHeartbeatIntervalMs=1000",
                "--set", "Yanki:Cluster:NodeAliveWindowMs=3000",
                "--set", "Yanki:Cluster:ReconnectDelayMaxMs=500",
            ];
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            for (int i = 0; i < peers.Length; i++)
            {
                start.ArgumentList.Add("--set");
                start.ArgumentList.Add($"Yanki:Cluster:AllowedPeerThumbprints:{i.ToString(CultureInfo.InvariantCulture)}={peers[i].Thumbprint}");
            }

            start.Environment["YANKI_SMOKE_MESH_PFX_PASSWORD"] = password;

            // The child must not inherit the test host's environment overrides.
            foreach (string key in start.Environment.Keys.Where(static k => k.StartsWith("YANKI_", StringComparison.OrdinalIgnoreCase) && k != "YANKI_SMOKE_MESH_PFX_PASSWORD").ToList())
            {
                start.Environment.Remove(key);
            }

            start.Environment.Remove("ASPNETCORE_ENVIRONMENT");
            start.Environment.Remove("DOTNET_ENVIRONMENT");

            // The child is a new program path for Windows Firewall in every worktree: it must not listen beyond loopback.
            LoopbackGuard.CheckNodeArguments([.. start.ArgumentList]);

            var process = new Process { StartInfo = start };
            // The node's log lines go to the test's output if the test fails (read when the process has ended).
            var node = new YankiProcess(
                process,
                new Uri($"http://127.0.0.1:{clientPort.ToString(CultureInfo.InvariantCulture)}"),
                NodeTrail.Watch(nodeId, Path.Combine(data, "logs")));
            process.OutputDataReceived += (_, e) => node.Append(e.Data);
            process.ErrorDataReceived += (_, e) => node.Append(e.Data);
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return node;
        }

        public async Task WaitReadyAsync(CancellationToken ct)
        {
            using var http = new HttpClient { BaseAddress = Client, Timeout = TimeSpan.FromSeconds(5) };
            while (true)
            {
                Assert.False(_process.HasExited, $"yanki.exe exited with {(_process.HasExited ? _process.ExitCode : 0)}: {Output}");
                try
                {
                    using HttpResponseMessage ready = await http.GetAsync(new Uri("/readyz", UriKind.Relative), ct);
                    if (ready.IsSuccessStatusCode)
                    {
                        // Ready means bound: whatever the process opened is in the system's tables now.
                        LoopbackGuard.CheckProcess(_process);
                        return;
                    }
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    // One probe timed out.
                }

                await Task.Delay(250, ct);
            }
        }

        public void Kill()
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync(CancellationToken.None);
            }

            _process.Dispose();
            _trail?.Dispose();
        }

        private void Append(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_output)
            {
                _output.AppendLine(line);
            }
        }
    }
}
