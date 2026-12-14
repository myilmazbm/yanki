using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// §1.3 item 3 as one command on a cluster that is up: node 0 alone (mesh off) restarted with a fresh dump, the item's
/// traffic from <c>yanki-wsload</c>, a graceful stop for the dump, one verdict and one report. Exit 0 passed, 1 a
/// criterion failed, 3 the run is invalid. With <c>--files</c>, M4 line 8 on top of it (<see cref="FilesLoad"/>). With
/// <c>--push off|measure</c>, M5's push comparison (<see cref="PushLoad"/>).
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
        string folder = Path.Combine(cluster.Root, "runs", runId);
        FilesLoad? files = FilesLoad.From(arguments, folder, cluster.Root, runId, traffic.Duration);
        PushLoad? pushOption = PushLoad.From(arguments, folder);
        ClusterCommands.Unused(arguments);
        if (files is not null && pushOption is not null)
        {
            throw new UsageException("--files and --push cannot be combined: each runs node 0 as the test node with its own options.");
        }
        if (users > cluster.Users.Count)
        {
            throw new UsageException($"--users {users} is more than the {cluster.Users.Count} seeded users.");
        }

        byte[] secret = ClusterCommands.Secret();
        folder = RunSupport.RunFolder(cluster, runId);
        reportPath ??= Path.Combine(folder, "load-report.json");
        Console.WriteLine($"Load run {runId}: one node, {users} users; files in {folder}");

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        await RunSupport.WaitPastSeedAsync(cluster, cancellationToken);
        if (pushOption is not null)
        {
            // The folder is final now: the test node's record and the run's key are made there.
            PushLoad push = PushLoad.From(arguments, folder)!;
            string connection = SqlSide.ConnectionString(cluster.Database);
            await push.PrepareAsync(connection, cancellationToken);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  M5 push {push.Mode}: node 0 as yanki-testnode; {push.Subscriptions} subscriptions seeded."));
            try
            {
                return await RunAsync(cluster, traffic, runId, folder, reportPath, extra, search, files, secret, cancellationToken, push);
            }
            finally
            {
                await ClusterCommands.StopAllAsync(cluster, CancellationToken.None);
                await push.CleanUpAsync(connection, CancellationToken.None);
            }
        }

        if (files is null)
        {
            return await RunAsync(cluster, traffic, runId, folder, reportPath, extra, search, files, secret, cancellationToken);
        }

        files.Prepare();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  M4 file load: share folder {files.BlobRoot} (plans to write up to {files.PlannedGb:F1} GB; {files.FreeGbAtStart:F0} GB free, {files.RequiredFreeGb:F0} GB required), scanner {files.Scanner}, roles api,worker (yanki-testnode)."));
        try
        {
            return await RunAsync(cluster, traffic, runId, folder, reportPath, extra, search, files, secret, cancellationToken);
        }
        finally
        {
            // Also after a failed or interrupted run: the node goes first (it holds files open), then the folder.
            await ClusterCommands.StopAllAsync(cluster, CancellationToken.None);
            (long bytes, bool removed) = files.RemoveBlobs();
            Console.WriteLine(removed
                ? string.Create(CultureInfo.InvariantCulture, $"  Share folder gone ({bytes / 1e9:F2} GB removed now; the report says what it held at the end).")
                : files.DefaultRoot
                    ? $"  NOT REMOVED: the share folder {files.BlobRoot}. 'down' removes it with the cluster folder, or remove it by hand."
                    : $"  NOT REMOVED: the share folder {files.BlobRoot} (--blob-root). Remove it by hand; 'down' does not know it.");
        }
    }

    private static async Task<int> RunAsync(
        ClusterDescription cluster,
        RunSupport.Traffic traffic,
        string runId,
        string folder,
        string reportPath,
        List<string> extra,
        bool search,
        FilesLoad? files,
        byte[] secret,
        CancellationToken cancellationToken,
        PushLoad? push = null)
    {
        NodeInfo node = cluster.Nodes[0];
        string? nodeMask = CoreLayout.Union(cluster.Nodes);
        await ClusterCommands.StartNodesAsync(cluster, [node], secret, mesh: false, runId, nodeMask, cancellationToken, files?.Launch() ?? push?.Launch(node));
        string connection = SqlSide.ConnectionString(cluster.Database);
        using var sampling = new CancellationTokenSource();
        Task sampler = files?.SampleAsync(node, connection, sampling.Token) ?? Task.CompletedTask;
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
        SqlSide.CacheState cacheBefore = await SqlSide.ReadCacheStateAsync(connection, cancellationToken);

        string wsReport = Path.Combine(folder, "wsload-report.json");
        List<string> wsArguments = traffic.Arguments([node], 0, withFanout: true);
        wsArguments.AddRange(["--report", wsReport, "--run-id", runId, .. files?.WsloadArguments() ?? [], .. extra]);
        ulong? generatorMask = cluster.Affinity.Generator is { } g ? Native.ParseHex(g) : null;
        int wsExit = await ToolProcess.RunAsync("yanki-wsload", wsArguments, Path.Combine(folder, "wsload.log"), generatorMask, null, cancellationToken);
        DateTime wsEndedUtc = DateTime.UtcNow;

        SqlSide.CacheState cacheAfter = await SqlSide.ReadCacheStateAsync(connection, cancellationToken);
        string? sqlAffinityAtEnd = cluster.Affinity.Sql is not null && cluster.Database.CreatedInstance && cluster.Database.LocalDbInstance is not null
            ? await SqlSide.AffinityAsync(connection, cancellationToken)
            : null;
        List<SearchNodes.SearchNodeState> searchAfter = search ? await SearchNodes.ReadStateAsync(cluster, cancellationToken) : [];
        bool searchRunning = search && cluster.SearchNodes.All(n => { using Process? p = NodeHost.Find(n); return p is not null; });
        (bool drained, double drainSeconds) = (true, 0);
        (string? provider, string? providerVersion) = (null, null);
        if (files is not null)
        {
            Console.WriteLine("  Waiting for the scan queue to drain.");
            (drained, drainSeconds) = await files.DrainAsync(connection, cancellationToken);
            (provider, providerVersion) = await FilesLoad.ProviderAsync(connection, node.NodeId, cancellationToken);
        }

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        await sampling.CancelAsync();
        await sampler;
        RunSupport.DumpTotals dump = RunSupport.ReadDump(node.DumpPath);
        List<AttachmentGroup> groups = files is null ? [] : await files.AttachmentsAsync(connection, cancellationToken);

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
            case 4:
                invalid.Add("yanki-wsload refused to start its traffic: fewer welcomed chat senders than twice --upload-concurrency (wsload.log says how many); not a run");
                break;
            default:
                invalid.Add(string.Create(CultureInfo.InvariantCulture, $"yanki-wsload exited with {wsExit}"));
                break;
        }

        if (sqlAffinityAtEnd is not null && sqlAffinityAtEnd != cluster.Affinity.Sql)
        {
            invalid.Add($"SQL Server's process mask at the end ({sqlAffinityAtEnd}) is not the stated mask ({cluster.Affinity.Sql})");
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

        (long blobBytes, bool blobsRemoved) = (0, true);
        if (files is not null)
        {
            FilesRule.Judge(files.Facts(groups, drained), invalid, failures);

            // The node has stopped: the share folder goes now, and the report says whether it went (the caller's finally
            // removes it again after a failed run, and says so on the console).
            (blobBytes, blobsRemoved) = files.RemoveBlobs();
        }

        string verdict = invalid.Count > 0 ? "invalid" : failures.Count > 0 ? "failed" : "passed";

        // Decision 3 of 2026-12-06: the summary line names the share whenever the node marked it unavailable in the run or
        // the generator got 503 (whatever the verdict: a run that failed because of the share says so).
        // The second decisions' 2: a slot that found no free chat sender is named too (only senders that lost their
        // connection can bring it about once the generator's start check passed).
        string? share = files?.ShareSummary(wsReport, wsEndedUtc);
        string? idle = files is null ? null : FilesRule.IdleSentence(FilesLoad.ReadNoFreeSender(wsReport));
        string summary = verdict.ToUpperInvariant() + string.Concat(new[] { share, idle }.OfType<string>().Select(static x => "; " + x));
        await using (FileStream file = File.Create(reportPath))
        await using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("tool", "yanki-cluster load");
            json.WriteString("format", files is null ? "yanki-e2e-load/1" : "yanki-e2e-load/2");
            json.WriteString("criterion", files is null
                ? "docs/m2-plan.md §1.3 item 3 (docs/load-tools.md \"§1.3 madde 3\")"
                : "docs/m4-plan.md §1.3 line 8 on M3 item 3's load (docs/load-tools.md \"M4 eklemeleri\")");
            json.WriteString("runId", runId);
            json.WriteString("generatedUtc", DateTime.UtcNow);
            json.WriteString("verdict", verdict);
            json.WriteString("summary", summary);
            RunSupport.WriteStrings(json, "invalidReasons", invalid);
            RunSupport.WriteStrings(json, "failures", failures);
            RunSupport.WriteConditions(json, cluster, nodeMask, sqlMask, nodes: 1, mesh: false);
            traffic.Write(json);
            RunSupport.WriteCacheState(json, cacheBefore, cacheAfter);
            if (sqlAffinityAtEnd is not null)
            {
                json.WriteString("sqlAffinityAtEnd", sqlAffinityAtEnd);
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

            // Which program node 0 ran (yanki, or yanki-testnode for the file load): the runtime summary under "server"
            // says how it ran.
            json.WriteString("serverProgram", node.ProgramName);
            RunSupport.WriteDump(json, "server", dump);
            if (files is not null)
            {
                files.Write(json, wsReport, node.DumpPath, new FilesWriteInput(groups, drained, drainSeconds, provider, providerVersion, blobBytes, blobsRemoved, wsEndedUtc));
            }

            if (push is not null)
            {
                (DateTime from, DateTime to) = SteadyWindow(wsReport, traffic);
                push.Write(json, from, to);
            }

            RunSupport.CopyFrom(json, wsReport, "generator");
            json.WriteEndObject();
        }

        if (push is not null)
        {
            Console.WriteLine(push.Summary(reportPath));
        }

        Console.WriteLine($"Load run {runId}: {summary}{string.Concat(invalid.Concat(failures).Select(r => Environment.NewLine + "  - " + r))}");
        Console.WriteLine($"Report: {reportPath}");
        return verdict switch { "passed" => 0, "failed" => 1, _ => 3 };
    }

    /// <summary>The generator's steady window: its traffic start plus the warm-up, for the duration.</summary>
    private static (DateTime From, DateTime To) SteadyWindow(string wsReport, RunSupport.Traffic traffic)
    {
        if (!File.Exists(wsReport))
        {
            return (DateTime.MaxValue, DateTime.MaxValue);
        }

        using FileStream stream = File.OpenRead(wsReport);
        using JsonDocument document = JsonDocument.Parse(stream);
        DateTime start = document.RootElement.GetProperty("trafficStartUtc").GetDateTime().ToUniversalTime();
        DateTime from = start + traffic.Warmup;
        return (from, from + traffic.Duration);
    }
}
