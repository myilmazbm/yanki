using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using Yanki.Tools.Shared;

namespace Yanki.Cluster;

/// <summary>The cluster's life: <c>up</c>, <c>status</c>, <c>kill</c>, <c>start</c>, <c>stop</c>, <c>down</c>.</summary>
[SupportedOSPlatform("windows")]
internal static class ClusterCommands
{
    public const int Ok = 0;
    public const int Usage = 2;
    public const int Failed = 4;

    public static string RootOf(ClusterArguments arguments)
    {
        string name = NameOf(arguments);
        return arguments.String("--root") is { } root
            ? Path.GetFullPath(root)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "yanki-e2e", name);
    }

    public static string NameOf(ClusterArguments arguments)
    {
        string name = arguments.String("--name", "e2e");
        return name.Length is > 0 and <= 20 && name.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            ? name
            : throw new FormatException("--name must be 1-20 characters a-z, 0-9 or '-'.");
    }

    public static byte[] Secret() => LoadSessionTokens.ReadSecret()
        ?? throw new UsageException($"{LoadSessionTokens.SecretVariable} must hold the run secret (at least {LoadSessionTokens.MinimumSecretLength} characters).");

    public static ClusterDescription Load(ClusterArguments arguments) =>
        ClusterDescription.TryRead(RootOf(arguments)) ?? throw new UsageException($"No cluster '{NameOf(arguments)}' is up (no description in its folder).");

    public static async Task<int> UpAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        string name = NameOf(arguments);
        string root = RootOf(arguments);
        int nodes = arguments.Int("--nodes", 3);
        string databaseName = arguments.String("--database", SqlSide.DatabaseFor(name));
        int users = arguments.Int("--users", 3_000);
        bool seed = !arguments.Has("--no-seed");
        bool start = !arguments.Has("--no-start");
        List<string> settings = [.. arguments.All("--set")];
        List<string> seedOptions = arguments.PassThrough("--seed:");
        (AffinityInfo affinity, string?[] masks) = CoreLayout.Plan(arguments, Math.Max(1, nodes));
        Unused(arguments);
        if (nodes is < 1 or > 3)
        {
            throw new UsageException("--nodes must be 1, 2 or 3.");
        }

        if (ClusterDescription.TryRead(root) is not null)
        {
            throw new UsageException($"Cluster '{name}' already has a description; run 'yanki-cluster down --name {name}' first.");
        }

        byte[] secret = Secret();
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any() && !File.Exists(MarkerIn(root)))
        {
            throw new UsageException($"{root} is not empty and is not a yanki-cluster folder; give an empty or new --root.");
        }

        // The marker comes first: 'down' removes a folder without a description only when it carries the marker.
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(MarkerIn(root), "yanki-cluster folder; 'yanki-cluster down' removes it." + Environment.NewLine, cancellationToken);
        string? connectionVariable = Environment.GetEnvironmentVariable(SqlSide.ConnectionVariable) is { Length: > 0 } ? SqlSide.ConnectionVariable : null;
        string? instance = connectionVariable is null ? SqlSide.InstanceFor(name) : null;
        var database = new DatabaseInfo
        {
            Name = connectionVariable is null ? databaseName : SqlSide.DatabaseName(Environment.GetEnvironmentVariable(connectionVariable)!),
            LocalDbInstance = instance,
            ConnectionVariable = connectionVariable,
            FilesDirectory = instance is null ? null : Path.Combine(root, "db"),
        };
        string connection = SqlSide.ConnectionString(database);
        database = database with { DataSource = SqlSide.DataSource(connection) };

        // The description is written before anything is created and again after each creation, so that 'down' after a
        // half-failed 'up' still knows what to remove.
        var nodeList = new List<NodeInfo>();
        var cluster = new ClusterDescription
        {
            Name = name,
            Root = root,
            CreatedUtc = DateTime.UtcNow,
            Database = database,
            Secrets = new SecretRules(),
            Users = new UsersInfo { Count = users, SeedOptions = seedOptions },
            Affinity = affinity,
            Nodes = nodeList,
            NodeSettings = settings,
        };
        cluster.Write();
        if (instance is not null)
        {
            if (!await SqlSide.InstanceExistsAsync(instance, cancellationToken))
            {
                Console.WriteLine($"Creating LocalDB instance {instance}.");
                await SqlSide.CreateInstanceAsync(instance, cancellationToken);
                cluster = cluster with { Database = cluster.Database with { CreatedInstance = true } };
                cluster.Write();
            }
            else
            {
                await SqlSide.StartInstanceAsync(instance, cancellationToken);
            }
        }

        bool exists = await SqlSide.DatabaseExistsAsync(connection, cancellationToken);
        if (!seed)
        {
            // Without the seed the nodes would start on a database without the schema or the users the tools sign in
            // as: refuse with the reason instead of waiting for nodes that cannot get ready.
            long seeded = exists ? await SqlSide.SeededUsersAsync(connection, cancellationToken) : -1;
            if (seeded < users)
            {
                string reason = seeded < 0
                    ? $"database {database.Name} {(exists ? "carries no yanki-seed marker" : "does not exist")}"
                    : string.Create(CultureInfo.InvariantCulture, $"database {database.Name} holds {seeded} seeded users, fewer than --users {users}");
                throw new UsageException($"--no-seed needs a database that yanki-seed already seeded: {reason}. Run 'up' without --no-seed, or give --users at most the seeded count. 'down --name {name}' removes what this 'up' created.");
            }
        }

        if (!exists)
        {
            if (database.FilesDirectory is { } files)
            {
                Directory.CreateDirectory(files);
            }

            Console.WriteLine($"Creating database {database.Name}.");
            await SqlSide.CreateDatabaseAsync(connection, database.FilesDirectory, cancellationToken);
            string tag = Guid.NewGuid().ToString("N");
            cluster = cluster with { Database = cluster.Database with { CreatedDatabase = true } };
            cluster.Write();
            await SqlSide.SetOwnerTagAsync(connection, tag, cancellationToken);
            cluster = cluster with { Database = cluster.Database with { OwnerTag = tag } };
            cluster.Write();
        }
        else if (await SqlSide.OwnerTagAsync(connection, cancellationToken) is not null)
        {
            throw new UsageException($"Database {database.Name} belongs to another cluster that is up (it carries an owner tag); give another --database or --name.");
        }

        database = cluster.Database;
        for (int i = 0; i < nodes; i++)
        {
            string nodeId = string.Create(CultureInfo.InvariantCulture, $"{name}-n{i}");
            string folder = Path.Combine(root, "nodes", "n" + i.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            using X509Certificate2 certificate = NodeHost.CreateCertificate(nodeId);
            string pfx = Path.Combine(folder, "mesh.pfx");
            await File.WriteAllBytesAsync(pfx, certificate.Export(X509ContentType.Pfx, NodeHost.PfxPassword(secret, nodeId)), cancellationToken);
            int port = FreePort();
            nodeList.Add(new NodeInfo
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
                Affinity = masks[i],
            });
        }

        cluster.Write();

        if (seed)
        {
            var env = new Dictionary<string, string> { [SqlSide.ConnectionVariable] = connection };
            string[] seedArguments = ["run", "--users", users.ToString(CultureInfo.InvariantCulture), .. seedOptions, "--report", cluster.PathOf("seed-report.json")];
            Console.WriteLine($"Seeding {users} users (yanki-seed run).");
            int code = await ToolProcess.RunAsync("yanki-seed", seedArguments, cluster.PathOf("seed.log"), null, env, cancellationToken);
            if (code != 0)
            {
                await Console.Error.WriteLineAsync($"yanki-seed run exited with {code}; the cluster stays down (see seed.log). 'down' removes what was created.");
                return Failed;
            }
        }

        if (instance is not null)
        {
            // P14 (d): Express's AUTO_CLOSE ON closed M2's cluster database between runs; a LocalDB database of this
            // cluster stays open (a SQL instance named by YANKILOAD_CONNECTION is left as its owner set it).
            await SqlSide.SetAutoCloseOffAsync(connection, cancellationToken);
        }

        cluster = cluster with { Users = cluster.Users with { LargeChannels = LargeChannels(cluster) } };
        cluster.Write();
        if (!start)
        {
            // A database left at an older schema (yanki-seed --schema-to): the nodes of this build start after 'migration'.
            Console.WriteLine("Nodes not started (--no-start).");
            PrintSummary(cluster);
            return Ok;
        }

        await StartNodesAsync(cluster, cluster.Nodes, secret, mesh: nodes > 1, label: null, affinity: null, cancellationToken);
        PrintSummary(cluster);
        return Ok;
    }

    /// <summary>Starts nodes, waits for each to be ready and, with the mesh on, for every link between them.</summary>
    public static async Task StartNodesAsync(ClusterDescription cluster, IReadOnlyList<NodeInfo> nodes, byte[] secret, bool mesh, string? label, string? affinity, CancellationToken cancellationToken, NodeLaunch? launch = null)
    {
        var started = new List<(NodeInfo Node, Process Process, Dictionary<string, long> Marks)>();
        foreach (NodeInfo node in nodes)
        {
            Dictionary<string, long> marks = NodeHost.LogMarks(node);
            started.Add((node, NodeHost.Start(cluster, node, secret, mesh, label, affinity, launch), marks));
        }

        cluster.Write();
        try
        {
            try
            {
                await Task.WhenAll(started.Select(s => NodeHost.WaitReadyAsync(s.Node, s.Process, TimeSpan.FromSeconds(120), cancellationToken)));
            }
            catch (InvalidOperationException)
            {
                foreach ((NodeInfo node, Process process, _) in started.Where(s => s.Process.HasExited))
                {
                    await Console.Error.WriteLineAsync($"{node.NodeId} exited with {process.ExitCode.ToString(CultureInfo.InvariantCulture)}; its output on a second start:");
                    await Console.Error.WriteLineAsync(await NodeHost.DiagnoseAsync(cluster, node, secret, cancellationToken, launch));
                }

                throw;
            }
            if (mesh)
            {
                await Task.WhenAll(started.Select(s => NodeHost.WaitLinksAsync(s.Node, cluster.Nodes, s.Marks, TimeSpan.FromSeconds(60), cancellationToken)));
            }
        }
        finally
        {
            foreach ((NodeInfo node, Process process, _) in started)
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

        foreach (NodeInfo node in nodes)
        {
            await Console.Out.WriteLineAsync($"  {node.NodeId} ready{(mesh ? ", mesh links up" : string.Empty)} (pid {node.Pid.ToString(CultureInfo.InvariantCulture)}).");
        }
    }

    public static Task<int> StatusAsync(ClusterArguments arguments)
    {
        ClusterDescription cluster = Load(arguments);
        Unused(arguments);
        foreach (NodeInfo node in cluster.Nodes)
        {
            using Process? process = NodeHost.Find(node);
            if (process is null && node.State == "running")
            {
                node.State = "exited";
                node.Pid = 0;
            }
        }

        cluster.Write();
        PrintSummary(cluster);
        return Task.FromResult(Ok);
    }

    public static Task<int> KillAsync(ClusterArguments arguments)
    {
        ClusterDescription cluster = Load(arguments);
        NodeInfo node = NodeArgument(arguments, cluster);
        Unused(arguments);
        using Process process = NodeHost.Find(node) ?? throw new UsageException($"{node.NodeId} is not running.");
        (Stamp kill, Stamp exited) = NodeHost.Kill(node, process);
        cluster.Write();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{node.NodeId} killed (TerminateProcess) at {kill.Utc:O}; exited {(exited.Ticks - kill.Ticks) * 1000.0 / Stopwatch.Frequency:F1} ms later."));
        return Task.FromResult(Ok);
    }

    public static async Task<int> StartAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = Load(arguments);
        NodeInfo node = NodeArgument(arguments, cluster);
        Unused(arguments);
        using (Process? running = NodeHost.Find(node))
        {
            if (running is not null)
            {
                throw new UsageException($"{node.NodeId} is already running (pid {running.Id.ToString(CultureInfo.InvariantCulture)}).");
            }
        }

        bool mesh = cluster.Nodes.Count > 1;
        await StartNodesAsync(cluster, [node], Secret(), mesh, null, null, cancellationToken);
        return Ok;
    }

    public static async Task<int> StopAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        ClusterDescription cluster = Load(arguments);
        NodeInfo node = NodeArgument(arguments, cluster);
        Unused(arguments);
        using Process process = NodeHost.Find(node) ?? throw new UsageException($"{node.NodeId} is not running.");
        bool graceful = await NodeHost.StopAsync(node, process, TimeSpan.FromSeconds(60), cancellationToken);
        cluster.Write();
        Console.WriteLine(graceful ? $"{node.NodeId} stopped; dump: {node.DumpPath}" : $"{node.NodeId} did not stop within 60 s and was killed (no dump).");
        return Ok;
    }

    /// <summary>Stops every running node gracefully (a dump each).</summary>
    public static async Task StopAllAsync(ClusterDescription cluster, CancellationToken cancellationToken)
    {
        var stops = new List<Task>();
        foreach (NodeInfo node in cluster.Nodes)
        {
            Process? process = NodeHost.Find(node);
            if (process is null)
            {
                if (node.State == "running")
                {
                    node.State = "exited";
                    node.Pid = 0;
                }

                continue;
            }

            stops.Add(StopOneAsync(node, process, cancellationToken));
        }

        await Task.WhenAll(stops);
        cluster.Write();

        static async Task StopOneAsync(NodeInfo node, Process process, CancellationToken cancellationToken)
        {
            using (process)
            {
                await NodeHost.StopAsync(node, process, TimeSpan.FromSeconds(60), cancellationToken);
            }
        }
    }

    public static async Task<int> DownAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        string root = RootOf(arguments);
        bool keepDatabase = arguments.Has("--keep-database");
        string? keepRuns = arguments.String("--keep-runs");
        Unused(arguments);
        ClusterDescription? cluster = ClusterDescription.TryRead(root);
        if (cluster is null)
        {
            if (!Directory.Exists(root))
            {
                Console.WriteLine("Nothing to tear down.");
            }
            else if (File.Exists(MarkerIn(root)))
            {
                DeleteFolder(root);
                Console.WriteLine("No description; removed the cluster folder.");
            }
            else
            {
                throw new UsageException($"{root} has neither a cluster description nor the yanki-cluster marker; nothing was removed.");
            }

            return Ok;
        }

        await StopAllAsync(cluster, cancellationToken);

        // The file load's default share folders, in the cluster folder (load --files removes its own; a driver that was
        // killed cannot). Removed here also when the database and the folder are kept: they are gigabytes of test bytes.
        string shares = FilesLoad.DefaultShares(root);
        if (Directory.Exists(shares))
        {
            DeleteFolder(shares);
            Console.WriteLine("Removed the cluster's file share folders.");
        }

        DatabaseInfo database = cluster.Database;
        if (database.CreatedDatabase)
        {
            if (database.LocalDbInstance is { } local)
            {
                await SqlSide.StartInstanceAsync(local, cancellationToken);
            }

            // The connection string is built now (YANKILOAD_CONNECTION may have changed since 'up'): drop or untag only
            // the database 'up' created, on the instance it was created on, while it still carries the cluster's tag.
            string connection = SqlSide.ConnectionString(database);
            if (await SqlSide.NotOursAsync(connection, database, cancellationToken) is { } reason)
            {
                await Console.Error.WriteLineAsync($"Not dropping: {reason}. Point {SqlSide.ConnectionVariable} at the cluster's database again, or run 'down --keep-database'. Nothing was removed.");
                return Failed;
            }

            if (!keepDatabase)
            {
                await SqlSide.DropDatabaseAsync(connection, cancellationToken);
                Console.WriteLine($"Dropped database {database.Name}.");
            }
            else if (await SqlSide.DatabaseExistsAsync(connection, cancellationToken))
            {
                // A kept database is no longer this cluster's: a later 'up' may reuse it and never drops it.
                await SqlSide.SetOwnerTagAsync(connection, null, cancellationToken);
            }
        }

        if (database.CreatedInstance && !keepDatabase && database.LocalDbInstance is { } instance)
        {
            int others = await SqlSide.UserDatabasesAsync(SqlSide.LocalDbConnection(instance, "master"), cancellationToken);
            if (others > 0)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Kept LocalDB instance {instance}: {others} other database(s) live in it."));
            }
            else
            {
                await SqlSide.DeleteInstanceAsync(instance, cancellationToken);
                Console.WriteLine($"Deleted LocalDB instance {instance}.");
            }
        }

        string runs = Path.Combine(root, "runs");
        if (keepRuns is not null && Directory.Exists(runs))
        {
            string target = Path.GetFullPath(keepRuns);
            Directory.CreateDirectory(target);
            foreach (string run in Directory.GetDirectories(runs))
            {
                Directory.Move(run, Path.Combine(target, Path.GetFileName(run)));
            }

            Console.WriteLine($"Moved the run folders to {target}.");
        }

        if (!keepDatabase)
        {
            DeleteFolder(root);
            Console.WriteLine("Removed the cluster folder.");
        }
        else
        {
            File.Delete(ClusterDescription.FileIn(root));
            Console.WriteLine("Kept the database and its folder; removed the description.");
        }

        return Ok;
    }

    public static void PrintSummary(ClusterDescription cluster)
    {
        Console.WriteLine($"Cluster '{cluster.Name}': {cluster.Nodes.Count} node(s), database {cluster.Database.Name}, {cluster.Users.Count} seeded users.");
        foreach (NodeInfo node in cluster.Nodes)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  [{node.Index}] {node.NodeId}  {node.State,-8} pid {node.Pid,-6} {node.WsUrl}  mesh :{node.MeshPort}  mask {node.Affinity ?? "-"}"));
        }

        Console.WriteLine($"  description: {ClusterDescription.FileIn(cluster.Root)}");
    }

    public static void Unused(ClusterArguments arguments)
    {
        arguments.String("--name");
        arguments.String("--root");
        List<string> unused = [.. arguments.Unused()];
        if (unused.Count > 0)
        {
            throw new UsageException($"Unknown option(s) for '{arguments.Command}': {string.Join(", ", unused)}.");
        }
    }

    private static NodeInfo NodeArgument(ClusterArguments arguments, ClusterDescription cluster)
    {
        if (arguments.Positional.Count != 1 || !int.TryParse(arguments.Positional[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
            || index < 0 || index >= cluster.Nodes.Count)
        {
            throw new UsageException($"'{arguments.Command}' needs a node index 0-{cluster.Nodes.Count - 1}.");
        }

        return cluster.Nodes[index];
    }

    private static List<string> LargeChannels(ClusterDescription cluster)
    {
        var channels = new List<string>();
        int ones = 1;
        int fives = 0;
        List<string> options = cluster.Users.SeedOptions;
        for (int i = 0; i + 1 < options.Count; i++)
        {
            if (options[i] == "--channels-1k")
            {
                ones = int.Parse(options[i + 1], CultureInfo.InvariantCulture);
            }
            else if (options[i] == "--channels-5k")
            {
                fives = int.Parse(options[i + 1], CultureInfo.InvariantCulture);
            }
        }

        if (cluster.Users.Count >= 1_000)
        {
            channels.AddRange(Enumerable.Range(0, ones).Select(static n => "load-1k-" + n.ToString(CultureInfo.InvariantCulture)));
        }

        if (cluster.Users.Count >= 5_000)
        {
            channels.AddRange(Enumerable.Range(0, fives).Select(static n => "load-5k-" + n.ToString(CultureInfo.InvariantCulture)));
        }

        return channels;
    }

    private static string MarkerIn(string root) => Path.Combine(root, ".yanki-cluster");

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void DeleteFolder(string root)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 20)
            {
                // A process that just exited may hold a log file for a moment.
                Thread.Sleep(500);
            }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                Thread.Sleep(500);
            }
        }
    }
}

/// <summary>A usage error: exit code 2 with its message.</summary>
internal sealed class UsageException(string message) : Exception(message);
