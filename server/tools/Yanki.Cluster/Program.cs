using System.Globalization;
using Yanki.Cluster;

if (!OperatingSystem.IsWindows())
{
    await Console.Error.WriteLineAsync("yanki-cluster runs on Windows only (production is Windows Server).");
    return 2;
}

const string Usage = """
    yanki-cluster - local end-to-end cluster and the drivers of the M2 exit criterion (docs/load-tools.md). Not a product.
    Needs YANKILOAD_RUN_SECRET (>= 32 characters). SQL: LocalDB instance YankiE2E-<name> by default, or YANKILOAD_CONNECTION.

    Cluster (default --name e2e; folder %LOCALAPPDATA%\yanki-e2e\<name>, or --root <dir>):
      up      [--nodes 3] [--users 3000] [--database yanki_<name>] [--seed:<opt> <v>]... [--no-seed] [--no-start]
              [--set <key=value>]... [--affinity none | --gen-cores 0-3 --sql-cores 4-7 --node-cores 8-10/11-13/14-15]
      status
      kill <i>     TerminateProcess, as the chaos run does
      start <i>    starts node i again (same ports, same id) and waits for ready and mesh links
      stop <i>     graceful stop (Ctrl+C): drain, instrument dump, NodeBye
      down    [--keep-database] [--keep-runs <dir>]   stops every node, drops what up created (only while it is
              still that database), removes the folder
              (--keep-runs moves the run folders out first; Directory.Move: same volume)

    Runs (on a cluster that is up; report JSON in <folder>\runs\<run id>\ or --report <file>):
      load    §1.3 item 3: node 0 alone. [--users] [--fanout-rate 200] [--chat-rate 500] [--warmup 2m] [--duration 20m]
              [--min-steady 20m] [--ramp 500] [--source-addresses 127.0.0.1-127.0.0.16] [--source-ports 20000-44999|system] [--wsload:<opt> <v>]...
              [--search] (the search processes run during the load; see 'search up')
              [--files [--file-rate 5] [--upload-at <t>] [--upload-duration 5m] [--upload-concurrency 10] [--upload-bytes 104857600]
               [--upload-rate 12500000] [--scanner amsi|stand-in] [--blob-root <dir on the system disk>] [--min-free-gb 80]
               [--scan-drain-timeout 10m]]   M4 line 8: node 0 as yanki-testnode in roles api,worker, files on (docs/load-tools.md)
              [--push off|measure]   M5: node 0 as yanki-testnode; measure = push on, in-memory key, a transport that drops
               every request inside the node, one subscription per live session (removed after the run)
              [--media <livekit-server.exe>]   M5: LiveKit (digest checked) as a child process on loopback, keys made for
               the run, webhook to node 0; node 0 configured with it (calls: --wsload:call-rate <n>; docs/load-tools.md)
      wave    M5 diagnostics: a reconnect wave on the first --nodes nodes (mesh on with two or more). Traffic options as load
              (defaults --users 6000 --min-steady 60s) and the wave through --wsload: (reconnect-at, reconnect-fraction,
              reconnect-delay-max, devices, calls); [--mesh-probe] (nodes as yanki-testnode counting the mesh link's frames,
              bytes and peer queue depth) [--media <livekit-server.exe>] [--server-build <folder of another build's yanki.exe>];
              processor time of every process of the run
      drill   M5 exit line 4's drill: nodes 0 and 1, mesh on, --media <livekit-server.exe> (both configured), --steps
              a1,a2,b1,b2,c1,c2,d1,d2,d3,d4 (yanki-wsload drill) [--users 400] [--media-webhook on|off] [--mesh-faults] (nodes
              as yanki-testnode with the mesh fault switch); the clients' requests (kill, room, joined, delete-room, seats) through
              the run's control folder (docs/load-tools.md)
      chaos   §1.3 item 4: every node. Same traffic options, and [--kills 3] [--required-kills 3] [--seed <n>]
              [--canaries 30] [--canary-chat-rate 2] [--min-gap 10s] [--restart-delay 0s] [--recover-timeout 120s]
              [--rehome-spread 60s] [--probe <chat-probe.mjs> [--passengers 20] [--passenger-rate 1] [--probe:<opt> <v>]...]
      chaos-verdict --run <run folder> [--report <file>]   judges a chaos run again from its files
      data    §1.3 item 5 against any node: --node <http url> --users <n> --phase history-warm|history-cold|sync-periodic|sync-wave
              [--rate <req/s>] [--warmup 1m] [--duration 5m] [--source-addresses ..] [--insecure] [--out <dir>]
      cold-cache [--database yanki_load]   prints the SQL-side cold-cache step (it never runs it)
      migration [--expect <id>]... [--poll-ms 250] [--report <file>]   M4: stops the nodes, applies the pending migration
              (only those --expect names; default M4's one) with 'yanki migrate', records its duration, steps and log bytes

    Search processes (M3; their own index directories in the cluster folder; mesh off unless --mesh on):
      search up [--count 2] [--search-cores 6-7] [--ready-timeout 4h] [--mesh on|off]   starts them and waits until ready (the first start
              builds the index from SQL); 'load --search' starts any that is not running and records their state
      search down | status

    Exit codes: 0 done / passed, 1 a criterion failed, 2 usage, 3 invalid run, 4 failed.
    """;

if (args.Length >= 2 && args[0] == "__interrupt")
{
    return Native.Interrupt(int.Parse(args[1], CultureInfo.InvariantCulture)) ? 0 : 1;
}

ClusterArguments? arguments = ClusterArguments.Parse(args, Console.Error);
if (arguments is null || arguments.Command is "--help" or "-h" or "help")
{
    await Console.Out.WriteLineAsync(Usage);
    return arguments is null && args.Length > 0 ? 2 : 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    return arguments.Command switch
    {
        "up" => await ClusterCommands.UpAsync(arguments, cancellation.Token),
        "status" => await ClusterCommands.StatusAsync(arguments),
        "kill" => await ClusterCommands.KillAsync(arguments),
        "start" => await ClusterCommands.StartAsync(arguments, cancellation.Token),
        "stop" => await ClusterCommands.StopAsync(arguments, cancellation.Token),
        "down" => await ClusterCommands.DownAsync(arguments, cancellation.Token),
        "load" => await LoadCommand.RunAsync(arguments, cancellation.Token),
        "wave" => await WaveCommand.RunAsync(arguments, cancellation.Token),
        "drill" => await DrillCommand.RunAsync(arguments, cancellation.Token),
        "chaos" => await ChaosCommand.RunAsync(arguments, cancellation.Token),
        "chaos-verdict" => ChaosCommand.Verdict(arguments),
        "data" => await DataCommand.RunAsync(arguments, cancellation.Token),
        "cold-cache" => DataCommand.PrintColdCache(arguments),
        "migration" => await MigrationCommand.RunAsync(arguments, cancellation.Token),
        "search" => await SearchNodes.CommandAsync(arguments, cancellation.Token),
        _ => throw new UsageException($"Unknown command '{arguments.Command}'. Run with --help."),
    };
}
catch (UsageException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    return 2;
}
catch (FormatException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    return 2;
}
catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or Microsoft.Data.SqlClient.SqlException or System.ComponentModel.Win32Exception)
{
    await Console.Error.WriteLineAsync($"Failed: {ex.Message}");
    return 4;
}
catch (OperationCanceledException)
{
    await Console.Error.WriteLineAsync("Interrupted.");
    return 130;
}
