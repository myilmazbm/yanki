using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// §1.3 item 3 as one command on a cluster that is up: node 0 alone (mesh off) restarted with a fresh dump, the item's
/// traffic from <c>yanki-wsload</c>, a graceful stop for the dump, one verdict and one report. Exit 0 passed, 1 a
/// criterion failed, 3 the run is invalid.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LoadCommand
{
    public static async Task<int> RunAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        int users = arguments.Int("--users", Math.Min(cluster.Users.Count, 15_000));
        var traffic = RunSupport.Traffic.From(arguments, cluster, users);
        string runId = RunSupport.NewRunId("load");
        string? reportPath = arguments.String("--report");
        List<string> extra = arguments.PassThrough("--wsload:");
        bool search = arguments.Has("--search");
        ClusterCommands.Unused(arguments);
        if (users > cluster.Users.Count)
        {
            throw new UsageException($"--users {users} is more than the {cluster.Users.Count} seeded users.");
        }

        byte[] secret = ClusterCommands.Secret();
        string folder = RunSupport.RunFolder(cluster, runId);
        reportPath ??= Path.Combine(folder, "load-report.json");
        Console.WriteLine($"Load run {runId}: one node, {users} users; files in {folder}");

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        await RunSupport.WaitPastSeedAsync(cluster, cancellationToken);
        NodeInfo node = cluster.Nodes[0];
        string? nodeMask = CoreLayout.Union(cluster.Nodes);
        await ClusterCommands.StartNodesAsync(cluster, [node], secret, mesh: false, runId, nodeMask, cancellationToken);
        List<SearchNodes.SearchNodeState> searchBefore = [];
        if (search)
        {
            if (cluster.SearchNodes.Count == 0)
            {
                throw new UsageException("--search needs search processes: run 'search up' first.");
            }

            await SearchNodes.StartAsync(cluster, secret, TimeSpan.FromMinutes(30), cancellationToken);
            searchBefore = await SearchNodes.ReadStateAsync(cluster, cancellationToken);
        }

        string sqlMask = await RunSupport.ApplySqlAffinityAsync(cluster, cancellationToken);
        SqlSide.CacheState cacheBefore = await SqlSide.ReadCacheStateAsync(SqlSide.ConnectionString(cluster.Database), cancellationToken);

        string wsReport = Path.Combine(folder, "wsload-report.json");
        List<string> wsArguments = traffic.Arguments([node], 0, withFanout: true);
        wsArguments.AddRange(["--report", wsReport, "--run-id", runId, .. extra]);
        ulong? generatorMask = cluster.Affinity.Generator is { } g ? Native.ParseHex(g) : null;
        int wsExit = await ToolProcess.RunAsync("yanki-wsload", wsArguments, Path.Combine(folder, "wsload.log"), generatorMask, null, cancellationToken);

        SqlSide.CacheState cacheAfter = await SqlSide.ReadCacheStateAsync(SqlSide.ConnectionString(cluster.Database), cancellationToken);
        string? sqlSchedulersAtEnd = cluster.Affinity.Sql is not null && cluster.Database.CreatedInstance && cluster.Database.LocalDbInstance is not null
            ? await SqlSide.OnlineSchedulerMaskAsync(SqlSide.ConnectionString(cluster.Database), cancellationToken)
            : null;
        List<SearchNodes.SearchNodeState> searchAfter = search ? await SearchNodes.ReadStateAsync(cluster, cancellationToken) : [];
        bool searchRunning = search && cluster.SearchNodes.All(n => { using Process? p = NodeHost.Find(n); return p is not null; });
        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        RunSupport.DumpTotals dump = RunSupport.ReadDump(node.DumpPath);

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

        if (sqlSchedulersAtEnd is not null && sqlSchedulersAtEnd != cluster.Affinity.Sql)
        {
            invalid.Add($"SQL Server's online schedulers at the end ({sqlSchedulersAtEnd}) are not the stated mask ({cluster.Affinity.Sql})");
        }

        if (search && !searchRunning)
        {
            invalid.Add("a search process was not running at the end of the run (the condition 'search role running' did not hold)");
        }

        if (!dump.Present)
        {
            invalid.Add("the node wrote no instrument dump (it did not stop gracefully)");
        }

        if (dump.QueueOverflows > 0 || dump.FramesDropped > 0)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"server: {dump.QueueOverflows} queue overflows, {dump.FramesDropped} dropped frames (must be 0)"));
        }

        string verdict = invalid.Count > 0 ? "invalid" : failures.Count > 0 ? "failed" : "passed";
        await using (FileStream file = File.Create(reportPath))
        await using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("tool", "yanki-cluster load");
            json.WriteString("format", "yanki-e2e-load/1");
            json.WriteString("criterion", "docs/m2-plan.md §1.3 item 3 (docs/load-tools.md \"§1.3 madde 3\")");
            json.WriteString("runId", runId);
            json.WriteString("generatedUtc", DateTime.UtcNow);
            json.WriteString("verdict", verdict);
            RunSupport.WriteStrings(json, "invalidReasons", invalid);
            RunSupport.WriteStrings(json, "failures", failures);
            RunSupport.WriteConditions(json, cluster, nodeMask, sqlMask, nodes: 1, mesh: false);
            traffic.Write(json);
            RunSupport.WriteCacheState(json, cacheBefore, cacheAfter);
            if (sqlSchedulersAtEnd is not null)
            {
                json.WriteString("sqlSchedulersAtEnd", sqlSchedulersAtEnd);
            }

            if (search)
            {
                json.WriteStartObject("search");
                json.WriteNumber("processes", cluster.SearchNodes.Count);
                json.WriteString("mask", cluster.SearchNodes[0].Affinity ?? "none");
                json.WriteBoolean("runningAtEnd", searchRunning);
                SearchNodes.Write(json, "before", searchBefore);
                SearchNodes.Write(json, "after", searchAfter);
                json.WriteEndObject();
            }

            RunSupport.WriteDump(json, "server", dump);
            RunSupport.CopyFrom(json, wsReport, "generator");
            json.WriteEndObject();
        }

        Console.WriteLine($"Load run {runId}: {verdict.ToUpperInvariant()}{string.Concat(invalid.Concat(failures).Select(r => Environment.NewLine + "  - " + r))}");
        Console.WriteLine($"Report: {reportPath}");
        return verdict switch { "passed" => 0, "failed" => 1, _ => 3 };
    }
}
