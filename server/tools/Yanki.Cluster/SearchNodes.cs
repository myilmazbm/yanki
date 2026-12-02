using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Yanki.Cluster;

/// <summary>
/// The search-role processes of a cluster (M3; docs/m3-plan.md §1.3 item 3: the load run with "the search role and its
/// indexer running", two search processes): each with its own index directory in the cluster folder, mesh off (they
/// index from SQL; nothing in the load run queries them). <c>search up</c> starts them and waits until each is ready
/// (the first start builds the index from SQL); a load run with <c>--search</c> starts the ones not running and
/// records their state; <c>search down</c> stops them gracefully.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SearchNodes
{
    public static async Task<int> CommandAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        string action = arguments.Positional.Count == 1 ? arguments.Positional[0] : string.Empty;
        int count = arguments.Int("--count", 2);
        string? cores = arguments.String("--search-cores");
        TimeSpan timeout = arguments.Duration("--ready-timeout", TimeSpan.FromHours(4));
        string? meshSetting = arguments.String("--mesh");
        ClusterCommands.Unused(arguments);
        switch (action)
        {
            case "up":
                bool meshBefore = cluster.SearchMesh;
                int searchNodesBefore = cluster.SearchNodes.Count;
                if (meshSetting is not null)
                {
                    cluster.SearchMesh = meshSetting switch
                    {
                        "on" => true,
                        "off" => false,
                        _ => throw new UsageException("--mesh is on or off."),
                    };
                }

                Ensure(cluster, count, cores);
                await StartAsync(cluster, ClusterCommands.Secret(), timeout, cancellationToken);
                if (cluster.SearchMesh)
                {
                    bool changed = !meshBefore || cluster.SearchNodes.Count != searchNodesBefore;
                    await StartApiNodesForMeshAsync(cluster, changed, cancellationToken);
                }

                return ClusterCommands.Ok;
            case "down":
                await StopAsync(cluster, cancellationToken);
                return ClusterCommands.Ok;
            case "status":
                foreach (SearchNodeState state in await ReadStateAsync(cluster, cancellationToken))
                {
                    Console.WriteLine(state);
                }

                return ClusterCommands.Ok;
            default:
                throw new UsageException("'search' needs up, down or status.");
        }
    }

    /// <summary>Adds search nodes up to <paramref name="count"/> (a node that exists keeps its index and ports).</summary>
    public static void Ensure(ClusterDescription cluster, int count, string? cores)
    {
        string? mask = cores is null ? null : CoreLayout.MaskOf(cores);
        for (int i = cluster.SearchNodes.Count; i < count; i++)
        {
            string nodeId = string.Create(CultureInfo.InvariantCulture, $"{cluster.Name}-s{i}");
            string folder = Path.Combine(cluster.Root, "search", "s" + i.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            using X509Certificate2 certificate = NodeHost.CreateCertificate(nodeId);
            string pfx = Path.Combine(folder, "mesh.pfx");
            File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pfx, NodeHost.PfxPassword(ClusterCommands.Secret(), nodeId)));
            int port = FreePort();
            cluster.SearchNodes.Add(new NodeInfo
            {
                Index = i,
                NodeId = nodeId,
                HttpUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}"),
                WsUrl = string.Create(CultureInfo.InvariantCulture, $"ws://127.0.0.1:{port}/ws"),
                MeshPort = FreePort(),
                Thumbprint = certificate.Thumbprint,
                PfxPath = pfx,
                DataDirectory = Path.Combine(folder, "data"),
                LogDirectory = Path.Combine(folder, "logs"),
                IndexDirectory = Path.Combine(folder, "index"),
                Affinity = mask,
                Role = "search",
            });
        }

        cluster.Write();
    }

    /// <summary>Starts every search node that is not running and waits until each answers <c>/readyz</c> 200.</summary>
    public static async Task StartAsync(ClusterDescription cluster, byte[] secret, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = new List<(NodeInfo Node, Process Process)>();
        foreach (NodeInfo node in cluster.SearchNodes)
        {
            using Process? running = NodeHost.Find(node);
            if (running is null)
            {
                started.Add((node, NodeHost.Start(cluster, node, secret, mesh: false, dumpLabel: "search")));
            }
        }

        cluster.Write();
        var clock = Stopwatch.StartNew();
        try
        {
            await Task.WhenAll(started.Select(s => NodeHost.WaitReadyAsync(s.Node, s.Process, timeout, cancellationToken)));
        }
        finally
        {
            foreach ((NodeInfo node, Process process) in started)
            {
                if (process.HasExited)
                {
                    node.State = "exited";
                    node.Pid = 0;
                }

                process.Dispose();
            }

            cluster.Write();
        }

        foreach ((NodeInfo node, _) in started)
        {
            await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"  {node.NodeId} ready (pid {node.Pid}); {clock.Elapsed.TotalSeconds:F0} s after the start."));
        }
    }

    /// <summary>
    /// With the mesh on, an api node reaches the search processes only when it started with the mesh on and with their
    /// certificates in its allow-list: the api nodes that are stopped start now (after the search processes are ready, as
    /// <c>start</c> would); one that is running keeps its start's settings and is named, for a <c>stop</c> and <c>start</c>,
    /// when it started without the mesh or when this <c>search up</c> added search processes or turned the mesh on
    /// (<paramref name="changed"/>: their certificates are not in the allow-list of a node that was already running).
    /// </summary>
    private static async Task StartApiNodesForMeshAsync(ClusterDescription cluster, bool changed, CancellationToken cancellationToken)
    {
        var stopped = new List<NodeInfo>();
        foreach (NodeInfo node in cluster.Nodes)
        {
            using Process? running = NodeHost.Find(node);
            if (running is null)
            {
                stopped.Add(node);
            }
            else if (!node.Mesh)
            {
                await Console.Out.WriteLineAsync($"  {node.NodeId} is running without the mesh: no search query reaches the search processes until it is stopped and started.");
            }
            else if (changed)
            {
                await Console.Out.WriteLineAsync($"  {node.NodeId} was running before the search processes were added or the mesh was turned on: it reaches only the ones in its allow-list until it is stopped and started.");
            }
        }

        if (stopped.Count > 0)
        {
            await ClusterCommands.StartNodesAsync(cluster, stopped, ClusterCommands.Secret(), mesh: cluster.Nodes.Count > 1, label: null, affinity: null, cancellationToken);
        }
    }

    public static async Task StopAsync(ClusterDescription cluster, CancellationToken cancellationToken)
    {
        foreach (NodeInfo node in cluster.SearchNodes)
        {
            using Process? process = NodeHost.Find(node);
            if (process is not null)
            {
                await NodeHost.StopAsync(node, process, TimeSpan.FromSeconds(120), cancellationToken);
            }
        }

        cluster.Write();
    }

    /// <summary>One search node's row in <c>search_nodes</c> (docs/data-model.md), as the load report records it.</summary>
    public sealed record SearchNodeState(string NodeId, bool Ready, long Documents, int? FeedLagMs, long? IndexBytes, DateTime UpdatedUtc);

    public static async Task<List<SearchNodeState>> ReadStateAsync(ClusterDescription cluster, CancellationToken cancellationToken)
    {
        var states = new List<SearchNodeState>();
        await using var connection = new SqlConnection(SqlSide.ConnectionString(cluster.Database));
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT node_id, ready, document_count, feed_lag_ms, index_bytes, updated_at FROM dbo.search_nodes ORDER BY node_id;",
            connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(new SearchNodeState(
                reader.GetString(0),
                reader.GetBoolean(1),
                reader.GetInt64(2),
                await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetInt32(3),
                await reader.IsDBNullAsync(4, cancellationToken) ? null : reader.GetInt64(4),
                DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)));
        }

        return states;
    }

    public static void Write(Utf8JsonWriter json, string name, IReadOnlyList<SearchNodeState> states)
    {
        json.WriteStartArray(name);
        foreach (SearchNodeState s in states)
        {
            json.WriteStartObject();
            json.WriteString("nodeId", s.NodeId);
            json.WriteBoolean("ready", s.Ready);
            json.WriteNumber("documents", s.Documents);
            if (s.FeedLagMs is { } lag)
            {
                json.WriteNumber("feedLagMs", lag);
            }

            if (s.IndexBytes is { } bytes)
            {
                json.WriteNumber("indexBytes", bytes);
            }

            json.WriteString("updatedUtc", s.UpdatedUtc);
            json.WriteEndObject();
        }

        json.WriteEndArray();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
