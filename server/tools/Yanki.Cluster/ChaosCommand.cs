using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// §1.3 item 4 as one command on a cluster that is up (docs/load-tools.md "§1.3 madde 4"): every node restarted with a
/// fresh dump; the item-3 traffic spread over the nodes and a canary process pinned evenly to them; at least
/// <c>--kills</c> kills of a node chosen at random among those that hold a third of the canaries and a hot-channel
/// sender, at random moments (seeded); each kill restarted and waited for to <c>t_recovered</c>; then every criterion
/// evaluated per kill. Exit 0 passed, 1 a criterion failed, 3 invalid.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ChaosCommand
{
    private const double ReconnectLimitMs = 5_000;
    private const double SyncLimitMs = 15_000;
    private static readonly TimeSpan DeliveryDeadline = TimeSpan.FromSeconds(10);

    public static async Task<int> RunAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        int canaries = arguments.Int("--canaries", 30);
        int users = arguments.Int("--users", Math.Min(cluster.Users.Count - canaries, 15_000));
        var traffic = RunSupport.Traffic.From(arguments, cluster, users, minSteady: TimeSpan.Zero);
        traffic = traffic with { MinSteady = traffic.Duration };
        int kills = arguments.Int("--kills", 3);
        int requiredKills = arguments.Int("--required-kills", 3);
        int seed = arguments.String("--seed") is null ? Random.Shared.Next(1, int.MaxValue) : arguments.Int("--seed", 1);
        TimeSpan minGap = arguments.Duration("--min-gap", TimeSpan.FromSeconds(10));
        TimeSpan restartDelay = arguments.Duration("--restart-delay", TimeSpan.Zero);
        TimeSpan recoverTimeout = arguments.Duration("--recover-timeout", TimeSpan.FromSeconds(120));
        double canaryChat = arguments.Double("--canary-chat-rate", 2);
        string? reportPath = arguments.String("--report");
        List<string> extra = arguments.PassThrough("--wsload:");
        ClusterCommands.Unused(arguments);
        if (cluster.Nodes.Count < 2)
        {
            throw new UsageException("A chaos run needs a cluster of at least two nodes (the criterion: three).");
        }

        if (users + canaries > cluster.Users.Count)
        {
            throw new UsageException($"--users {users} + --canaries {canaries} is more than the {cluster.Users.Count} seeded users.");
        }

        byte[] secret = ClusterCommands.Secret();
        string runId = RunSupport.NewRunId("chaos");
        string folder = RunSupport.RunFolder(cluster, runId);
        reportPath ??= Path.Combine(folder, "chaos-report.json");
        var random = new Random(seed);
        Console.WriteLine($"Chaos run {runId}: {cluster.Nodes.Count} nodes, {users} users + {canaries} canaries, {kills} kills, seed {seed.ToString(CultureInfo.InvariantCulture)}; files in {folder}");

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        await RunSupport.WaitPastSeedAsync(cluster, cancellationToken);
        await ClusterCommands.StartNodesAsync(cluster, cluster.Nodes, secret, mesh: true, runId, null, cancellationToken);
        string sqlMask = await RunSupport.ApplySqlAffinityAsync(cluster, cancellationToken);
        ulong? generatorMask = cluster.Affinity.Generator is { } g ? Native.ParseHex(g) : null;

        string Files(string role, string kind) => Path.Combine(folder, $"{role}-{kind}");
        List<string> mainArguments = traffic.Arguments(cluster.Nodes, 0, withFanout: true);
        mainArguments.AddRange(Outputs("main", runId + "m"));
        mainArguments.AddRange(["--allow-resync", .. extra]);
        var canaryTraffic = traffic with { Users = canaries, ChatRate = canaryChat, Ramp = Math.Max(1, canaries) };
        List<string> canaryArguments = canaryTraffic.Arguments(cluster.Nodes, users, withFanout: false);
        canaryArguments.AddRange(Outputs("canary", runId + "c"));
        canaryArguments.Add("--allow-resync");

        List<string> Outputs(string role, string id) =>
        [
            "--report", Files(role, "report.json"), "--ledger", Files(role, "ledger.json"),
            "--events", Files(role, "events.json"), "--status", Files(role, "status.json"), "--run-id", id,
        ];

        var records = new List<KillRecord>();
        var notes = new List<string>();
        var loopFailures = new List<string>();
        int mainExit;
        int canaryExit = -1;
        using (ToolProcess main = ToolProcess.Start("yanki-wsload", mainArguments, Files("main", "wsload.log"), generatorMask))
        {
            // The canaries start once every generator client is welcomed and synced (its traffic began): a canary's
            // message from before a generator client's first /sync would be history for that client.
            while (RunSupport.ReadStatus(Files("main", "status.json")) is not { Phase: not "ramp" } && !main.Process.HasExited)
            {
                await Task.Delay(250, cancellationToken);
            }

            using ToolProcess? canary = canaries > 0 ? ToolProcess.Start("yanki-wsload", canaryArguments, Files("canary", "wsload.log"), generatorMask, echo: false) : null;
            await KillLoopAsync(cluster, secret, records, notes, loopFailures, random, kills, minGap, restartDelay, recoverTimeout, Files("main", "status.json"), canary is null ? null : Files("canary", "status.json"), main, cancellationToken);
            mainExit = await main.WaitAsync(cancellationToken);
            if (canary is not null)
            {
                canaryExit = await canary.WaitAsync(cancellationToken);
            }
        }

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);

        // The loss and 10 s criteria against SQL, per kill.
        string auditPath = Path.Combine(folder, "audit.json");
        var auditArguments = new List<string> { "audit", "--ledger", Files("main", "ledger.json") };
        if (canaries > 0)
        {
            auditArguments.AddRange(["--ledger", Files("canary", "ledger.json")]);
        }

        auditArguments.AddRange(["--deadline-seconds", "10", "--report", auditPath]);
        foreach (KillRecord kill in records)
        {
            auditArguments.AddRange(["--kill", kill.Kill.Utc.ToString("O", CultureInfo.InvariantCulture)]);
        }

        int auditExit = await ToolProcess.RunAsync("yanki-seed", auditArguments, Path.Combine(folder, "audit.log"), null, RunSupport.ToolEnvironment(cluster), cancellationToken);

        return Evaluate(cluster, runId, seed, traffic, canaries, requiredKills, records, notes, loopFailures, folder, reportPath, sqlMask, mainExit, canaryExit, auditExit, auditPath);
    }

    private static async Task KillLoopAsync(
        ClusterDescription cluster,
        byte[] secret,
        List<KillRecord> records,
        List<string> notes,
        List<string> failures,
        Random random,
        int kills,
        TimeSpan minGap,
        TimeSpan restartDelay,
        TimeSpan recoverTimeout,
        string mainStatus,
        string? canaryStatus,
        ToolProcess main,
        CancellationToken cancellationToken)
    {
        // Wait for the steady state of the generator.
        RunSupport.Status? status;
        while (true)
        {
            status = RunSupport.ReadStatus(mainStatus);
            if (main.Process.HasExited)
            {
                notes.Add("the generator exited before its steady state");
                return;
            }

            if (status is { Phase: "traffic", SteadyStart: > 0 } && Stopwatch.GetTimestamp() >= status.SteadyStart)
            {
                break;
            }

            await Task.Delay(250, cancellationToken);
        }

        long steadyEnd = status.SteadyEnd;
        long frequency = Stopwatch.Frequency;
        long cycleReserve = 40 * frequency;
        long basis = Stopwatch.GetTimestamp();
        for (int k = 1; k <= kills; k++)
        {
            int left = kills - k + 1;
            long earliest = basis + (long)(minGap.TotalSeconds * frequency);
            long slack = Math.Max(0, steadyEnd - earliest - (left * cycleReserve));
            long at = earliest + (long)(random.NextDouble() * slack / left);
            if (at + cycleReserve > steadyEnd)
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture, $"kill {k}: less than {cycleReserve / frequency} s of steady state left; not done"));
                break;
            }

            while (Stopwatch.GetTimestamp() < at)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(250, Math.Max(1, (at - Stopwatch.GetTimestamp()) * 1000.0 / frequency))), cancellationToken);
            }

            // Victim and placement rest on a fresh status of both processes (each rewrites its file every 500 ms).
            RunSupport.Status? mainNow = null;
            RunSupport.Status? canaryNow = null;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                mainNow = Fresh(RunSupport.ReadStatus(mainStatus));
                canaryNow = canaryStatus is null ? null : Fresh(RunSupport.ReadStatus(canaryStatus));
                if (mainNow is not null && (canaryStatus is null || canaryNow is not null))
                {
                    break;
                }

                await Task.Delay(100, cancellationToken);
            }

            int n = cluster.Nodes.Count;
            int[] canaryOn = canaryNow?.Connected ?? new int[n];
            int canaryTotal = canaryOn.Sum();
            int[] senders = mainNow?.HotSenders ?? new int[n];
            List<int> running = [.. cluster.Nodes.Where(node => node.State == "running").Select(node => node.Index)];
            List<int> eligible = [.. running.Where(i => (canaryTotal == 0 || canaryOn[i] * 3 >= canaryTotal) && senders[i] > 0)];
            int victim = eligible.Count > 0
                ? eligible[random.Next(eligible.Count)]
                : running.OrderByDescending(i => canaryOn[i]).ThenByDescending(i => senders[i]).First();
            NodeInfo node = cluster.Nodes[victim];
            using Process? process = NodeHost.Find(node);
            if (process is null)
            {
                notes.Add($"kill {k}: {node.NodeId} was not running");
                break;
            }

            var record = new KillRecord
            {
                Number = k,
                Node = victim,
                NodeId = node.NodeId,
                CanariesOnNode = canaryOn[victim],
                CanariesConnected = canaryTotal,
                CanariesInRun = canaryStatus is not null,
                HotSendersOnNode = senders[victim],
                HotSendersConnected = senders.Sum(),
                GeneratorClientsOnNode = mainNow?.Connected[victim] ?? 0,
            };
            (Stamp killed, Stamp exited) = NodeHost.Kill(node, process);
            record.Kill = killed;
            record.Exited = exited;
            records.Add(record);
            cluster.Write();
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"kill {k}: {node.NodeId} at {killed.Utc:HH:mm:ss.fff} UTC ({record.GeneratorClientsOnNode} clients, {record.CanariesOnNode}/{canaryTotal} canaries, {record.HotSendersOnNode} hot senders on it)"));

            if (restartDelay > TimeSpan.Zero)
            {
                await Task.Delay(restartDelay, cancellationToken);
            }

            // Restart, ready, alive in cluster_nodes, mesh links up: a step that does not come is a failed kill (the
            // product did not recover), recorded, and the run goes on to its evaluation.
            Dictionary<string, long> marks = NodeHost.LogMarks(node);
            record.Restarted = Stamp.Now();
            long timeoutTicks = (long)(recoverTimeout.TotalSeconds * frequency);
            string? failure = null;
            try
            {
                using (Process restarted = NodeHost.Start(cluster, node, secret, mesh: true, "after-kill" + k.ToString(CultureInfo.InvariantCulture)))
                {
                    cluster.Write();
                    await NodeHost.WaitReadyAsync(node, restarted, TimeSpan.FromSeconds(120), cancellationToken);
                }

                record.Ready = Stamp.Now();
                string connection = SqlSide.ConnectionString(cluster.Database);
                bool alive = false;
                while (Stopwatch.GetTimestamp() - killed.Ticks <= timeoutTicks)
                {
                    if (await SqlSide.LastSeenAsync(connection, node.NodeId, cancellationToken) is { } seen && seen >= record.Restarted.Utc.AddMilliseconds(-50))
                    {
                        alive = true;
                        break;
                    }

                    await Task.Delay(100, cancellationToken);
                }

                if (!alive)
                {
                    failure = string.Create(CultureInfo.InvariantCulture, $"kill {k}: {node.NodeId} not alive in cluster_nodes within {recoverTimeout.TotalSeconds:F0} s of t_kill");
                }
                else
                {
                    record.Alive = Stamp.Now();
                    await NodeHost.WaitLinksAsync(node, cluster.Nodes, marks, recoverTimeout, cancellationToken);
                    record.LinksUp = Stamp.Now();
                }
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                // Not ready in time, exited at start, or mesh links not up (NodeHost's messages name the node).
                failure = $"kill {k}: {ex.Message}";
            }

            if (failure is not null)
            {
                failures.Add(failure);
                Console.WriteLine(failure);
                break;
            }

            // t_recovered: restarted, alive, linked, and the three criteria decided: every affected client reconnected
            // and reconciled (no client reconnecting or recovering), and the 10 s delivery window over; all within
            // --recover-timeout of t_kill (tested first: a late recovery is no recovery).
            long decided = killed.Ticks + (long)((DeliveryDeadline.TotalSeconds + 1) * frequency);
            while (true)
            {
                RunSupport.Status? m = RunSupport.ReadStatus(mainStatus);
                RunSupport.Status? c = canaryStatus is null ? null : RunSupport.ReadStatus(canaryStatus);
                long now = Stopwatch.GetTimestamp();
                if (main.Process.HasExited)
                {
                    notes.Add(string.Create(CultureInfo.InvariantCulture, $"kill {k}: the generator exited before t_recovered"));
                    break;
                }

                if (now - killed.Ticks > timeoutTicks)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"kill {k}: not recovered within {recoverTimeout.TotalSeconds:F0} s"));
                    break;
                }

                bool clientsDone = m is { Reconnecting: 0, Recovering: 0 } && m.Ticks > decided
                    && (canaryStatus is null || (c is { Reconnecting: 0, Recovering: 0 } && c.Ticks > decided));
                if (now >= decided && clientsDone)
                {
                    record.Recovered = Stamp.Now();
                    record.RecoveredInTime = true;
                    break;
                }

                await Task.Delay(100, cancellationToken);
            }

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"kill {k}: ready +{Seconds(record.Ready, killed):F1} s, links +{Seconds(record.LinksUp, killed):F1} s, t_recovered +{(record.RecoveredInTime ? Seconds(record.Recovered, killed) : double.NaN):F1} s"));
            if (!record.RecoveredInTime)
            {
                break;
            }

            basis = record.Recovered.Ticks;
        }
    }

    private static RunSupport.Status? Fresh(RunSupport.Status? status) =>
        status is not null && Stopwatch.GetTimestamp() - status.Ticks <= Stopwatch.Frequency ? status : null;

    private static double Seconds(Stamp at, Stamp from) => (at.Ticks - from.Ticks) / (double)Stopwatch.Frequency;

    private static int Evaluate(
        ClusterDescription cluster,
        string runId,
        int seed,
        RunSupport.Traffic traffic,
        int canaries,
        int requiredKills,
        List<KillRecord> records,
        List<string> notes,
        List<string> loopFailures,
        string folder,
        string reportPath,
        string sqlMask,
        int mainExit,
        int canaryExit,
        int auditExit,
        string auditPath)
    {
        string Files(string role, string kind) => Path.Combine(folder, $"{role}-{kind}");
        var invalid = new List<string>(notes);
        var failures = new List<string>(loopFailures);
        var files = new List<EventsFile>();
        if (File.Exists(Files("main", "events.json")))
        {
            files.Add(EventsFile.Read(Files("main", "events.json"), "generator"));
        }
        else
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"no generator events file (yanki-wsload exited with {mainExit})"));
        }

        if (canaries > 0)
        {
            if (File.Exists(Files("canary", "events.json")))
            {
                files.Add(EventsFile.Read(Files("canary", "events.json"), "canary"));
            }
            else
            {
                invalid.Add(string.Create(CultureInfo.InvariantCulture, $"no canary events file (exit {canaryExit})"));
            }
        }

        invalid.AddRange(RunSupport.GeneratorInvalidity(Files("main", "report.json")).Select(r => "generator: " + r));
        if (canaries > 0)
        {
            invalid.AddRange(RunSupport.GeneratorInvalidity(Files("canary", "report.json")).Select(r => "canaries: " + r));
        }

        // A kill the product did not recover from decides the run (failed); the kills it prevented do not make it invalid.
        if (records.Count < requiredKills && loopFailures.Count == 0)
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{records.Count} kills, the criterion needs at least {requiredKills}"));
        }

        foreach (KillRecord kill in records.Where(k => !k.PlacementMet))
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"kill {kill.Number}: {kill.CanariesOnNode}/{kill.CanariesConnected} canaries and {kill.HotSendersOnNode} hot senders on the node (needs a third and at least one)"));
        }

        JsonDocument? audit = File.Exists(auditPath) ? JsonDocument.Parse(File.ReadAllText(auditPath)) : null;
        if (audit is null)
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"no audit report (yanki-seed audit exited with {auditExit})"));
        }

        using (audit)
        {
            List<(long From, long To)> windows = [.. records.Select(k => (k.Kill.Ticks, k.WindowEnd(long.MaxValue)))];

            // Clients that dropped on their own, outside any kill of their node.
            int strayDrops = 0;
            foreach (EventsFile file in files)
            {
                foreach ((_, List<Connection> connections) in file.Clients)
                {
                    foreach (Connection c in connections.Where(c => c.CloseKind == EventsFile.Uncontrolled))
                    {
                        bool explained = records.Any(k => k.Node == c.Endpoint && c.Close >= k.Kill.Ticks && c.Close <= k.Kill.Ticks + (15 * Stopwatch.Frequency));
                        if (!explained)
                        {
                            strayDrops++;
                        }
                    }
                }
            }

            if (strayDrops > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{strayDrops} connections dropped without a kill of their node"));
            }

            Liveness liveness = Liveness.Outside(files, windows, (long)(traffic.Settle.TotalSeconds * Stopwatch.Frequency));
            if (liveness.CatchUp > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"outside the kill windows: {liveness.CatchUp} catch-up deliveries (must be 0)"));
            }

            if (liveness.Http > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"outside the kill windows: {liveness.Http} HTTP fill deliveries (must be 0)"));
            }

            if (liveness.GapFillShare > 0.0001)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"outside the kill windows: gap fill share {liveness.GapFillShare:P4} > 0.01 %"));
            }

            JsonElement? auditRoot = audit?.RootElement;
            long Number(string name) => auditRoot is { } r && r.TryGetProperty(name, out JsonElement v) ? v.GetInt64() : 0;
            long missing = Number("missing");
            long mismatches = Number("idMismatches");
            long phantoms = Number("phantoms");
            long late = Number("deadlineViolations");
            if (audit is not null && (missing > 0 || mismatches > 0 || phantoms > 0))
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"loss: {missing} missing, {mismatches} id mismatches, {phantoms} phantoms (must be 0)"));
            }

            long lateOutsideKills = late;
            var perKill = new List<(KillRecord Kill, KillClients Generator, KillClients Canary, JsonElement? Audit)>();
            foreach (KillRecord kill in records)
            {
                var generator = new KillClients();
                var canary = new KillClients();
                foreach (EventsFile file in files)
                {
                    (file.Role == "canary" ? canary : generator).Collect(file, kill);
                }

                JsonElement? killAudit = null;
                if (auditRoot is { } r && r.TryGetProperty("kills", out JsonElement list))
                {
                    killAudit = list.EnumerateArray().Select(static e => (JsonElement?)e)
                        .FirstOrDefault(e => e!.Value.GetProperty("killUtc").GetDateTime() == kill.Kill.Utc);
                }

                perKill.Add((kill, generator, canary, killAudit));
                foreach ((string who, KillClients clients) in new[] { ("generator", generator), ("canaries", canary) })
                {
                    int slow = clients.Reconnect.Above(ReconnectLimitMs);
                    if (slow + clients.MissingWelcome + clients.MissingReplay > 0)
                    {
                        failures.Add(string.Create(CultureInfo.InvariantCulture, $"kill {kill.Number} {who}: {slow} reconnects over 5 s, {clients.MissingWelcome} without Welcome, {clients.MissingReplay} without ReplayComplete (max {clients.Reconnect.Max:F0} ms)"));
                    }

                    int slowSync = clients.Sync.Above(SyncLimitMs);
                    if (slowSync + clients.MissingSync > 0)
                    {
                        failures.Add(string.Create(CultureInfo.InvariantCulture, $"kill {kill.Number} {who}: {slowSync} /sync over 15 s, {clients.MissingSync} without a successful /sync (max {clients.Sync.Max:F0} ms)"));
                    }
                }

                long killLate = killAudit is { } ka && ka.TryGetProperty("deadlineViolations", out JsonElement v) ? v.GetInt64() : 0;
                lateOutsideKills -= killLate;
                if (killLate > 0)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"kill {kill.Number}: {killLate} messages reached a recipient in scope later than t_kill + 10 s"));
                }

                if (!kill.RecoveredInTime)
                {
                    failures.Add($"kill {kill.Number}: no t_recovered");
                }
            }

            if (lateOutsideKills > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{lateOutsideKills} messages away from any kill reached a recipient later than 10 s after creation"));
            }

            string verdict = invalid.Count > 0 ? "invalid" : failures.Count > 0 ? "failed" : "passed";
            using (FileStream file = File.Create(reportPath))
            using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteString("tool", "yanki-cluster chaos");
                json.WriteString("format", "yanki-e2e-chaos/1");
                json.WriteString("criterion", "docs/m2-plan.md §1.3 item 4 (docs/load-tools.md \"§1.3 madde 4\")");
                json.WriteString("runId", runId);
                json.WriteNumber("seed", seed);
                json.WriteString("generatedUtc", DateTime.UtcNow);
                json.WriteString("verdict", verdict);
                RunSupport.WriteStrings(json, "invalidReasons", invalid);
                RunSupport.WriteStrings(json, "failures", failures);
                RunSupport.WriteConditions(json, cluster, string.Join(" / ", cluster.Nodes.Select(n => n.Affinity ?? "none")), sqlMask, cluster.Nodes.Count, mesh: true);
                traffic.Write(json);
                json.WriteNumber("canaries", canaries);
                json.WriteString("canaryKind", "yanki-wsload stand-in (first endpoint = ordinal mod nodes)");

                json.WriteStartArray("kills");
                foreach ((KillRecord kill, KillClients generator, KillClients canary, JsonElement? killAudit) in perKill)
                {
                    json.WriteStartObject();
                    json.WriteNumber("number", kill.Number);
                    json.WriteNumber("node", kill.Node);
                    json.WriteString("killUtc", kill.Kill.Utc);
                    json.WriteNumber("exitedMs", Math.Round((kill.Exited.Ticks - kill.Kill.Ticks) * 1000.0 / Stopwatch.Frequency, 1));
                    WriteOffset(json, "restartedSeconds", kill.Restarted, kill.Kill);
                    WriteOffset(json, "readySeconds", kill.Ready, kill.Kill);
                    WriteOffset(json, "aliveSeconds", kill.Alive, kill.Kill);
                    WriteOffset(json, "linksUpSeconds", kill.LinksUp, kill.Kill);
                    WriteOffset(json, "recoveredSeconds", kill.Recovered, kill.Kill);
                    json.WriteStartObject("placement");
                    json.WriteNumber("generatorClients", kill.GeneratorClientsOnNode);
                    json.WriteNumber("canaries", kill.CanariesOnNode);
                    json.WriteNumber("canariesConnected", kill.CanariesConnected);
                    json.WriteNumber("hotSenders", kill.HotSendersOnNode);
                    json.WriteNumber("hotSendersConnected", kill.HotSendersConnected);
                    json.WriteBoolean("met", kill.PlacementMet);
                    json.WriteEndObject();
                    generator.Write(json, "generator");
                    canary.Write(json, "canaries");
                    if (killAudit is { } ka)
                    {
                        json.WritePropertyName("delivery");
                        ka.WriteTo(json);
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();

                json.WriteStartObject("livenessOutsideKillWindows");
                json.WriteNumber("seconds", Math.Round(liveness.Seconds, 1));
                json.WriteNumber("firstArrivals", liveness.Total);
                json.WriteNumber("catchUp", liveness.CatchUp);
                json.WriteNumber("httpFill", liveness.Http);
                json.WriteNumber("gapFill", liveness.GapFill);
                json.WriteNumber("gapFillShare", liveness.GapFillShare);
                json.WriteEndObject();
                json.WriteNumber("strayDrops", strayDrops);

                if (auditRoot is { } root)
                {
                    json.WritePropertyName("loss");
                    root.WriteTo(json);
                }

                json.WriteStartObject("servers");
                foreach (NodeInfo node in cluster.Nodes)
                {
                    RunSupport.WriteDump(json, node.NodeId[(node.NodeId.LastIndexOf('-') + 1)..], RunSupport.ReadDump(node.DumpPath));
                }

                json.WriteEndObject();
                RunSupport.CopyFrom(json, Files("main", "report.json"), "generator");
                RunSupport.CopyFrom(json, Files("canary", "report.json"), "canaryGenerator");
                json.WriteEndObject();
            }

            Console.WriteLine($"Chaos run {runId}: {verdict.ToUpperInvariant()}{string.Concat(invalid.Concat(failures).Select(r => Environment.NewLine + "  - " + r))}");
            Console.WriteLine($"Report: {reportPath}");
            return verdict switch { "passed" => 0, "failed" => 1, _ => 3 };
        }
    }

    private static void WriteOffset(Utf8JsonWriter json, string name, Stamp at, Stamp from)
    {
        if (at.Ticks == 0)
        {
            json.WriteNull(name);
        }
        else
        {
            json.WriteNumber(name, Math.Round((at.Ticks - from.Ticks) / (double)Stopwatch.Frequency, 3));
        }
    }
}
