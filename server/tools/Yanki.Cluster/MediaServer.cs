using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// M5 (m5-measure-load; docs/m5-plan.md P57 c, K3): the media server of a load run, configured as an installation is, so
/// that the node's own work for a call (room placement through the room service, the media tokens, the webhooks LiveKit
/// sends, the reconciliation's listings) is inside the measurement. <c>load --media &lt;livekit-server.exe&gt;</c>: the
/// official binary, its SHA-256 checked against the digest file beside it (<c>&lt;exe&gt;.sha256</c>); a key pair made in
/// memory for the run; the node's key stored through the product's own <c>media-node set-key</c> handler (the test
/// node's verb, which substitutes only the privilege check; the secret on standard input); LiveKit started as a plain
/// child process in the driver's kill-on-close job, every listener on 127.0.0.1 (TURN off, ICE/TCP off), its keys in its
/// environment only, its webhook pointed at node 0, the installation's room rules (<c>deploy/livekit/livekit.yaml</c>'s
/// <c>room</c> and <c>token_revocation</c> blocks); a refusal and a stop when it holds a socket beyond loopback. It is
/// stopped by its process id when the run ends. Neither the key, the secret nor a media token is written to any file,
/// log or report.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class MediaServer : IAsyncDisposable
{
    /// <summary>The media node's name in the node's settings and in the webhook's path.</summary>
    public const string NodeName = "media-1";

    private readonly string _binary;
    private readonly string _folder;
    private readonly string _apiKey;
    private readonly string _secret;
    private readonly SemaphoreSlim _logGate = new(1, 1);
    private Process? _process;

    private MediaServer(string binary, string folder)
    {
        _binary = binary;
        _folder = folder;
        _apiKey = "APIload" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        _secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(36));
        Port = FreeTcpPort();
        UdpPort = FreeUdpPort();
    }

    public int Port { get; }

    public int UdpPort { get; }

    public string Url => string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}");

    public string? Digest { get; private set; }

    public string? Version { get; private set; }

    public int? Pid => _process?.Id;

    /// <summary>What LiveKit listened on (netstat of its process), for the report.</summary>
    public List<string> Sockets { get; private set; } = [];

    /// <summary>Rooms LiveKit held at the end of the run (its room service), or null when the listing failed.</summary>
    public int? RoomsAtEnd { get; private set; }

    /// <summary>The option of <c>load --media</c>; null without it.</summary>
    public static MediaServer? From(ClusterArguments arguments, string folder)
    {
        string? binary = arguments.String("--media");
        if (binary is null)
        {
            return null;
        }

        binary = Path.GetFullPath(binary);
        return File.Exists(binary)
            ? new MediaServer(binary, Path.Combine(folder, "livekit"))
            : throw new UsageException($"--media names no file: {binary}");
    }

    /// <summary>
    /// The settings a node starts with: the media node by name and address, the node's own origin as its public address
    /// (the media answer's signalling address is built on it; Bearer clients are not affected), the key ring protected to
    /// this account.
    /// </summary>
    public IReadOnlyList<string> NodeSettings(NodeInfo node) =>
    [
        $"Yanki:Media:Nodes:0:Name={NodeName}",
        $"Yanki:Media:Nodes:0:Url={Url}",
        $"Yanki:Server:PublicUrl={node.HttpUrl.TrimEnd('/')}",

        // The key ring in SQL protected with DPAPI-NG to this account: the media node's key is a protected cluster secret,
        // as on an installation (there: the nodes' group). Nothing is written outside the cluster's database.
        "Yanki:Identity:KeyRing:ProtectionDescriptor=LOCAL=user",
    ];

    /// <summary>Checks the binary, stores the node's key and starts LiveKit; throws (after stopping it) on any failure.</summary>
    public async Task StartAsync(ClusterDescription cluster, NodeInfo node, string? affinity, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_folder);
        Digest = await VerifyDigestAsync(_binary, cancellationToken);
        Version = (await RunCaptureAsync(_binary, ["--version"], null, null, cancellationToken)).Output.Trim();
        await SetNodeKeyAsync(cluster, node, cancellationToken);

        string config = Path.Combine(_folder, "livekit.yaml");
        string webhook = $"{node.HttpUrl.TrimEnd('/')}/internal/livekit/webhook/{NodeName}";
        await File.WriteAllTextAsync(config, Config(webhook), cancellationToken);
        var start = new ProcessStartInfo(_binary)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _folder,
        };
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(config);
        foreach (string key in start.Environment.Keys.Where(static k => k.StartsWith("YANKI", StringComparison.OrdinalIgnoreCase) || k.StartsWith("LIVEKIT", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(key);
        }

        start.Environment["LIVEKIT_KEYS"] = $"{_apiKey}: {_secret}";
        _process = Process.Start(start) ?? throw new InvalidOperationException("livekit-server.exe did not start.");
        Native.JoinToolJob(_process);
        if (affinity is { } mask)
        {
            _process.ProcessorAffinity = checked((IntPtr)(long)Native.ParseHex(mask));
        }

        var log = new StreamWriter(Path.Combine(_folder, "livekit.log"), append: true) { AutoFlush = true };
        _ = PumpAsync(_process.StandardOutput, log);
        _ = PumpAsync(_process.StandardError, log);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException($"livekit-server.exe exited with {_process.ExitCode.ToString(CultureInfo.InvariantCulture)}; see {_folder}");
            }

            try
            {
                using HttpResponseMessage answer = await http.GetAsync(new Uri(Url + "/"), cancellationToken);
                if (answer.IsSuccessStatusCode)
                {
                    break;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // One probe timed out.
            }

            if (clock.Elapsed > TimeSpan.FromSeconds(30))
            {
                throw new TimeoutException($"livekit-server.exe was not ready in 30 s; see {_folder}");
            }

            await Task.Delay(250, cancellationToken);
        }

        Sockets = await SocketsOfAsync(_process.Id, cancellationToken);
        List<string> outside = [.. Sockets.Where(static s => !s.EndsWith("127.0.0.1", StringComparison.Ordinal) && !s.Contains(" 127.0.0.1:", StringComparison.Ordinal))];
        if (outside.Count > 0)
        {
            throw new InvalidOperationException($"livekit-server.exe holds sockets beyond loopback ({string.Join(", ", outside)}): stopped");
        }
    }

    /// <summary>Reads the rooms LiveKit holds (its room service, <c>ListRooms</c>, with a token signed for the call).</summary>
    public async Task ReadRoomsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Url + "/twirp/livekit.RoomService/ListRooms"))
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", RoomListToken());
            using HttpResponseMessage answer = await http.SendAsync(request, cancellationToken);
            if (!answer.IsSuccessStatusCode)
            {
                return;
            }

            using JsonDocument body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancellationToken));
            RoomsAtEnd = body.RootElement.TryGetProperty("rooms", out JsonElement rooms) && rooms.ValueKind == JsonValueKind.Array ? rooms.GetArrayLength() : 0;
        }
        catch (HttpRequestException)
        {
            // Left null: the report says the listing failed.
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Lines of LiveKit's own log that name a room's start or end and the webhooks it sent (counted, never copied).</summary>
    public (int Lines, int RoomStarted, int RoomFinished, int Webhooks, int Errors) LogCounts()
    {
        string path = Path.Combine(_folder, "livekit.log");
        if (!File.Exists(path))
        {
            return default;
        }

        int lines = 0, started = 0, finished = 0, hooks = 0, errors = 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            lines++;
            if (line.Contains("room_started", StringComparison.Ordinal))
            {
                started++;
            }

            if (line.Contains("room_finished", StringComparison.Ordinal))
            {
                finished++;
            }

            if (line.Contains("webhook", StringComparison.OrdinalIgnoreCase))
            {
                hooks++;
            }

            if (line.Contains("\"level\":\"error\"", StringComparison.Ordinal) || line.Contains("\tERROR\t", StringComparison.Ordinal))
            {
                errors++;
            }
        }

        return (lines, started, finished, hooks, errors);
    }

    public void Write(Utf8JsonWriter json)
    {
        (int lines, int started, int finished, int hooks, int errors) = LogCounts();
        json.WriteStartObject("media");
        json.WriteString("binary", Path.GetFileName(_binary));
        json.WriteString("sha256", Digest);
        json.WriteString("version", Version);
        json.WriteString("node", NodeName);
        json.WriteStartArray("sockets");
        foreach (string socket in Sockets)
        {
            json.WriteStringValue(socket);
        }

        json.WriteEndArray();
        if (RoomsAtEnd is { } rooms)
        {
            json.WriteNumber("roomsAtEnd", rooms);
        }
        else
        {
            json.WriteNull("roomsAtEnd");
        }

        json.WriteStartObject("log");
        json.WriteNumber("lines", lines);
        json.WriteNumber("roomStarted", started);
        json.WriteNumber("roomFinished", finished);
        json.WriteNumber("webhookLines", hooks);
        json.WriteNumber("errorLines", errors);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false } process)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }

        _process?.Dispose();
        _logGate.Dispose();
    }

    private string Config(string webhook)
    {
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"port: {Port}"),
            "bind_addresses:",
            "  - 127.0.0.1",
            "rtc:",
            string.Create(CultureInfo.InvariantCulture, $"  udp_port: {UdpPort}"),
            "  tcp_port: 0",
            "  node_ip: 127.0.0.1",
            "  use_external_ip: false",
            "  enable_loopback_candidate: true",

            // What a joining client is told to ask; left out, with TURN off, public STUN servers. Not the media address
            // itself: no call connects then (clients/apps/web/e2e/rig/media.ts).
            "  stun_servers:",
            string.Create(CultureInfo.InvariantCulture, $"    - 127.0.0.2:{UdpPort}"),
            "  ips:",
            "    includes:",
            "      - 127.0.0.1/32",
            "turn:",
            "  enabled: false",
        };
        if (!WebhookOff)
        {
            lines.AddRange(["webhook:", $"  api_key: {_apiKey}", "  urls:", $"    - {webhook}"]);
        }

        lines.AddRange(InstallationRules());
        lines.Add("logging:");
        lines.Add("  json: true");
        lines.Add("  level: info");
        lines.Add(string.Empty);
        return string.Join('\n', lines);
    }

    /// <summary>The <c>room</c> and <c>token_revocation</c> blocks of the installation's <c>deploy/livekit/livekit.yaml</c>.</summary>
    private static List<string> InstallationRules()
    {
        string server = Path.GetFullPath(Path.Combine(NodeHost.ToolDirectory, "..", "..", "..", "..", ".."));
        string file = Path.Combine(server, "..", "deploy", "livekit", "livekit.yaml");
        var kept = new List<string>();
        bool inside = false;
        foreach (string line in File.ReadAllLines(file))
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                inside = line.StartsWith("room:", StringComparison.Ordinal) || line.StartsWith("token_revocation:", StringComparison.Ordinal);
            }

            string trimmed = line.Trim();
            if (inside && trimmed.Length > 0 && !trimmed.StartsWith('#'))
            {
                kept.Add(line);
            }
        }

        return kept.Any(static l => l.StartsWith("room:", StringComparison.Ordinal))
            ? kept
            : throw new InvalidOperationException("deploy/livekit/livekit.yaml has no room block.");
    }

    /// <summary>The product's <c>media-node set-key</c> handler through the test node's verb; the secret on standard input.</summary>
    private async Task SetNodeKeyAsync(ClusterDescription cluster, NodeInfo node, CancellationToken cancellationToken)
    {
        string data = Path.Combine(_folder, "set-key-data");
        Directory.CreateDirectory(data);
        List<string> arguments =
        [
            "--testnode-media-set-key", NodeName, "--key-name", _apiKey,
            "--environment", "Production", "--data-dir", data, "--role", node.Role,
            "--set", "Yanki:Logging:EventLog=false", "--set", "Yanki:Logging:Console=false",
            "--set", $"Yanki:Logging:Directory={Path.Combine(data, "logs")}",
        ];
        foreach (string setting in NodeSettings(node))
        {
            arguments.Add("--set");
            arguments.Add(setting);
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["YANKI_Database__ConnectionString"] = SqlSide.ConnectionString(cluster.Database),
        };
        (int code, string output) = await RunCaptureAsync(NodeHost.Program("yanki-testnode"), arguments, environment, _secret + "\n", cancellationToken);

        // The command never echoes the secret or the key's name (MediaNodeCommand): its output may be shown.
        if (code != 0)
        {
            throw new InvalidOperationException($"yanki-testnode --testnode-media-set-key exited with {code.ToString(CultureInfo.InvariantCulture)}: {output.Trim()}");
        }
    }

    private static async Task<(int Code, string Output)> RunCaptureAsync(string program, IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment, string? input, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (string key in start.Environment.Keys.Where(static k => k.StartsWith("YANKI", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Yanki__", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(key);
        }

        foreach ((string key, string value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[key] = value;
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output + await error);
    }

    private static async Task<string> VerifyDigestAsync(string binary, CancellationToken cancellationToken)
    {
        string digestFile = binary + ".sha256";
        if (!File.Exists(digestFile))
        {
            throw new UsageException($"--media: the digest file {digestFile} is missing (the binary is checked against it before use).");
        }

        string expected = (await File.ReadAllTextAsync(digestFile, cancellationToken)).Trim().Split((char[])[' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries)[0];
        await using FileStream stream = File.OpenRead(binary);
        string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)
            ? actual
            : throw new InvalidOperationException($"--media: {Path.GetFileName(binary)}'s SHA-256 is not the one in {Path.GetFileName(digestFile)}.");
    }

    /// <summary>A room-service token (HS256) allowed only to list rooms, valid for a minute; made for one call, never kept.</summary>
    private string RoomListToken()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = Base64Url.EncodeToString("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8);
        string payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"iss\":\"{_apiKey}\",\"nbf\":{now - 5},\"exp\":{now + 60},\"video\":{{\"roomList\":true}}}}")));
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_secret), Encoding.ASCII.GetBytes(header + "." + payload));
        return header + "." + payload + "." + Base64Url.EncodeToString(signature);
    }

    private static async Task<List<string>> SocketsOfAsync(int pid, CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (string protocol in new[] { "TCP", "UDP", "TCPv6", "UDPv6" })
        {
            (_, string output) = await RunCaptureAsync("netstat", ["-ano", "-p", protocol], null, null, cancellationToken);
            foreach (string line in output.Split('\n'))
            {
                string[] columns = line.Trim().Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length < 4 || columns[^1] != pid.ToString(CultureInfo.InvariantCulture) || !columns[0].StartsWith(protocol[..3], StringComparison.Ordinal))
                {
                    continue;
                }

                if (columns[0].StartsWith("TCP", StringComparison.Ordinal) && columns[3] != "LISTENING")
                {
                    continue;
                }

                found.Add(columns[0] + " " + columns[1]);
            }
        }

        return [.. found];
    }

    private async Task PumpAsync(StreamReader reader, StreamWriter log)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                await _logGate.WaitAsync();
                try
                {
                    await log.WriteLineAsync(line);
                }
                finally
                {
                    _logGate.Release();
                }
            }
        }
        catch (IOException)
        {
            // The process ended.
        }
        catch (ObjectDisposedException)
        {
            // The process ended.
        }
    }

    private static int FreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static int FreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }
}
