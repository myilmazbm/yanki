using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// M5 (m5-measure-load): a reconnect-wave run on one or more nodes of a cluster that is up, for the diagnostic
/// comparisons of docs/m5-measurements.md (P39 b's wave with two devices per person, the node's processor after the
/// disconnect, the recovery read with and without the calls read). The nodes are restarted with fresh dumps (the mesh on
/// when there are two or more), the traffic is <c>yanki-wsload</c> over all their endpoints (first endpoint spread), with
/// the wave and every other generator option passed through (<c>--wsload:&lt;option&gt; &lt;value&gt;</c>). With
/// <c>--mesh-probe</c> every node runs as the test node with <c>--testnode-mesh-dump</c> (the mesh link's frames, bytes and
/// peer queue depth as the node's own writer sees them); with <c>--media</c> LiveKit runs as in <see cref="LoadCommand"/>
/// and every node is configured with it. The report (<c>yanki-e2e-wave/1</c>) carries the generator's report, every
/// node's dump totals, the probe's counts and the processor time of every process of the run in the steady window and
/// around the wave. Exit 0 passed, 1 a check failed, 3 invalid (the generator's verdict, 0 queue overflows and dropped
/// frames on every node, a dump from every node).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WaveCommand
{
    public static async Task<int> RunAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        int nodeCount = arguments.Int("--nodes", cluster.Nodes.Count);
        int users = arguments.Int("--users", Math.Min(cluster.Users.Count, 6_000));
        var traffic = RunSupport.Traffic.From(arguments, cluster, users, TimeSpan.FromSeconds(60));
        bool probe = arguments.Has("--mesh-probe");
        string? mediaOption = arguments.String("--media");
        string? reportPath = arguments.String("--report");
        string? serverBuild = arguments.String("--server-build");
        List<string> extra = arguments.PassThrough("--wsload:");
        ClusterCommands.Unused(arguments);
        if (serverBuild is not null)
        {
            if (probe || mediaOption is not null)
            {
                throw new UsageException("--server-build runs another build's yanki.exe: it cannot be combined with --mesh-probe or --media.");
            }

            NodeHost.ServerBuildOverride = Path.GetFullPath(serverBuild);
        }

        if (nodeCount < 1 || nodeCount > cluster.Nodes.Count)
        {
            throw new UsageException($"--nodes must be 1 to {cluster.Nodes.Count}.");
        }

        if (probe && nodeCount < 2)
        {
            throw new UsageException("--mesh-probe needs two or more nodes (the mesh is on only then).");
        }

        byte[] secret = ClusterCommands.Secret();
        string runId = RunSupport.NewRunId("wave");
        string folder = RunSupport.RunFolder(cluster, runId);
        reportPath ??= Path.Combine(folder, "wave-report.json");
        await using MediaServer? media = mediaOption is null ? null : MediaServer.From(arguments, folder);
        List<NodeInfo> nodes = [.. cluster.Nodes.Take(nodeCount)];
        bool mesh = nodeCount > 1;
        Console.WriteLine($"Wave run {runId}: {nodeCount} node(s), mesh {(mesh ? "on" : "off")}, {users} users; files in {folder}");

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        await RunSupport.WaitPastSeedAsync(cluster, cancellationToken);
        string? nodeMask = nodeCount == 1 ? CoreLayout.Union(cluster.Nodes) : null;
        if (media is not null)
        {
            await media.StartAsync(cluster, nodes[0], nodeMask ?? nodes[0].Affinity, cancellationToken);
        }

        try
        {
            foreach (NodeInfo node in nodes)
            {
                List<string> options = probe ? ["--testnode-mesh-dump", MeshDump(folder, node)] : [];
                NodeLaunch? launch = probe || media is not null
                    ? new NodeLaunch(probe ? "yanki-testnode" : "yanki", node.Role, options, media?.NodeSettings(node) ?? [])
                    : null;
                await ClusterCommands.StartNodesAsync(cluster, [node], secret, mesh, runId, nodeMask, cancellationToken, launch);
            }

            // Each start above waited for the started node's links to the nodes already running (StartNodesAsync).
            string connection = SqlSide.ConnectionString(cluster.Database);
            string sqlMask = await RunSupport.ApplySqlAffinityAsync(cluster, cancellationToken);
            await using var cpu = new CpuSampler();
            foreach (NodeInfo node in nodes)
            {
                cpu.Watch("node-" + node.Index.ToString(CultureInfo.InvariantCulture), node.Pid);
            }

            if (cluster.Database.CreatedInstance)
            {
                cpu.Watch("sql", await SqlSide.ProcessIdAsync(connection, cancellationToken));
            }

            if (media?.Pid is { } livekitPid)
            {
                cpu.Watch("livekit", livekitPid);
            }

            string wsReport = Path.Combine(folder, "wsload-report.json");
            List<string> wsArguments = traffic.Arguments(nodes, 0, withFanout: true);
            wsArguments.AddRange(["--report", wsReport, "--run-id", runId, .. extra]);
            ulong? generatorMask = cluster.Affinity.Generator is { } g ? Native.ParseHex(g) : null;
            int wsExit;
            using (ToolProcess generator = ToolProcess.Start("yanki-wsload", wsArguments, Path.Combine(folder, "wsload.log"), generatorMask))
            {
                cpu.Watch("generator", generator.Id);
                cpu.Start();
                wsExit = await generator.WaitAsync(cancellationToken);
            }

            if (media is not null)
            {
                await media.ReadRoomsAsync(cancellationToken);
            }

            await ClusterCommands.StopAllAsync(cluster, cancellationToken);
            var dumps = nodes.Select(n => (Node: n, Dump: RunSupport.ReadDump(n.DumpPath))).ToList();

            var failures = new List<string>();
            var invalid = new List<string>();
            switch (wsExit)
            {
                case 0:
                    break;
                case 1:
                    failures.Add("yanki-wsload: a check failed (see generator.checks)");
                    break;
                case 3:
                    invalid.Add("yanki-wsload: the run is invalid (see generator.invalidReasons)");
                    break;
                default:
                    invalid.Add(string.Create(CultureInfo.InvariantCulture, $"yanki-wsload exited with {wsExit}"));
                    break;
            }

            foreach ((NodeInfo node, RunSupport.DumpTotals dump) in dumps)
            {
                if (!dump.Present)
                {
                    invalid.Add($"{node.NodeId} wrote no instrument dump (it did not stop gracefully)");
                }

                if (dump.QueueOverflows > 0 || dump.FramesDropped > 0 || dump.MeshFramesDropped > 0)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"{node.NodeId}: {dump.QueueOverflows} queue overflows, {dump.FramesDropped} dropped frames, {dump.MeshFramesDropped} dropped mesh frames (must be 0)"));
                }
            }

            string verdict = invalid.Count > 0 ? "invalid" : failures.Count > 0 ? "failed" : "passed";
            List<(string Name, DateTime From, DateTime To)> windows = LoadCommand.CpuWindows(wsReport);
            await using (FileStream file = File.Create(reportPath))
            await using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteString("tool", "yanki-cluster wave");
                json.WriteString("format", "yanki-e2e-wave/1");
                json.WriteString("runId", runId);
                json.WriteString("generatedUtc", DateTime.UtcNow);
                json.WriteString("verdict", verdict);
                RunSupport.WriteStrings(json, "invalidReasons", invalid);
                RunSupport.WriteStrings(json, "failures", failures);
                RunSupport.WriteConditions(json, cluster, nodeMask ?? string.Join("/", nodes.Select(static n => n.Affinity ?? "none")), sqlMask, nodes: nodeCount, mesh);
                traffic.Write(json);
                json.WriteString("serverProgram", probe ? "yanki-testnode (--testnode-mesh-dump)" : serverBuild is null ? "yanki" : "yanki of another build (--server-build)");
                json.WriteStartObject("servers");
                foreach ((NodeInfo node, RunSupport.DumpTotals dump) in dumps)
                {
                    RunSupport.WriteDump(json, node.NodeId, dump);
                }

                json.WriteEndObject();
                json.WriteStartObject("meshProbe");
                foreach (NodeInfo node in nodes)
                {
                    string path = MeshDump(folder, node);
                    if (probe && File.Exists(path))
                    {
                        await using FileStream stream = File.OpenRead(path);
                        using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                        json.WritePropertyName(node.NodeId);
                        document.RootElement.WriteTo(json);
                    }
                }

                json.WriteEndObject();
                if (media is not null)
                {
                    media.Write(json);
                }

                cpu.Write(json, windows);
                RunSupport.CopyFrom(json, wsReport, "generator");
                json.WriteEndObject();
            }

            foreach ((string name, DateTime from, DateTime to) in windows)
            {
                Console.WriteLine("  " + cpu.Line(name, from, to));
            }

            Console.WriteLine($"Wave run {runId}: {verdict.ToUpperInvariant()}{string.Concat(invalid.Concat(failures).Select(r => Environment.NewLine + "  - " + r))}");
            Console.WriteLine($"Report: {reportPath}");
            return verdict switch { "passed" => 0, "failed" => 1, _ => 3 };
        }
        finally
        {
            await ClusterCommands.StopAllAsync(cluster, CancellationToken.None);
        }
    }

    private static string MeshDump(string folder, NodeInfo node) =>
        Path.Combine(folder, "mesh-" + node.Index.ToString(CultureInfo.InvariantCulture) + ".json");
}
