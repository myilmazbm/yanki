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
        string? mediaOption = arguments.String("--media");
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
        await using MediaServer? media = mediaOption is null ? null : MediaServer.From(arguments, folder);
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
                return await RunAsync(cluster, traffic, runId, folder, reportPath, extra, search, files, secret, cancellationToken, push, media);
            }
            finally
            {
                await ClusterCommands.StopAllAsync(cluster, CancellationToken.None);
                await push.CleanUpAsync(connection, CancellationToken.None);
            }
        }

        if (files is null)
        {
            return await RunAsync(cluster, traffic, runId, folder, reportPath, extra, search, files, secret, cancellationToken, media: media);
        }

        files.Prepare();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  M4 file load: share folder {files.BlobRoot} (plans to write up to {files.PlannedGb:F1} GB; {files.FreeGbAtStart:F0} GB free, {files.RequiredFreeGb:F0} GB required), scanner {files.Scanner}, roles api,worker (yanki-testnode)."));
        try
        {
            return await RunAsync(cluster, traffic, runId, folder, reportPath, extra, search, files, secret, cancellationToken, media: media);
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
        PushLoad? push = null,
        MediaServer? media = null)
    {
        NodeInfo node = cluster.Nodes[0];
        string? nodeMask = CoreLayout.Union(cluster.Nodes);
        NodeLaunch? launch = files?.Launch() ?? push?.Launch(node);
        long? liveCallsAtStart = media is null ? null : await LiveCallsAsync(SqlSide.ConnectionString(cluster.Database), cancellationToken);
        if (media is not null)
        {
            // M5: the media server first (its webhook points at node 0), then the node with the media node configured.
            await media.StartAsync(cluster, node, nodeMask, cancellationToken);
            launch = launch is null
                ? new NodeLaunch("yanki", node.Role, [], media.NodeSettings(node))
                : launch with { Settings = [.. launch.Settings, .. media.NodeSettings(node)] };
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  M5 media: {media.Version} (SHA-256 checked) on {string.Join(", ", media.Sockets)}; node 0 configured with media node {MediaServer.NodeName}."));
        }

        await ClusterCommands.StartNodesAsync(cluster, [node], secret, mesh: false, runId, nodeMask, cancellationToken, launch);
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

        // M5 (m5-measure-load): the processor time of the run's own processes, by process id.
        await using var cpu = new CpuSampler();
        cpu.Watch("node-0", node.Pid);
        if (cluster.Database.CreatedInstance)
        {
            cpu.Watch("sql", await SqlSide.ProcessIdAsync(connection, cancellationToken));
        }

        if (media?.Pid is { } livekitPid)
        {
            cpu.Watch("livekit", livekitPid);
        }

        string wsReport = Path.Combine(folder, "wsload-report.json");
        List<string> wsArguments = traffic.Arguments([node], 0, withFanout: true);
        wsArguments.AddRange(["--report", wsReport, "--run-id", runId, .. files?.WsloadArguments() ?? [], .. extra]);
        ulong? generatorMask = cluster.Affinity.Generator is { } g ? Native.ParseHex(g) : null;
        int wsExit;
        using (ToolProcess generator = ToolProcess.Start("yanki-wsload", wsArguments, Path.Combine(folder, "wsload.log"), generatorMask))
        {
            cpu.Watch("generator", generator.Id);
            cpu.Start();
            wsExit = await generator.WaitAsync(cancellationToken);
        }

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

        long? liveCallsAtEnd = null;
        if (media is not null)
        {
            await media.ReadRoomsAsync(cancellationToken);
            liveCallsAtEnd = await LiveCallsAsync(connection, cancellationToken);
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

            if (media is not null)
            {
                media.Write(json);

                // Calls ringing or live in the database before the node started and after the generator ended (both should
                // be 0: a run starts from no live call and leaves none).
                json.WriteNumber("liveCallsAtStart", liveCallsAtStart ?? -1);
                json.WriteNumber("liveCallsAtEnd", liveCallsAtEnd ?? -1);
            }

            cpu.Write(json, CpuWindows(wsReport));

            // M5: the node's media, call job and card instruments as its dump has them (diagnostic, never judged).
            WriteM5Meters(json, node.DumpPath);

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

    /// <summary>
    /// The processor windows of a load run, from the generator's report: its steady window and, with a reconnect wave, the
    /// ten seconds before the wave, its first ten and its first fifteen seconds (docs/m5-measurements.md section 1, P39 b,
    /// and the m5-calls-finish entry).
    /// </summary>
    internal static List<(string Name, DateTime From, DateTime To)> CpuWindows(string wsReport)
    {
        var windows = new List<(string, DateTime, DateTime)>();
        if (!File.Exists(wsReport))
        {
            return windows;
        }

        using FileStream stream = File.OpenRead(wsReport);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("trafficStartUtc", out JsonElement started) || !root.TryGetProperty("config", out JsonElement config))
        {
            return windows;
        }

        DateTime traffic = started.GetDateTime().ToUniversalTime();
        TimeSpan warmup = TimeSpan.FromSeconds(config.GetProperty("warmupSeconds").GetDouble());
        TimeSpan duration = TimeSpan.FromSeconds(config.GetProperty("durationSeconds").GetDouble());
        DateTime steady = traffic + warmup;
        windows.Add(("steady", steady, steady + duration));
        if (config.TryGetProperty("reconnectAtSeconds", out JsonElement at) && at.ValueKind == JsonValueKind.Number)
        {
            DateTime wave = steady + TimeSpan.FromSeconds(at.GetDouble());
            windows.Add(("beforeWave10s", wave - TimeSpan.FromSeconds(10), wave));
            windows.Add(("waveFirst10s", wave, wave + TimeSpan.FromSeconds(10)));
            windows.Add(("waveFirst15s", wave, wave + TimeSpan.FromSeconds(15)));
        }

        return windows;
    }

    /// <summary>Calls ringing or live (<c>dbo.calls.state</c> below ended: stored 0 ringing, 1 active, 2 ended).</summary>
    private static async Task<long> LiveCallsAsync(string connection, CancellationToken cancellationToken)
    {
        await using var sql = new Microsoft.Data.SqlClient.SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new Microsoft.Data.SqlClient.SqlCommand("SELECT COUNT_BIG(*) FROM dbo.calls WHERE state < 2;", sql);
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    /// <summary>The dump's series of the M5 meters (media, call jobs, cards, push), copied as they are.</summary>
    private static void WriteM5Meters(Utf8JsonWriter json, string? dumpPath)
    {
        json.WriteStartArray("m5Meters");
        if (dumpPath is not null && File.Exists(dumpPath))
        {
            using FileStream stream = File.OpenRead(dumpPath);
            using JsonDocument document = JsonDocument.Parse(stream);
            foreach (JsonElement series in document.RootElement.EnumerateArray())
            {
                if (series.TryGetProperty("instrument", out JsonElement name) && name.GetString() is { } instrument
                    && (instrument.StartsWith("yanki.media.", StringComparison.Ordinal)
                        || instrument.StartsWith("yanki.calls.", StringComparison.Ordinal)
                        || instrument.StartsWith("yanki.push.", StringComparison.Ordinal)))
                {
                    series.WriteTo(json);
                }
            }
        }

        json.WriteEndArray();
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
