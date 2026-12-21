using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// How one start of a node differs from the cluster's own (M4 line 8's load run): another program of this build (the
/// test node, <c>yanki-testnode</c>, with its own options first), another role, extra settings.
/// </summary>
internal sealed record NodeLaunch(string Program, string Role, IReadOnlyList<string> ProgramOptions, IReadOnlyList<string> Settings);

/// <summary>A moment taken on both clocks (docs/load-tools.md "Ortak kurallar": every event on both).</summary>
internal readonly record struct Stamp(long Ticks, DateTime Utc)
{
    public static Stamp Now() => new(Stopwatch.GetTimestamp(), DateTime.UtcNow);
}

/// <summary>
/// Starts, stops and kills the <c>yanki.exe</c> processes of a cluster. A node runs without a window (its own hidden
/// console), logs to files in its folder at Information (the mesh link events are read from there), writes its
/// instrument dump on a graceful stop, and gets its connection string and PFX password through its environment only.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class NodeHost
{
    /// <summary>Environment variable that carries a node's PFX password to it (its name, not its value, is configuration).</summary>
    public const string PfxPasswordVariable = "YANKICLUSTER_PFX_PASSWORD";

    private const int LinkUpEventId = 1600;

    public static string ToolDirectory => AppContext.BaseDirectory;

    /// <summary>
    /// A sibling program of the same build: <c>yanki</c> from <c>server/src/Yanki.Server</c>, the tools from
    /// <c>server/tools/&lt;project&gt;</c>, each in its own <c>bin/&lt;configuration&gt;/&lt;tfm&gt;</c> folder.
    /// </summary>
    /// <summary>
    /// M5 (m5-measure-load, <c>wave --server-build</c>): the folder of another build's <c>yanki.exe</c> to run as the node
    /// (an older tree's server against this build's tools and cluster); null runs this build's own.
    /// </summary>
    public static string? ServerBuildOverride { get; set; }

    public static string Program(string name)
    {
        if (name == "yanki" && ServerBuildOverride is { } other)
        {
            string overridden = Path.Combine(other, "yanki.exe");
            return File.Exists(overridden) ? overridden : throw new FileNotFoundException("--server-build names no folder with yanki.exe.", overridden);
        }

        var tfm = new DirectoryInfo(Path.TrimEndingDirectorySeparator(ToolDirectory));
        string configuration = tfm.Parent!.Name;
        string server = Path.GetFullPath(Path.Combine(tfm.FullName, "..", "..", "..", "..", ".."));
        string project = name switch
        {
            "yanki" => Path.Combine(server, "src", "Yanki.Server"),
            "yanki-wsload" => Path.Combine(server, "tools", "Yanki.WsLoad"),
            "yanki-seed" => Path.Combine(server, "tools", "Yanki.Seed"),
            "yanki-cluster" => Path.Combine(server, "tools", "Yanki.Cluster"),
            "yanki-testnode" => Path.Combine(server, "tools", "Yanki.TestNode"),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };
        string path = Path.Combine(project, "bin", configuration, tfm.Name, name + ".exe");
        return File.Exists(path) ? path : throw new FileNotFoundException($"{name}.exe of this build ({configuration}) is missing; build server/Yanki.slnx.", path);
    }

    /// <summary>Password of a node's throw-away PFX, derived from the run secret (never stored).</summary>
    public static string PfxPassword(byte[] secret, string nodeId)
    {
        byte[] mac = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes("yanki-cluster-pfx/v1/" + nodeId));
        return Base64Url.EncodeToString(mac);
    }

    /// <summary>A self-signed mesh certificate with both purposes (client and server authentication), valid for 30 days.</summary>
    public static X509Certificate2 CreateCertificate(string nodeId)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={nodeId}.cluster.corp.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.2"), new Oid("1.3.6.1.5.5.7.3.1")],
            critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
    }

    /// <summary>Starts node <paramref name="node"/>; returns once the process runs (not yet ready).</summary>
    public static Process Start(ClusterDescription cluster, NodeInfo node, byte[] secret, bool mesh, string? dumpLabel, string? affinity = null, NodeLaunch? launch = null)
    {
        ProcessStartInfo start = Prepare(cluster, node, secret, mesh, dumpLabel, launch);
        Native.KeepStandardHandles();
        Native.AllowCtrlC();
        Process process = Process.Start(start) ?? throw new InvalidOperationException($"{node.NodeId} did not start.");
        if ((affinity ?? node.Affinity) is { } mask)
        {
            process.ProcessorAffinity = checked((IntPtr)(long)Native.ParseHex(mask));
        }

        node.Pid = process.Id;
        node.StartedUtc = DateTime.UtcNow;
        node.State = "running";
        return process;
    }

    /// <summary>
    /// Runs the node's start once more with its output captured, for a start that ended at once: a configuration
    /// refusal is printed to the console before the file log exists. The output names settings, never their secrets.
    /// </summary>
    public static async Task<string> DiagnoseAsync(ClusterDescription cluster, NodeInfo node, byte[] secret, CancellationToken cancellationToken, NodeLaunch? launch = null)
    {
        ProcessStartInfo start = Prepare(cluster, node, secret, node.Mesh, "diagnose", launch);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{node.NodeId} did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill();
            return "(the diagnostic start kept running; the first start's failure did not repeat)";
        }

        return (await output + await error).Trim();
    }

    private static ProcessStartInfo Prepare(ClusterDescription cluster, NodeInfo node, byte[] secret, bool mesh, string? dumpLabel, NodeLaunch? launch)
    {
        node.ProgramName = launch?.Program ?? "yanki";
        Directory.CreateDirectory(node.DataDirectory);
        Directory.CreateDirectory(node.LogDirectory);
        node.Starts++;
        mesh |= cluster.SearchMesh;
        node.Mesh = mesh;
        node.DumpPath = Path.Combine(node.DataDirectory, string.Create(
            CultureInfo.InvariantCulture,
            $"dump-{node.Starts:D3}{(dumpLabel is null ? string.Empty : "-" + dumpLabel)}.json"));
        if (File.Exists(node.DumpPath))
        {
            File.Delete(node.DumpPath);
        }

        var start = new ProcessStartInfo(Program(node.ProgramName))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = node.DataDirectory,
        };
        foreach (string option in launch?.ProgramOptions ?? [])
        {
            start.ArgumentList.Add(option);
        }

        string port = new Uri(node.HttpUrl).Port.ToString(CultureInfo.InvariantCulture);
        string[] arguments =
        [
            "serve",
            "--environment", "Production",
            "--data-dir", node.DataDirectory,
            "--role", launch?.Role ?? node.Role,
            "--urls", $"http://127.0.0.1:{port}",
            "--set", "Yanki:Database:MigrateOnStartup=false",
            "--set", "Yanki:Server:AllowInsecureHttp=true",
            "--set", "Yanki:Server:Certificate:Source=DevCert",
            "--set", "Yanki:Server:DrainSeconds=0",
            "--set", "Yanki:Realtime:AllowDevTokens=false",
            "--set", $"Yanki:Realtime:InstrumentDumpPath={node.DumpPath}",
            "--set", "Yanki:Logging:EventLog=false",
            "--set", "Yanki:Logging:Console=false",
            "--set", $"Yanki:Logging:Directory={node.LogDirectory}",
            "--set", "Yanki:Logging:MinimumLevel=Information",
            "--set", $"Yanki:Node:Id={node.NodeId}",
            "--set", $"Yanki:Cluster:Enabled={(mesh ? "true" : "false")}",
            "--set", $"Yanki:Cluster:MeshPort={node.MeshPort.ToString(CultureInfo.InvariantCulture)}",

            // Every node of the cluster runs on this machine: the mesh listens on loopback only (and the node publishes
            // 127.0.0.1 as the host its peers dial), so Windows Firewall never asks about a node.
            "--set", "Yanki:Cluster:MeshListenAddress=127.0.0.1",
            "--set", "Yanki:Cluster:Certificate:Source=Pfx",
            "--set", $"Yanki:Cluster:Certificate:PfxPath={node.PfxPath}",
            "--set", $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={PfxPasswordVariable}",
        ];
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (node.IndexDirectory is { } index)
        {
            start.ArgumentList.Add("--set");
            start.ArgumentList.Add($"Yanki:Search:IndexDirectory={index}");
        }

        for (int i = 0; i < cluster.Nodes.Count; i++)
        {
            start.ArgumentList.Add("--set");
            start.ArgumentList.Add($"Yanki:Cluster:AllowedPeerThumbprints:{i.ToString(CultureInfo.InvariantCulture)}={cluster.Nodes[i].Thumbprint}");
        }

        for (int i = 0; i < cluster.SearchNodes.Count; i++)
        {
            start.ArgumentList.Add("--set");
            start.ArgumentList.Add($"Yanki:Cluster:AllowedPeerThumbprints:{(cluster.Nodes.Count + i).ToString(CultureInfo.InvariantCulture)}={cluster.SearchNodes[i].Thumbprint}");
        }

        foreach (string setting in cluster.NodeSettings.Concat(launch?.Settings ?? []))
        {
            start.ArgumentList.Add("--set");
            start.ArgumentList.Add(setting);
        }

        // The node gets exactly the secrets it needs, through its environment; nothing inherited maps into its configuration.
        foreach (string key in start.Environment.Keys.Where(static k =>
            k.StartsWith("YANKI_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("Yanki__", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("YANKILOAD_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("YANKICLUSTER_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(key);
        }

        start.Environment.Remove("ASPNETCORE_ENVIRONMENT");
        start.Environment.Remove("DOTNET_ENVIRONMENT");
        start.Environment["YANKI_Database__ConnectionString"] = SqlSide.ConnectionString(cluster.Database);
        start.Environment[PfxPasswordVariable] = PfxPassword(secret, node.NodeId);

        return start;
    }

    /// <summary>The running process of <paramref name="node"/>, or null when it is gone (or the pid is someone else's now).</summary>
    public static Process? Find(NodeInfo node)
    {
        if (node.Pid == 0)
        {
            return null;
        }

        try
        {
            Process process = Process.GetProcessById(node.Pid);
            if (process.HasExited || !string.Equals(process.ProcessName, node.ProgramName, StringComparison.OrdinalIgnoreCase)
                || (node.StartedUtc is { } started && Math.Abs((process.StartTime.ToUniversalTime() - started).TotalSeconds) > 30))
            {
                process.Dispose();
                return null;
            }

            return process;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Waits for <c>/readyz</c> to answer 200.</summary>
    public static async Task WaitReadyAsync(NodeInfo node, Process? process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(node.HttpUrl), Timeout = TimeSpan.FromSeconds(5) };
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (process is { HasExited: true })
            {
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{node.NodeId} exited with code {process.ExitCode} during start; see its log folder."));
            }

            try
            {
                using HttpResponseMessage ready = await http.GetAsync(new Uri("/readyz", UriKind.Relative), cancellationToken);
                if (ready.IsSuccessStatusCode)
                {
                    return;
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

            await Task.Delay(100, cancellationToken);
        }

        throw new TimeoutException($"{node.NodeId} was not ready within {timeout.TotalSeconds:F0} s.");
    }

    /// <summary>The log files of a node with their current lengths: where a scan for this start's events begins.</summary>
    public static Dictionary<string, long> LogMarks(NodeInfo node) =>
        Directory.Exists(node.LogDirectory)
            ? Directory.GetFiles(node.LogDirectory, "*.log").ToDictionary(static f => f, static f => new FileInfo(f).Length, StringComparer.OrdinalIgnoreCase)
            : [];

    /// <summary>Peers the node logged a link-up to (event 1600) since <paramref name="marks"/>.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A log line that is being written or does not parse is skipped; the next scan reads it.")]
    public static HashSet<string> LinksUpSince(NodeInfo node, Dictionary<string, long> marks)
    {
        var peers = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(node.LogDirectory))
        {
            return peers;
        }

        foreach (string file in Directory.GetFiles(node.LogDirectory, "*.log"))
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(marks.TryGetValue(file, out long from) ? Math.Min(from, stream.Length) : 0, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (!line.Contains("\"PeerNodeId\"", StringComparison.Ordinal) || !line.Contains("1600", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    try
                    {
                        using JsonDocument entry = JsonDocument.Parse(line);
                        JsonElement root = entry.RootElement;
                        if (root.TryGetProperty("EventId", out JsonElement id) && id.ValueKind == JsonValueKind.Object
                            && id.TryGetProperty("Id", out JsonElement number) && number.GetInt32() == LinkUpEventId
                            && root.TryGetProperty("PeerNodeId", out JsonElement peer) && peer.GetString() is { } name)
                        {
                            peers.Add(name);
                        }
                    }
                    catch (JsonException)
                    {
                        // A line being written.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Rolled or locked for a moment.
            }
        }

        return peers;
    }

    /// <summary>Waits until the node logged a link-up to every other running mesh node.</summary>
    public static async Task WaitLinksAsync(NodeInfo node, IEnumerable<NodeInfo> peers, Dictionary<string, long> marks, TimeSpan timeout, CancellationToken cancellationToken)
    {
        HashSet<string> expected = [.. peers.Where(p => p.NodeId != node.NodeId && p.State == "running" && p.Mesh).Select(p => p.NodeId)];
        var clock = Stopwatch.StartNew();
        while (true)
        {
            HashSet<string> up = LinksUpSince(node, marks);
            if (expected.IsSubsetOf(up))
            {
                return;
            }

            if (clock.Elapsed > timeout)
            {
                throw new TimeoutException($"{node.NodeId}: mesh links to {string.Join(", ", expected.Except(up))} not up within {timeout.TotalSeconds:F0} s.");
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    /// <summary>Kills the node the hard way (<c>TerminateProcess</c>); the stamp is taken just before the call.</summary>
    public static (Stamp Kill, Stamp Exited) Kill(NodeInfo node, Process process)
    {
        Stamp kill = Stamp.Now();
        process.Kill(entireProcessTree: false);
        process.WaitForExit();
        Stamp exited = Stamp.Now();
        node.State = "killed";
        node.Pid = 0;
        return (kill, exited);
    }

    /// <summary>Stops the node gracefully (Ctrl+C on its console): it drains, writes its dump and says NodeBye. Kills it after <paramref name="timeout"/>.</summary>
    public static async Task<bool> StopAsync(NodeInfo node, Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var helper = new ProcessStartInfo(Path.Combine(ToolDirectory, "yanki-cluster.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        helper.ArgumentList.Add("__interrupt");
        helper.ArgumentList.Add(process.Id.ToString(CultureInfo.InvariantCulture));
        using (Process signal = Process.Start(helper) ?? throw new InvalidOperationException("The interrupt helper did not start."))
        {
            await signal.WaitForExitAsync(cancellationToken);
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(timeout);
        bool graceful = true;
        try
        {
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            graceful = false;
            process.Kill(entireProcessTree: false);
            await process.WaitForExitAsync(cancellationToken);
        }

        node.State = graceful ? "stopped" : "killed";
        node.Pid = 0;
        return graceful;
    }
}
