using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Yanki.Cluster;

/// <summary>
/// §1.3 item 4 as one command on a cluster that is up (docs/load-tools.md "§1.3 madde 4"): every node restarted with a
/// fresh dump; the item-3 traffic spread over the nodes, a canary process pinned evenly to them and, with the probe
/// bundle, real-client passengers; kills of a node chosen at random among those that hold a third of the canaries and
/// a hot-channel sender, at random moments (seeded); each kill restarted and waited for to <c>t_recovered</c>, then
/// every client brought back to its first endpoint (rehome) before the next one; a kill counts only on a balanced
/// cluster. Then every criterion evaluated per kill. Exit 0 passed, 1 a criterion failed, 3 invalid.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ChaosCommand
{
    private const double ReconnectLimitMs = 5_000;
    private const double SyncLimitMs = 15_000;
    private const double RateTolerance = 0.01;
    private static readonly TimeSpan DeliveryDeadline = TimeSpan.FromSeconds(10);

    public static async Task<int> RunAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        int canaries = arguments.Int("--canaries", 30);
        string? probe = arguments.String("--probe");
        int passengers = probe is null ? 0 : arguments.Int("--passengers", 20);
        double passengerRate = arguments.Double("--passenger-rate", 1);
        int users = arguments.Int("--users", Math.Min(cluster.Users.Count - canaries - passengers, 15_000));
        var traffic = RunSupport.Traffic.From(arguments, cluster, users, minSteady: TimeSpan.Zero);
        traffic = traffic with { MinSteady = traffic.Duration };
        int kills = arguments.Int("--kills", 3);
        int requiredKills = arguments.Int("--required-kills", 3);
        int seed = arguments.String("--seed") is null ? Random.Shared.Next(1, int.MaxValue) : arguments.Int("--seed", 1);
        TimeSpan minGap = arguments.Duration("--min-gap", TimeSpan.FromSeconds(10));
        TimeSpan restartDelay = arguments.Duration("--restart-delay", TimeSpan.Zero);
        TimeSpan recoverTimeout = arguments.Duration("--recover-timeout", TimeSpan.FromSeconds(120));
        TimeSpan rehomeSpread = arguments.Duration("--rehome-spread", TimeSpan.FromSeconds(60));
        double canaryChat = arguments.Double("--canary-chat-rate", 2);
        string? reportPath = arguments.String("--report");
        List<string> extra = arguments.PassThrough("--wsload:");
        List<string> probeExtra = arguments.PassThrough("--probe:");
        ClusterCommands.Unused(arguments);
        if (cluster.Nodes.Count < 2)
        {
            throw new UsageException("A chaos run needs a cluster of at least two nodes (the criterion: three).");
        }

        if (users + canaries + passengers > cluster.Users.Count)
        {
            throw new UsageException($"--users {users} + --canaries {canaries} + --passengers {passengers} is more than the {cluster.Users.Count} seeded users.");
        }

        if (probe is not null && !File.Exists(probe))
        {
            throw new UsageException($"--probe {probe}: no such file (build it: pnpm --filter @yanki/chat-probe build).");
        }

        if (passengers % 2 != 0)
        {
            throw new UsageException("--passengers must be even (they chat in pairs).");
        }

        byte[] secret = ClusterCommands.Secret();
        string runId = RunSupport.NewRunId("chaos");
        string folder = RunSupport.RunFolder(cluster, runId);
        reportPath ??= Path.Combine(folder, "chaos-report.json");
        var random = new Random(seed);
        Console.WriteLine($"Chaos run {runId}: {cluster.Nodes.Count} nodes, {users} users + {canaries} canaries + {passengers} passengers, {kills} kills, seed {seed.ToString(CultureInfo.InvariantCulture)}; files in {folder}");

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);
        await RunSupport.WaitPastSeedAsync(cluster, cancellationToken);
        DateTime runStartedLocal = DateTime.Now;
        await ClusterCommands.StartNodesAsync(cluster, cluster.Nodes, secret, mesh: true, runId, null, cancellationToken);
        string sqlMask = await RunSupport.ApplySqlAffinityAsync(cluster, cancellationToken);
        ulong? generatorMask = cluster.Affinity.Generator is { } g ? Native.ParseHex(g) : null;

        string Files(string role, string kind) => Path.Combine(folder, $"{role}-{kind}");
        string control = Path.Combine(folder, "control.json");
        List<string> mainArguments = traffic.Arguments(cluster.Nodes, 0, withFanout: true);
        mainArguments.AddRange(Outputs("main", runId + "m"));
        mainArguments.AddRange(["--allow-resync", .. extra]);
        // The canaries bind ports of their own (a port the generator left in TIME_WAIT would fail their connect).
        var canaryTraffic = traffic with { Users = canaries, ChatRate = canaryChat, Ramp = Math.Max(1, canaries), SourcePorts = traffic.SourcePorts == "system" ? "system" : "45000-46999" };
        List<string> canaryArguments = canaryTraffic.Arguments(cluster.Nodes, users, withFanout: false);
        canaryArguments.AddRange(Outputs("canary", runId + "c"));
        canaryArguments.Add("--allow-resync");

        List<string> Outputs(string role, string id) =>
        [
            "--report", Files(role, "report.json"), "--ledger", Files(role, "ledger.json"),
            "--events", Files(role, "events.json"), "--status", Files(role, "status.json"), "--run-id", id,
            "--control", control,
        ];

        var run = new ChaosRun
        {
            RunId = runId,
            Seed = seed,
            Traffic = traffic,
            Canaries = canaries,
            Kills = kills,
            RequiredKills = requiredKills,
            RehomeSpreadSeconds = rehomeSpread.TotalSeconds,
            SqlMask = sqlMask,
            NodeMasks = string.Join(" / ", cluster.Nodes.Select(n => n.Affinity ?? "none")),
            GeneratorMask = cluster.Affinity.Generator ?? "none",
            Passengers = new PassengerRun { Run = probe is not null, Clients = passengers },
        };
        string stopFile = Path.Combine(folder, "passengers-stop.json");
        using (ToolProcess main = ToolProcess.Start("yanki-wsload", mainArguments, Files("main", "wsload.log"), generatorMask))
        {
            // The canaries and passengers start once every generator client is welcomed and synced (its traffic began):
            // a message of theirs from before a generator client's first /sync would be history for that client.
            while (RunSupport.ReadStatus(Files("main", "status.json")) is not { Phase: not "ramp" } && !main.Process.HasExited)
            {
                await Task.Delay(250, cancellationToken);
            }

            using ToolProcess? canary = canaries > 0 ? ToolProcess.Start("yanki-wsload", canaryArguments, Files("canary", "wsload.log"), generatorMask, echo: false) : null;
            using ToolProcess? passenger = probe is null ? null : ToolProcess.Start(
                "node",
                [
                    probe, "--passengers", passengers.ToString(CultureInfo.InvariantCulture), "--cluster", cluster.Root,
                    "--user-offset", (users + canaries).ToString(CultureInfo.InvariantCulture), "--pair-rate", RunSupport.Num(passengerRate),
                    "--stop-file", stopFile, "--report", Files("passengers", "report.json"), .. probeExtra,
                ],
                Files("passengers", "probe.log"),
                generatorMask,
                echo: false);
            var loop = new KillLoop(cluster, secret, run, random, minGap, restartDelay, recoverTimeout, rehomeSpread, control, Files("main", "status.json"), canary is null ? null : Files("canary", "status.json"), main);
            await loop.RunAsync(cancellationToken);

            // The passengers stop at the end of the steady state plus settle (the generator's "closing"), with the kills.
            while (!main.Process.HasExited && RunSupport.ReadStatus(Files("main", "status.json")) is not { Phase: "closing" or "done" })
            {
                await Task.Delay(250, cancellationToken);
            }

            WriteStop(stopFile, run.KillRecords);
            run.MainExit = await main.WaitAsync(cancellationToken);
            if (canary is not null)
            {
                run.CanaryExit = await canary.WaitAsync(cancellationToken);
            }

            if (passenger is not null)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                try
                {
                    run.Passengers = run.Passengers with { Exit = await passenger.WaitAsync(limit.Token) };
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    run.Notes.Add("the passengers did not finish within 5 min of the stop");
                }
            }
        }

        await ClusterCommands.StopAllAsync(cluster, cancellationToken);

        // SQL's own side of a connection failure (Bulgu 4): the node's event 1091 names the client side, this file the
        // server side. Own LocalDB instance only; best effort, never part of the verdict.
        if (cluster.Database.LocalDbInstance is not null && cluster.Database.ConnectionVariable is null)
        {
            try
            {
                await SqlSide.WriteConnectivityAsync(SqlSide.ConnectionString(cluster.Database), runStartedLocal, Path.Combine(folder, ChaosRun.SqlConnectivityFile), cancellationToken);
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException)
            {
                run.Remarks.Add($"SQL connectivity not saved: {ex.GetType().Name}");
            }
        }

        // The run folder keeps what its verdict reads from the cluster: a later chaos-verdict must not take another
        // run's dumps or the current seed for this one (review finding R4).
        foreach (NodeInfo node in cluster.Nodes)
        {
            if (node.DumpPath is { } dump && File.Exists(dump))
            {
                File.Copy(dump, Path.Combine(folder, ChaosRun.DumpFile(node.Index)), overwrite: true);
            }
        }

        if (File.Exists(cluster.PathOf(ChaosRun.SeedReportFile)))
        {
            File.Copy(cluster.PathOf(ChaosRun.SeedReportFile), Path.Combine(folder, ChaosRun.SeedReportFile), overwrite: true);
        }

        // The loss and 10 s criteria against SQL, per kill.
        string auditPath = Path.Combine(folder, "audit.json");
        var auditArguments = new List<string> { "audit", "--ledger", Files("main", "ledger.json") };
        if (canaries > 0)
        {
            auditArguments.AddRange(["--ledger", Files("canary", "ledger.json")]);
        }

        auditArguments.AddRange(["--deadline-seconds", "10", "--report", auditPath]);
        foreach (KillRecord kill in run.KillRecords)
        {
            auditArguments.AddRange(["--kill", kill.Kill.Utc.ToString("O", CultureInfo.InvariantCulture)]);
        }

        foreach (RehomeRecord rehome in run.Rehomes)
        {
            auditArguments.AddRange(["--rehome", rehome.Start.Utc.ToString("O", CultureInfo.InvariantCulture)]);
        }

        run.AuditExit = await ToolProcess.RunAsync("yanki-seed", auditArguments, Path.Combine(folder, "audit.log"), null, RunSupport.ToolEnvironment(cluster), cancellationToken);
        run.Write(folder);
        return Evaluate(cluster, run, folder, reportPath);
    }

    /// <summary><c>chaos-verdict --run &lt;folder&gt;</c>: judges a chaos run again from the files in its folder.</summary>
    public static int Verdict(ClusterArguments arguments)
    {
        ClusterDescription cluster = ClusterCommands.Load(arguments);
        string folder = arguments.String("--run") is { } given ? Path.GetFullPath(given) : throw new UsageException("chaos-verdict needs --run <run folder>.");
        string reportPath = arguments.String("--report") ?? Path.Combine(folder, "chaos-report.json");
        ClusterCommands.Unused(arguments);
        return Evaluate(cluster, ChaosRun.Read(folder), folder, reportPath);
    }

    /// <summary>The passengers' stop file: the kills (node, UTC in ms) so that each passenger knows when it was on the victim.</summary>
    private static void WriteStop(string path, List<KillRecord> kills)
    {
        string temporary = path + ".tmp";
        using (FileStream file = File.Create(temporary))
        using (var json = new Utf8JsonWriter(file))
        {
            json.WriteStartObject();
            json.WriteString("format", "yanki-chaos-stop/1");
            json.WriteStartArray("kills");
            foreach (KillRecord kill in kills)
            {
                json.WriteStartObject();
                json.WriteNumber("number", kill.Number);
                json.WriteNumber("node", kill.Node);
                json.WriteNumber("utcMs", new DateTimeOffset(kill.Kill.Utc, TimeSpan.Zero).ToUnixTimeMilliseconds());
                json.WriteBoolean("counted", kill.Counted);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The kills, each followed by its recovery and its rehome, until enough counted kills or no time is left.</summary>
    private sealed class KillLoop(
        ClusterDescription cluster,
        byte[] secret,
        ChaosRun run,
        Random random,
        TimeSpan minGap,
        TimeSpan restartDelay,
        TimeSpan recoverTimeout,
        TimeSpan rehomeSpread,
        string control,
        string mainStatus,
        string? canaryStatus,
        ToolProcess main)
    {
        private readonly long _frequency = Stopwatch.Frequency;

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            // Wait for the steady state of the generator.
            RunSupport.Status? status;
            while (true)
            {
                status = RunSupport.ReadStatus(mainStatus);
                if (main.Process.HasExited)
                {
                    run.Notes.Add("the generator exited before its steady state");
                    return;
                }

                if (status is { Phase: "traffic", SteadyStart: > 0 } && Stopwatch.GetTimestamp() >= status.SteadyStart)
                {
                    break;
                }

                await Task.Delay(250, cancellationToken);
            }

            long steadyEnd = status.SteadyEnd;

            // A kill cycle: the gap, recovery (40 s), and the rehome spread with its reconcile tail (20 s).
            long cycleReserve = (long)((40 + rehomeSpread.TotalSeconds + 20) * _frequency);
            long basis = Stopwatch.GetTimestamp();
            int counted = 0;
            for (int k = 1; counted < run.Kills && k <= 3 * run.Kills; k++)
            {
                int left = run.Kills - counted;
                long earliest = basis + (long)(minGap.TotalSeconds * _frequency);
                long slack = Math.Max(0, steadyEnd - earliest - (left * cycleReserve));
                long at = earliest + (long)(random.NextDouble() * slack / left);
                if (at + cycleReserve > steadyEnd)
                {
                    run.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"kill {k}: less than {cycleReserve / _frequency} s of steady state left; not done"));
                    break;
                }

                while (Stopwatch.GetTimestamp() < at)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(250, Math.Max(1, (at - Stopwatch.GetTimestamp()) * 1000.0 / _frequency))), cancellationToken);
                }

                KillRecord? record = await KillAsync(k, cancellationToken);
                if (record is null)
                {
                    break;
                }

                if (record.Counted)
                {
                    counted++;
                }

                if (!await RecoverAsync(record, cancellationToken))
                {
                    break;
                }

                RehomeRecord rehome = await RehomeAsync(k, cancellationToken);
                if (!rehome.Finished)
                {
                    break;
                }

                basis = rehome.End.Ticks;
            }
        }

        private async Task<(RunSupport.Status? Main, RunSupport.Status? Canary)> FreshStatusAsync(long after, CancellationToken cancellationToken)
        {
            // Both processes rewrite their file every 500 ms: a status at most 1 s old (and newer than 'after').
            RunSupport.Status? mainNow = null;
            RunSupport.Status? canaryNow = null;
            for (int attempt = 0; attempt < 50; attempt++)
            {
                mainNow = Fresh(RunSupport.ReadStatus(mainStatus), after);
                canaryNow = canaryStatus is null ? null : Fresh(RunSupport.ReadStatus(canaryStatus), after);
                if (mainNow is not null && (canaryStatus is null || canaryNow is not null))
                {
                    break;
                }

                await Task.Delay(100, cancellationToken);
            }

            return (mainNow, canaryNow);
        }

        private async Task<KillRecord?> KillAsync(int k, CancellationToken cancellationToken)
        {
            (RunSupport.Status? mainNow, RunSupport.Status? canaryNow) = await FreshStatusAsync(0, cancellationToken);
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
                run.Notes.Add($"kill {k}: {node.NodeId} was not running");
                return null;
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
                GeneratorByEndpoint = mainNow?.Connected ?? new int[n],
                GeneratorUsers = mainNow?.Users ?? 0,
                RunningNodes = [.. running],
                CanariesByEndpoint = canaryOn,
            };
            (Stamp killed, Stamp exited) = NodeHost.Kill(node, process);
            record.Kill = killed;
            record.Exited = exited;
            run.KillRecords.Add(record);
            cluster.Write();
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"kill {k}: {node.NodeId} at {killed.Utc:HH:mm:ss.fff} UTC ({record.GeneratorClientsOnNode} clients, {record.CanariesOnNode}/{canaryTotal} canaries, {record.HotSendersOnNode} hot senders on it; spread {string.Join("/", record.GeneratorByEndpoint)}{(record.Counted ? string.Empty : ", NOT COUNTED: unbalanced")})"));
            return record;
        }

        /// <summary>Restart, ready, alive, linked, and t_recovered; false when a step did not come (a failed kill).</summary>
        private async Task<bool> RecoverAsync(KillRecord record, CancellationToken cancellationToken)
        {
            int k = record.Number;
            NodeInfo node = cluster.Nodes[record.Node];
            Stamp killed = record.Kill;
            if (restartDelay > TimeSpan.Zero)
            {
                await Task.Delay(restartDelay, cancellationToken);
            }

            // Restart, ready, alive in cluster_nodes, mesh links up: a step that does not come is a failed kill (the
            // product did not recover), recorded, and the run goes on to its evaluation.
            Dictionary<string, long> marks = NodeHost.LogMarks(node);
            record.Restarted = Stamp.Now();
            long timeoutTicks = (long)(recoverTimeout.TotalSeconds * _frequency);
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
                run.LoopFailures.Add(failure);
                Console.WriteLine(failure);
                return false;
            }

            // t_recovered: restarted, alive, linked, and the three criteria decided: every affected client reconnected
            // and reconciled (no client reconnecting or recovering), and the 10 s delivery window over; all within
            // --recover-timeout of t_kill (tested first: a late recovery is no recovery).
            long decided = killed.Ticks + (long)((DeliveryDeadline.TotalSeconds + 1) * _frequency);
            while (true)
            {
                RunSupport.Status? m = RunSupport.ReadStatus(mainStatus);
                RunSupport.Status? c = canaryStatus is null ? null : RunSupport.ReadStatus(canaryStatus);
                long now = Stopwatch.GetTimestamp();
                if (main.Process.HasExited)
                {
                    run.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"kill {k}: the generator exited before t_recovered"));
                    break;
                }

                if (now - killed.Ticks > timeoutTicks)
                {
                    run.LoopFailures.Add(string.Create(CultureInfo.InvariantCulture, $"kill {k}: not recovered within {recoverTimeout.TotalSeconds:F0} s"));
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
            return record.RecoveredInTime;
        }

        /// <summary>
        /// Rehome k: both client processes bring every client away from its first endpoint back, spread over
        /// --rehome-spread; done when both report the request applied and no client rehoming, reconnecting or recovering.
        /// </summary>
        private async Task<RehomeRecord> RehomeAsync(int k, CancellationToken cancellationToken)
        {
            var rehome = new RehomeRecord { Number = k, Start = Stamp.Now() };
            run.Rehomes.Add(rehome);
            (RunSupport.Status? before, RunSupport.Status? canaryBefore) = await FreshStatusAsync(0, cancellationToken);
            rehome.GeneratorBefore = before?.Connected ?? [];
            rehome.CanariesBefore = canaryBefore?.Connected ?? [];
            WriteControl(control, k, rehomeSpread);
            long timeout = rehome.Start.Ticks + (long)((rehomeSpread + recoverTimeout).TotalSeconds * _frequency);
            while (true)
            {
                if (main.Process.HasExited)
                {
                    run.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"rehome {k}: the generator exited before it ended"));
                    return rehome;
                }

                RunSupport.Status? m = RunSupport.ReadStatus(mainStatus);
                RunSupport.Status? c = canaryStatus is null ? null : RunSupport.ReadStatus(canaryStatus);
                static bool Done(RunSupport.Status? s, int k, long after) =>
                    s is { Rehoming: 0, Reconnecting: 0, Recovering: 0 } && s.RehomeSeq >= k && s.Ticks > after;
                if (Done(m, k, rehome.Start.Ticks) && (canaryStatus is null || Done(c, k, rehome.Start.Ticks)))
                {
                    rehome.End = Stamp.Now();
                    rehome.Finished = true;
                    rehome.GeneratorAfter = m!.Connected;
                    rehome.CanariesAfter = c?.Connected ?? [];
                    break;
                }

                if (Stopwatch.GetTimestamp() > timeout)
                {
                    // Who is stuck decides (lead decision R2): a client the generator never closed is the tool's
                    // (invalid); a client that closed and is still reconnecting or recovering is the product's (failed).
                    double after = (rehomeSpread + recoverTimeout).TotalSeconds;
                    int unclosed = (m?.RehomeUnclosed ?? 0) + (c?.RehomeUnclosed ?? 0);
                    int moving = (m is null ? 0 : m.Reconnecting + m.Recovering) + (c is null ? 0 : c.Reconnecting + c.Recovering);
                    rehome.UnclosedAtTimeout = unclosed;
                    rehome.MovingAtTimeout = moving;
                    if (unclosed > 0 || m is null || (canaryStatus is not null && c is null))
                    {
                        run.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"rehome {k}: {unclosed} clients the generator never closed {after:F0} s after it began (a tool fault){(m is null || (canaryStatus is not null && c is null) ? "; a status file was missing" : string.Empty)}"));
                    }

                    if (moving > 0)
                    {
                        run.LoopFailures.Add(string.Create(CultureInfo.InvariantCulture, $"rehome {k}: {moving} clients closed and still reconnecting or recovering {after:F0} s after it began"));
                    }
                    else if (unclosed == 0 && m is not null)
                    {
                        run.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"rehome {k}: not reported done {after:F0} s after it began, with no client stuck (request applied: generator {m.RehomeSeq}, canaries {c?.RehomeSeq.ToString(CultureInfo.InvariantCulture) ?? "-"})"));
                    }

                    return rehome;
                }

                await Task.Delay(100, cancellationToken);
            }

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"rehome {k}: {Seconds(rehome.End, rehome.Start):F1} s, spread {string.Join("/", rehome.GeneratorBefore)} -> {string.Join("/", rehome.GeneratorAfter)}"));
            return rehome;
        }

        private RunSupport.Status? Fresh(RunSupport.Status? status, long after) =>
            status is not null && Stopwatch.GetTimestamp() - status.Ticks <= _frequency && status.Ticks > after ? status : null;
    }

    private static void WriteControl(string path, int rehome, TimeSpan spread)
    {
        string temporary = path + ".tmp";
        using (FileStream file = File.Create(temporary))
        using (var json = new Utf8JsonWriter(file))
        {
            json.WriteStartObject();
            json.WriteString("format", "yanki-wsload-control/1");
            json.WriteNumber("rehome", rehome);
            json.WriteNumber("spreadMs", Math.Round(spread.TotalMilliseconds));
            json.WriteEndObject();
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static double Seconds(Stamp at, Stamp from) => (at.Ticks - from.Ticks) / (double)Stopwatch.Frequency;

    private static int Evaluate(ClusterDescription cluster, ChaosRun run, string folder, string reportPath)
    {
        string Files(string role, string kind) => Path.Combine(folder, $"{role}-{kind}");
        RunSupport.Traffic traffic = run.Traffic;
        List<KillRecord> records = run.KillRecords;
        var invalid = new List<string>(run.Notes);
        var failures = new List<string>(run.LoopFailures);
        var files = new List<EventsFile>();
        var processes = new List<(string Role, string Report)> { ("generator", Files("main", "report.json")) };
        if (File.Exists(Files("main", "events.json")))
        {
            files.Add(EventsFile.Read(Files("main", "events.json"), "generator"));
        }
        else
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"no generator events file (yanki-wsload exited with {run.MainExit})"));
        }

        if (run.Canaries > 0)
        {
            processes.Add(("canaries", Files("canary", "report.json")));
            if (File.Exists(Files("canary", "events.json")))
            {
                files.Add(EventsFile.Read(Files("canary", "events.json"), "canary"));
            }
            else
            {
                invalid.Add(string.Create(CultureInfo.InvariantCulture, $"no canary events file (exit {run.CanaryExit})"));
            }
        }

        // Port exhaustion invalidates; saturation (lag p99, CPU) is reported, not judged: in chaos the generator's stop
        // is judged instead (lead decision 2 of 2026-11-30, below).
        var saturation = new List<string>();
        foreach ((string role, string report) in processes)
        {
            foreach (string reason in RunSupport.GeneratorInvalidity(report))
            {
                (reason.StartsWith("generator saturated", StringComparison.Ordinal) ? saturation : invalid).Add(role + ": " + reason);
            }
        }

        foreach (EventsFile file in files.Where(static f => f.RehomeFaults > 0))
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{file.Role}: {file.RehomeFaults} rehome tasks ended in an exception (a tool fault)"));
        }

        // A kill the product did not recover from decides the run (failed); the kills it prevented do not make it invalid.
        int counted = records.Count(k => k.Counted);
        if (counted < run.RequiredKills && run.LoopFailures.Count == 0)
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{counted} counted kills ({records.Count} in all), the criterion needs at least {run.RequiredKills}"));
        }

        foreach (KillRecord kill in records.Where(k => k.Counted && !k.PlacementMet))
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"kill {kill.Number}: {kill.CanariesOnNode}/{kill.CanariesConnected} canaries and {kill.HotSendersOnNode} hot senders on the node (needs a third and at least one)"));
        }

        // The generator's own checks (lead decision 2), from both client processes' reports.
        var generatorChecks = new List<(string Role, GeneratorReport Report)>();
        var stops = new List<GeneratorStops>();
        long uncoveredExplained = 0;
        foreach ((string role, string report) in processes)
        {
            if (GeneratorReport.Read(report) is not { } r)
            {
                continue;
            }

            generatorChecks.Add((role, r));
            if (files.FirstOrDefault(f => f.Role == (role == "canaries" ? "canary" : role)) is { } events)
            {
                stops.Add(new GeneratorStops(events, r.LagMaxMs));
            }

            // RATE_LIMITED and HTTP 429 are judged below, after the events files placed them (RateLimitRule).
            if (r.FillTruncated > 0)
            {
                invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {r.FillTruncated} truncated HTTP fills"));
            }

            // The rate rule binds the generator process only; the canaries' achieved rate is reported (lead decision).
            foreach ((string stream, double target, double reached) in r.Rates)
            {
                if (role == "generator" && Math.Abs(reached - target) > RateTolerance * target)
                {
                    invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{role} {stream}: acked + skipped-disconnected {reached:F2}/s is not within 1 % of {target:F2}/s"));
                }
            }

            if (r.UnknownPath > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {r.UnknownPath} deliveries on an unknown path"));
            }

            // Lead decision 2 of the third block of 2026-11-30, by cause (ClientStartRule): the server's error answer or
            // no answer within the client's limit fails the run; a cause on the client's side, or one the tool cannot
            // attribute, makes it invalid. Each such client is outside the loss audit, whose coverage is reported below.
            ClientStartJudgement start = ClientStartRule.Judge(role, r.Start);
            failures.AddRange(start.Failures);
            invalid.AddRange(start.Invalid);
            uncoveredExplained += start.LeftOutOfAudit;
        }

        JsonDocument? audit = File.Exists(Path.Combine(folder, "audit.json")) ? JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "audit.json"))) : null;
        if (audit is null)
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"no audit report (yanki-seed audit exited with {run.AuditExit})"));
        }

        // Lead decision 2 of 2026-11-30, (c): a bound exceeded inside an interval fails the run, unless the process that
        // measured it lagged in that interval at least as much as the bound was exceeded by (invalid: it cannot be told
        // from a generator stop). A count without a size (missing Welcome, ReplayComplete or /sync) is a failure.
        var exceedances = new List<Exceedance>();
        void Judge(string interval, string who, string bound, int over, double overshootMs, bool missing, long from, long to, string text)
        {
            string role = who == "canaries" ? "canary" : who;
            if (over > 0 && stops.FirstOrDefault(g => g.Role == role) is { } g)
            {
                var e = new Exceedance(interval, who, bound, overshootMs, g.LargestIn(from, to), !g.PerBucket, missing);
                exceedances.Add(e);
                if (e.Invalid)
                {
                    invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{text}: the {who} process lagged up to {e.LargestLagMs:F0} ms in the interval{(e.LagFromSteadyMaximum ? " (steady maximum; the events file has no per-bucket largest lag)" : string.Empty)}, not less than the {e.OvershootMs:F0} ms the bound was exceeded by"));
                    return;
                }
            }

            failures.Add(text);
        }

        using (audit)
        {
            // The kill and rehome intervals, each with its affected clients per process.
            var perKill = new List<(KillRecord Kill, KillClients Generator, KillClients Canary, JsonElement? Audit)>();
            var intervals = new List<Interval>();
            JsonElement? auditRoot = audit?.RootElement;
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
                intervals.Add(new Interval("kill", kill.Number, kill.Kill.Ticks, kill.WindowEnd(long.MaxValue), kill.Node, Affected(generator.Ordinals, canary.Ordinals)));
            }

            var perRehome = new List<(RehomeRecord Rehome, RehomeClients Generator, RehomeClients Canary, JsonElement? Audit)>();
            foreach (RehomeRecord rehome in run.Rehomes)
            {
                var generator = new RehomeClients();
                var canary = new RehomeClients();
                foreach (EventsFile file in files)
                {
                    (file.Role == "canary" ? canary : generator).Collect(file, rehome.Start.Ticks, rehome.WindowEnd(long.MaxValue));
                }

                JsonElement? rehomeAudit = null;
                if (auditRoot is { } r && r.TryGetProperty("rehomes", out JsonElement list))
                {
                    rehomeAudit = list.EnumerateArray().Select(static e => (JsonElement?)e)
                        .FirstOrDefault(e => e!.Value.GetProperty("startUtc").GetDateTime() == rehome.Start.Utc);
                }

                perRehome.Add((rehome, generator, canary, rehomeAudit));
                intervals.Add(new Interval("rehome", rehome.Number, rehome.Start.Ticks, rehome.WindowEnd(long.MaxValue), -1, Affected(generator.Ordinals, canary.Ordinals)));
                if (generator.NotBack + canary.NotBack > 0)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"rehome {rehome.Number}: {generator.NotBack + canary.NotBack} clients closed and did not come back"));
                }

                // A rehomed client is a reconnecting client (lead decision R6): 5 s and 15 s from its own close.
                string name = "rehome " + rehome.Number.ToString(CultureInfo.InvariantCulture);
                foreach ((string who, RehomeClients clients) in new[] { ("generator", generator), ("canaries", canary) })
                {
                    int slow = clients.Reconnect.Above(ReconnectLimitMs);
                    if (slow + clients.MissingReplay > 0)
                    {
                        Judge(name, who, "reconnect 5 s", slow, clients.Reconnect.Max - ReconnectLimitMs, clients.MissingReplay > 0, rehome.Start.Ticks, rehome.WindowEnd(long.MaxValue),
                            string.Create(CultureInfo.InvariantCulture, $"{name} {who}: {slow} reconnects over 5 s, {clients.MissingReplay} without ReplayComplete (max {clients.Reconnect.Max:F0} ms)"));
                    }

                    int slowSync = clients.Sync.Above(SyncLimitMs);
                    if (slowSync + clients.MissingSync > 0)
                    {
                        Judge(name, who, "/sync 15 s", slowSync, clients.Sync.Max - SyncLimitMs, clients.MissingSync > 0, rehome.Start.Ticks, rehome.WindowEnd(long.MaxValue),
                            string.Create(CultureInfo.InvariantCulture, $"{name} {who}: {slowSync} /sync over 15 s, {clients.MissingSync} without a successful /sync (max {clients.Sync.Max:F0} ms)"));
                    }
                }
            }

            // Lead decision 2 of 2026-11-30, (b): the generator stopped outside every kill and rehome interval (a steady
            // second whose largest scheduler lag is 1 s or more) makes the run invalid; each client process on its own.
            List<(long From, long To)> spans = [.. intervals.Select(static i => (i.From, i.To))];
            var stopsOutside = new List<(string Role, int Second, double LargestMs)>();
            foreach (GeneratorStops g in stops)
            {
                foreach ((int second, double largest) in g.StopsOutside(spans))
                {
                    stopsOutside.Add((g.Role, second, largest));
                    invalid.Add(second < 0
                        ? string.Create(CultureInfo.InvariantCulture, $"{g.Role}: steady maximum scheduler lag {largest:F0} ms is 1 s or more and the events file has no per-bucket largest lag: a stop outside the intervals cannot be ruled out")
                        : string.Create(CultureInfo.InvariantCulture, $"{g.Role} stopped outside the kill and rehome intervals: steady second {second} has a largest scheduler lag of {largest:F0} ms (1 s or more)"));
                }
            }

            long settle = (long)(traffic.Settle.TotalSeconds * Stopwatch.Frequency);
            IntervalChecks checks = IntervalChecks.Evaluate(files, intervals, settle);
            if (checks.ErrorsOutside + checks.TimeoutsOutside > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"outside the kill intervals and the moved clients of the rehome intervals: {checks.ErrorsOutside} send errors, {checks.TimeoutsOutside} send timeouts (must be 0)"));
            }

            if (checks.SyncFailuresRehomed > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{checks.SyncFailuresRehomed} recovery /sync failures of rehomed clients (nothing was killed)"));
            }

            if (checks.SyncFailuresOutside > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{checks.SyncFailuresOutside} recovery /sync failures of clients outside the affected sets"));
            }

            // P14 (c): a ResyncRequired outside the kill and rehome intervals fails a valid run; one the events file does
            // not place in time (a file written before P14 (b)) cannot be shown to be inside and fails it too.
            if (checks.ResyncOutside > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"outside the kill intervals and the moved clients of the rehome intervals: {checks.ResyncOutside} ResyncRequired (must be 0)"));
            }

            foreach ((string role, GeneratorReport r) in generatorChecks)
            {
                long unplaced = r.Resyncs - checks.ResyncPlaced.GetValueOrDefault(role == "canaries" ? "canary" : role);
                if (unplaced > 0)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {unplaced} ResyncRequired the events file does not place in time (not shown to be inside an interval)"));
                }
            }

            if (checks.WireDuplicatesOutside > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"outside the kill and rehome intervals: {checks.WireDuplicatesOutside} wire duplicates (must be 0)"));
            }

            // Clients that dropped on their own, outside any kill of their node.
            int strayDrops = 0;
            foreach (EventsFile file in files)
            {
                foreach (EventsClient client in file.Clients)
                {
                    foreach (Connection c in client.Connections.Where(c => c.CloseKind == file.Uncontrolled))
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

            Liveness liveness = Liveness.Outside(
                files,
                [.. intervals.Where(static i => i.Kind == "kill").Select(static i => (i.From, i.To))],
                [.. intervals.Where(static i => i.Kind == "rehome").Select(static i => (i.From, i.To))],
                settle);
            const string LivenessScope = "outside the kill intervals (in rehome intervals: clients not moved)";
            if (liveness.CatchUp > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{LivenessScope}: {liveness.CatchUp} catch-up deliveries, {liveness.RehomeCatchUp} of them in rehome intervals (must be 0)"));
            }

            if (liveness.Http > 0)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{LivenessScope}: {liveness.Http} HTTP fill deliveries, {liveness.RehomeHttp} of them in rehome intervals (must be 0)"));
            }

            if (liveness.GapFillShare > 0.0001)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{LivenessScope}: gap fill share {liveness.GapFillShare:P4} > 0.01 %"));
            }

            long Number(string name) => auditRoot is { } r && r.TryGetProperty(name, out JsonElement v) ? v.GetInt64() : 0;
            long missing = Number("missing");
            long mismatches = Number("idMismatches");
            long phantoms = Number("phantoms");
            long late = Number("deadlineViolations");
            if (audit is not null && (missing > 0 || mismatches > 0 || phantoms > 0))
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"loss: {missing} missing, {mismatches} id mismatches, {phantoms} phantoms (must be 0)"));
            }

            // Lead decision 2 of the third block: the loss and 10 s lines are closed only by a run whose audit covered every
            // client. The audit covers a client that was welcomed and read its first /sync.
            long covered = Number("clients");
            long ledgerClients = covered + Number("clientsNeverWelcomed");
            (bool coverageComplete, string? coverageInvalid) = ClientStartRule.Coverage(audit is not null, covered, ledgerClients, uncoveredExplained);
            if (coverageInvalid is not null)
            {
                invalid.Add(coverageInvalid);
            }

            long lateOutsideKills = late;
            foreach ((KillRecord kill, KillClients generator, KillClients canary, JsonElement? killAudit) in perKill)
            {
                string name = "kill " + kill.Number.ToString(CultureInfo.InvariantCulture);
                foreach ((string who, KillClients clients) in new[] { ("generator", generator), ("canaries", canary) })
                {
                    int slow = clients.Reconnect.Above(ReconnectLimitMs);
                    if (slow + clients.MissingWelcome + clients.MissingReplay > 0)
                    {
                        Judge(name, who, "reconnect 5 s", slow, clients.Reconnect.Max - ReconnectLimitMs, clients.MissingWelcome + clients.MissingReplay > 0, kill.Kill.Ticks, kill.WindowEnd(long.MaxValue),
                            string.Create(CultureInfo.InvariantCulture, $"{name} {who}: {slow} reconnects over 5 s, {clients.MissingWelcome} without Welcome, {clients.MissingReplay} without ReplayComplete (max {clients.Reconnect.Max:F0} ms)"));
                    }

                    int slowSync = clients.Sync.Above(SyncLimitMs);
                    if (slowSync + clients.MissingSync > 0)
                    {
                        Judge(name, who, "/sync 15 s", slowSync, clients.Sync.Max - SyncLimitMs, clients.MissingSync > 0, kill.Kill.Ticks, kill.WindowEnd(long.MaxValue),
                            string.Create(CultureInfo.InvariantCulture, $"{name} {who}: {slowSync} /sync over 15 s, {clients.MissingSync} without a successful /sync (max {clients.Sync.Max:F0} ms)"));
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

            // The passengers (lead decision 5).
            PassengerReport? passengerReport = run.Passengers.Run ? PassengerReport.Read(Files("passengers", "report.json")) : null;
            if (run.Passengers.Run)
            {
                if (passengerReport is null)
                {
                    invalid.Add(string.Create(CultureInfo.InvariantCulture, $"passengers: no report (chat-probe exited with {run.Passengers.Exit})"));
                }
                else
                {
                    if (passengerReport.Verdict == "failed")
                    {
                        failures.Add("passengers: " + string.Join("; ", passengerReport.Reasons.Take(5)) + (passengerReport.Reasons.Count > 5 ? " …" : string.Empty));
                    }
                    else if (passengerReport.Verdict != "passed")
                    {
                        invalid.Add($"passengers: {passengerReport.Verdict}: " + string.Join("; ", passengerReport.Reasons.Take(3)));
                    }

                    if (records.Any(k => k.Counted) && !records.Where(k => k.Counted).Any(k => passengerReport.OnVictim.GetValueOrDefault(k.Number) > 0))
                    {
                        invalid.Add("passengers: no passenger on the victim at any counted kill");
                    }
                }
            }

            // Lead decision 4 of the fourth block of 2026-11-30: RATE_LIMITED outside the intervals, an HTTP 429 and any
            // answer the tool cannot place in time fail the run; inside the intervals they are counted, not judged.
            failures.AddRange(RateLimitRule.Judge(
                checks.RateLimitedOutside,
                [.. generatorChecks.Select(g => new RateLimitProcess(g.Role, g.Report.WsRateLimited, checks.RateLimitedPlaced.GetValueOrDefault(g.Role == "canaries" ? "canary" : g.Role), g.Report.HttpRateLimited))],
                passengerReport?.RateLimited ?? 0));

            string verdict = invalid.Count > 0 ? "invalid" : failures.Count > 0 ? "failed" : "passed";
            using (FileStream file = File.Create(reportPath))
            using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteString("tool", "yanki-cluster chaos");
                json.WriteString("format", "yanki-e2e-chaos/2");
                json.WriteString("criterion", "docs/m2-plan.md §1.3 item 4 (docs/load-tools.md \"§1.3 madde 4\")");
                json.WriteString("runId", run.RunId);
                json.WriteNumber("seed", run.Seed);
                json.WriteString("generatedUtc", DateTime.UtcNow);
                json.WriteString("verdict", verdict);
                RunSupport.WriteStrings(json, "invalidReasons", invalid);
                RunSupport.WriteStrings(json, "failures", failures);
                RunSupport.WriteStrings(json, "remarks", run.Remarks);
                string seedCopy = Path.Combine(folder, ChaosRun.SeedReportFile);
                RunSupport.WriteConditions(json, cluster, run.NodeMasks, run.SqlMask, cluster.Nodes.Count, mesh: true, run.GeneratorMask, seedCopy);
                if (!File.Exists(seedCopy))
                {
                    json.WriteString("conditionsNote", "the run folder holds no seed report: conditions.seed is null");
                }

                traffic.Write(json);
                json.WriteNumber("canaries", run.Canaries);
                json.WriteString("canaryKind", "yanki-wsload (first endpoint = ordinal mod nodes)");
                json.WriteNumber("rehomeSpreadSeconds", run.RehomeSpreadSeconds);
                json.WriteNumber("killsCounted", counted);
                json.WriteNumber("killsRequired", run.RequiredKills);

                json.WriteStartArray("kills");
                foreach ((KillRecord kill, KillClients generator, KillClients canary, JsonElement? killAudit) in perKill)
                {
                    json.WriteStartObject();
                    json.WriteNumber("number", kill.Number);
                    json.WriteNumber("node", kill.Node);
                    json.WriteBoolean("counted", kill.Counted);
                    json.WriteString("killUtc", kill.Kill.Utc);
                    json.WriteNumber("exitedMs", Math.Round((kill.Exited.Ticks - kill.Kill.Ticks) * 1000.0 / Stopwatch.Frequency, 1));
                    WriteOffset(json, "restartedSeconds", kill.Restarted, kill.Kill);
                    WriteOffset(json, "readySeconds", kill.Ready, kill.Kill);
                    WriteOffset(json, "aliveSeconds", kill.Alive, kill.Kill);
                    WriteOffset(json, "linksUpSeconds", kill.LinksUp, kill.Kill);
                    WriteOffset(json, "recoveredSeconds", kill.Recovered, kill.Kill);
                    json.WriteStartObject("spread");
                    WriteInts(json, "generatorByNode", kill.GeneratorByEndpoint);
                    json.WriteNumber("generatorPerNodeExpected", Math.Round(KillBalance.Expected(kill.GeneratorByEndpoint, kill.GeneratorUsers), 1));
                    json.WriteNumber("low", KillBalance.Low);
                    json.WriteNumber("high", KillBalance.High);
                    WriteInts(json, "runningNodes", kill.RunningNodes);
                    WriteInts(json, "canariesByNode", kill.CanariesByEndpoint);
                    json.WriteBoolean("balanced", kill.Counted);
                    json.WriteEndObject();
                    json.WriteStartObject("placement");
                    json.WriteNumber("generatorClients", kill.GeneratorClientsOnNode);
                    json.WriteNumber("canaries", kill.CanariesOnNode);
                    json.WriteNumber("canariesConnected", kill.CanariesConnected);
                    json.WriteNumber("hotSenders", kill.HotSendersOnNode);
                    json.WriteNumber("hotSendersConnected", kill.HotSendersConnected);
                    if (passengerReport is not null)
                    {
                        json.WriteNumber("passengers", passengerReport.OnVictim.GetValueOrDefault(kill.Number));
                    }

                    json.WriteBoolean("met", kill.PlacementMet);
                    json.WriteEndObject();
                    generator.Write(json, "generator");
                    canary.Write(json, "canaries");
                    WriteInside(json, checks, "kill " + kill.Number.ToString(CultureInfo.InvariantCulture));
                    if (killAudit is { } ka)
                    {
                        json.WritePropertyName("delivery");
                        ka.WriteTo(json);
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();

                json.WriteStartArray("rehomes");
                foreach ((RehomeRecord rehome, RehomeClients generator, RehomeClients canary, JsonElement? rehomeAudit) in perRehome)
                {
                    KillRecord? after = records.FirstOrDefault(k => k.Number == rehome.Number);
                    json.WriteStartObject();
                    json.WriteNumber("afterKill", rehome.Number);
                    json.WriteBoolean("finished", rehome.Finished);
                    if (after is not null)
                    {
                        WriteOffset(json, "startSecondsAfterKill", rehome.Start, after.Kill);
                    }

                    WriteOffset(json, "durationSeconds", rehome.End, rehome.Start);
                    if (!rehome.Finished)
                    {
                        json.WriteNumber("unclosedAtTimeout", rehome.UnclosedAtTimeout);
                        json.WriteNumber("movingAtTimeout", rehome.MovingAtTimeout);
                    }

                    json.WriteStartObject("spread");
                    WriteInts(json, "generatorBefore", rehome.GeneratorBefore);
                    WriteInts(json, "generatorAfter", rehome.GeneratorAfter);
                    WriteInts(json, "canariesBefore", rehome.CanariesBefore);
                    WriteInts(json, "canariesAfter", rehome.CanariesAfter);
                    json.WriteEndObject();
                    generator.Write(json, "generator");
                    canary.Write(json, "canaries");
                    WriteInside(json, checks, "rehome " + rehome.Number.ToString(CultureInfo.InvariantCulture));
                    if (rehomeAudit is { } ra && ra.TryGetProperty("lastExemptFirstArrivalSeconds", out JsonElement last))
                    {
                        json.WritePropertyName("lastExemptFirstArrivalSeconds");
                        last.WriteTo(json);
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();

                json.WriteStartObject("outsideIntervals");
                json.WriteNumber("sendErrors", checks.ErrorsOutside);
                json.WriteNumber("sendTimeouts", checks.TimeoutsOutside);
                json.WriteNumber("rateLimitedSends", checks.RateLimitedOutside);
                json.WriteNumber("recoverySyncFailures", checks.SyncFailuresOutside);
                json.WriteNumber("recoverySyncFailuresOfRehomedClients", checks.SyncFailuresRehomed);
                json.WriteNumber("wireDuplicates", checks.WireDuplicatesOutside);
                WriteRepeats(json, checks.ReplayBoundRepeatsOutside);
                json.WriteNumber("resyncRequired", checks.ResyncOutside);
                json.WriteStartArray("resyncRequiredOutside");
                foreach ((string role, long ordinal, long at, int conversations) in checks.ResyncOutsideList)
                {
                    json.WriteStartObject();
                    json.WriteString("role", role);
                    json.WriteNumber("ordinal", ordinal);
                    json.WriteNumber("ticks", at);
                    json.WriteNumber("conversations", conversations);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
                json.WriteStartObject("resyncRequiredInside");
                foreach ((string name, long count) in checks.ResyncInside)
                {
                    json.WriteNumber(name, count);
                }

                json.WriteEndObject();
                json.WriteString("scope", "send errors, timeouts and RATE_LIMITED sends: outside kill intervals and, inside rehome intervals, of clients not moved; wire duplicates: outside every interval");
                json.WriteEndObject();

                json.WriteStartObject("generatorChecks");
                foreach ((string role, GeneratorReport r) in generatorChecks)
                {
                    json.WriteStartObject(role);
                    json.WriteNumber("rateLimited", r.WsRateLimited + r.HttpRateLimited);
                    json.WriteNumber("wsRateLimited", r.WsRateLimited);
                    json.WriteNumber("wsRateLimitedPlaced", checks.RateLimitedPlaced.GetValueOrDefault(role == "canaries" ? "canary" : role));
                    json.WriteNumber("httpRateLimited", r.HttpRateLimited);
                    json.WriteNumber("httpFillTruncated", r.FillTruncated);
                    json.WriteNumber("unknownPath", r.UnknownPath);
                    json.WriteStartObject("rates");
                    foreach ((string stream, double target, double reached) in r.Rates)
                    {
                        json.WriteStartObject(stream);
                        json.WriteNumber("target", target);
                        json.WriteNumber("ackedPlusSkippedPerSecond", Math.Round(reached, 3));
                        json.WriteBoolean("judged", role == "generator");
                        json.WriteEndObject();
                    }

                    json.WriteEndObject();
                    json.WriteEndObject();
                }

                json.WriteEndObject();

                json.WriteStartObject("livenessOutsideIntervals");
                json.WriteNumber("seconds", Math.Round(liveness.Seconds, 1));
                json.WriteNumber("firstArrivals", liveness.Total);
                json.WriteNumber("catchUp", liveness.CatchUp);
                json.WriteNumber("httpFill", liveness.Http);
                json.WriteNumber("gapFill", liveness.GapFill);
                json.WriteNumber("gapFillShare", liveness.GapFillShare);
                json.WriteStartObject("ofWhichInRehomeIntervals");
                json.WriteString("scope", "first arrivals at clients the rehome was not moving");
                json.WriteNumber("seconds", Math.Round(liveness.RehomeSeconds, 1));
                json.WriteNumber("firstArrivals", liveness.RehomeTotal);
                json.WriteNumber("catchUp", liveness.RehomeCatchUp);
                json.WriteNumber("httpFill", liveness.RehomeHttp);
                json.WriteNumber("gapFill", liveness.RehomeGapFill);
                json.WriteEndObject();
                json.WriteEndObject();
                json.WriteNumber("strayDrops", strayDrops);
                json.WriteStartObject("schedulerLagByInterval");
                json.WriteString("note", "reported, not judged (lead decision 2 of 2026-11-30, (a)): the share of steady-state sends whose scheduler lag was over the saturation limit and the largest lag, in 100 ms buckets touching a kill or rehome interval and in the others (p99 within the limit = share at most 1 %; largestMs null in an events file without the per-bucket largest)");
                foreach (EventsFile events in files)
                {
                    LagSplit.Write(json, events, spans);
                }

                json.WriteEndObject();

                json.WriteStartObject("generatorStops");
                json.WriteString("rule", "lead decision 2 of 2026-11-30: saturation is reported, not judged; (b) a steady second touching no kill or rehome interval whose largest scheduler lag is >= 1 s makes the run invalid; (c) a bound exceeded inside an interval fails the run, invalid when the measuring process's largest lag in that interval is >= the overshoot; each process on its own lag");
                json.WriteStartArray("saturationReported");
                foreach (string reason in saturation)
                {
                    json.WriteStringValue(reason);
                }

                json.WriteEndArray();
                json.WriteStartObject("processes");
                foreach (GeneratorStops g in stops)
                {
                    GeneratorReport? r = generatorChecks.FirstOrDefault(c => (c.Role == "canaries" ? "canary" : c.Role) == g.Role).Report;
                    json.WriteStartObject(g.Role);
                    json.WriteString("source", g.PerBucket ? "events file: largest lag per 100 ms bucket" : "steady maximum of the report (the events file has no per-bucket largest lag)");
                    json.WriteNumber("steadyMaxMs", Math.Round(g.SteadyMaxMs, 3));
                    json.WriteNumber("steadyP99Ms", Math.Round(r?.LagP99Ms ?? 0, 3));
                    json.WriteNumber("cpuPercentOfAllotted", Math.Round(r?.CpuPercent ?? 0, 2));
                    json.WriteStartArray("intervals");
                    foreach (Interval i in intervals)
                    {
                        json.WriteStartObject();
                        json.WriteString("interval", i.Name);
                        json.WriteNumber("largestLagMs", Math.Round(g.LargestIn(i.From, i.To), 3));
                        json.WriteEndObject();
                    }

                    json.WriteEndArray();
                    json.WriteStartArray("stopsOutsideIntervals");
                    foreach ((string role, int second, double largest) in stopsOutside.Where(x => x.Role == g.Role))
                    {
                        json.WriteStartObject();
                        json.WriteNumber("steadySecond", second);
                        json.WriteNumber("largestLagMs", Math.Round(largest, 3));
                        json.WriteEndObject();
                    }

                    json.WriteEndArray();
                    json.WriteEndObject();
                }

                json.WriteEndObject();
                json.WriteStartArray("exceedancesInIntervals");
                foreach (Exceedance e in exceedances)
                {
                    json.WriteStartObject();
                    json.WriteString("interval", e.Interval);
                    json.WriteString("process", e.Process);
                    json.WriteString("bound", e.Bound);
                    json.WriteNumber("overshootMs", Math.Round(e.OvershootMs, 1));
                    json.WriteNumber("largestLagMs", Math.Round(e.LargestLagMs, 3));
                    json.WriteBoolean("lagFromSteadyMaximum", e.LagFromSteadyMaximum);
                    json.WriteString("judged", e.Invalid ? "invalid" : "failed");
                    json.WriteEndObject();
                }

                json.WriteEndArray();
                json.WriteEndObject();

                json.WriteStartObject("lossAuditCoverage");
                json.WriteString("rule", "lead decision 2 of the third block of 2026-11-30: the loss and 10 s lines are met only by a run whose audit covered every client (welcomed and first /sync read)");
                json.WriteNumber("clientsCovered", covered);
                json.WriteNumber("clientsInLedgers", ledgerClients);
                json.WriteBoolean("complete", coverageComplete);
                (bool lossLineMet, bool deadlineLineMet) = ClientStartRule.Lines(coverageComplete, missing, mismatches, phantoms, late);
                json.WriteBoolean("lossLineMet", lossLineMet);
                json.WriteBoolean("deadlineLineMet", deadlineLineMet);
                json.WriteEndObject();
                if (auditRoot is { } root)
                {
                    json.WritePropertyName("loss");
                    root.WriteTo(json);
                }

                if (!run.Passengers.Run)
                {
                    json.WriteStartObject("passengers");
                    json.WriteBoolean("run", false);
                    json.WriteString("note", "passengers were not run (no --probe bundle)");
                    json.WriteEndObject();
                }
                else
                {
                    RunSupport.CopyFrom(json, Files("passengers", "report.json"), "passengers");
                }

                json.WriteString("serversSource", "node dumps copied into the run folder at the end of the run (each node's last start)");
                json.WriteStartObject("servers");
                foreach (NodeInfo node in cluster.Nodes)
                {
                    RunSupport.WriteDump(json, node.NodeId[(node.NodeId.LastIndexOf('-') + 1)..], RunSupport.ReadDump(Path.Combine(folder, ChaosRun.DumpFile(node.Index))));
                }

                json.WriteEndObject();
                RunSupport.CopyFrom(json, Files("main", "report.json"), "generator");
                RunSupport.CopyFrom(json, Files("canary", "report.json"), "canaryGenerator");
                json.WriteEndObject();
            }

            if (checks.ReplayBoundRepeatsOutside is { } repeatsOutside)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  Repeats at or below a replay bound (P34; reported, not judged): {checks.ReplayBoundRepeatsInside.Values.Sum()} inside the intervals, {repeatsOutside} outside."));
            }

            Console.WriteLine($"Chaos run {run.RunId}: {verdict.ToUpperInvariant()}{string.Concat(invalid.Concat(failures).Select(r => Environment.NewLine + "  - " + r))}");
            Console.WriteLine($"Report: {reportPath}");
            return verdict switch { "passed" => 0, "failed" => 1, _ => 3 };
        }
    }

    private static HashSet<(string Role, long Ordinal)> Affected(HashSet<long> generator, HashSet<long> canary) =>
        [.. generator.Select(static o => ("generator", o)), .. canary.Select(static o => ("canary", o))];

    private static void WriteInside(Utf8JsonWriter json, IntervalChecks checks, string name)
    {
        (long errors, long timeouts, long duplicates, long syncs, long rateLimited) = checks.Inside.GetValueOrDefault(name);
        json.WriteStartObject("inInterval");
        json.WriteNumber("sendErrors", errors);
        json.WriteNumber("sendTimeouts", timeouts);
        json.WriteNumber("rateLimitedSends", rateLimited);
        json.WriteNumber("recoverySyncFailures", syncs);
        json.WriteNumber("wireDuplicates", duplicates);
        WriteRepeats(json, checks.ReplayBoundRepeatsOutside is null ? null : checks.ReplayBoundRepeatsInside.GetValueOrDefault(name));
        json.WriteEndObject();
    }

    /// <summary>
    /// The allowed repeats at or below a connection's replay bound (P34): reported, never judged (m5-measure-load); null
    /// when no events file of the run carried them.
    /// </summary>
    private static void WriteRepeats(Utf8JsonWriter json, long? repeats)
    {
        if (repeats is { } n)
        {
            json.WriteNumber("replayBoundRepeats", n);
        }
        else
        {
            json.WriteNull("replayBoundRepeats");
        }
    }

    private static void WriteInts(Utf8JsonWriter json, string name, IEnumerable<int> values)
    {
        json.WriteStartArray(name);
        foreach (int value in values)
        {
            json.WriteNumberValue(value);
        }

        json.WriteEndArray();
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

    /// <summary>What the chaos verdict reads from a client process's wsload report (lead decision 2).</summary>
    private sealed record GeneratorReport(long WsRateLimited, long HttpRateLimited, long FillTruncated, long UnknownPath, List<(string Stream, double Target, double Reached)> Rates)
    {
        /// <summary>The <c>ResyncRequired</c>s the process received (full and scoped), from its report.</summary>
        public long Resyncs { get; init; }

        /// <summary>Steady-state scheduler lag: largest, p99 (ms) and the process CPU share of its cores (saturation, reported in chaos).</summary>
        public double LagMaxMs { get; init; }

        public double LagP99Ms { get; init; }

        public double CpuPercent { get; init; }

        /// <summary>How the process's clients started: welcome and first <c>/sync</c> (lead decision 2 of the third block).</summary>
        public ClientStartCounts Start { get; init; } = new(0, 0, null, new Dictionary<string, long>(), new Dictionary<string, long>());

        private const string InitialSyncPrefix = "initialSync:";

        private const string HelloPrefix = "hello:";

        public static GeneratorReport? Read(string path)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using FileStream stream = File.OpenRead(path);
            using JsonDocument document = JsonDocument.Parse(stream);
            JsonElement root = document.RootElement;
            JsonElement errors = root.GetProperty("errors");
            JsonElement delivery = root.GetProperty("delivery");
            double steady = root.GetProperty("steadySeconds").GetDouble();
            var rates = new List<(string, double, double)>();
            foreach (JsonProperty s in root.GetProperty("streams").EnumerateObject())
            {
                double reached = steady > 0 ? (s.Value.GetProperty("acked").GetInt64() + s.Value.GetProperty("skippedDisconnected").GetInt64()) / steady : 0;
                rates.Add((s.Name, s.Value.GetProperty("targetRate").GetDouble(), reached));
            }

            JsonElement lag = root.GetProperty("generator").GetProperty("schedulerLagMs");
            JsonElement connections = root.GetProperty("connections");
            static double Number(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            return new GeneratorReport(
                errors.GetProperty("wsRateLimited").GetInt64(),
                errors.GetProperty("httpRateLimited").GetInt64(),
                delivery.GetProperty("httpFillTruncated").GetInt64(),
                delivery.GetProperty("firstArrivals").GetProperty("unknown").GetInt64() + delivery.GetProperty("duplicates").GetProperty("unknown").GetInt64(),
                rates)
            {
                LagMaxMs = Number(lag, "max"),
                LagP99Ms = Number(lag, "p99"),
                Resyncs = root.TryGetProperty("resyncRequired", out JsonElement resync)
                    ? (long)(Number(resync, "full") + Number(resync, "scoped"))
                    : 0,
                CpuPercent = Number(root.GetProperty("generator"), "cpuPercentOfAllotted"),
                Start = new ClientStartCounts(
                    (long)Number(connections, "target"),
                    (long)Number(connections, "everWelcomed"),
                    connections.TryGetProperty("neverWelcomedBy", out JsonElement by) && by.ValueKind == JsonValueKind.Object
                        ? by.EnumerateObject().ToDictionary(static e => e.Name, static e => e.Value.GetInt64())
                        : null,
                    Prefixed(errors, InitialSyncPrefix),
                    Prefixed(errors, HelloPrefix)),
            };
        }

        private static Dictionary<string, long> Prefixed(JsonElement errors, string prefix) =>
            errors.EnumerateObject()
                .Where(e => e.Name.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(e => e.Name[prefix.Length..], static e => e.Value.GetInt64());
    }

    /// <summary>What the chaos verdict reads from the passengers' report (chat-probe passenger mode).</summary>
    private sealed record PassengerReport(string Verdict, List<string> Reasons, long RateLimited, Dictionary<int, int> OnVictim)
    {
        public static PassengerReport? Read(string path)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using FileStream stream = File.OpenRead(path);
            using JsonDocument document = JsonDocument.Parse(stream);
            JsonElement root = document.RootElement;
            var onVictim = new Dictionary<int, int>();
            if (root.TryGetProperty("kills", out JsonElement kills))
            {
                foreach (JsonElement kill in kills.EnumerateArray())
                {
                    onVictim[kill.GetProperty("number").GetInt32()] = kill.GetProperty("passengersOnVictim").GetInt32();
                }
            }

            return new PassengerReport(
                root.GetProperty("verdict").GetString() ?? "error",
                [.. root.GetProperty("reasons").EnumerateArray().Select(static r => r.GetString() ?? string.Empty)],
                root.TryGetProperty("rateLimited", out JsonElement limited) ? limited.GetInt64() : 0,
                onVictim);
        }
    }
}
