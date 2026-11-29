using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// §1.3 item 5 against any node, given only its URL and the run secret (docs/load-tools.md "§1.3 madde 5"): the node and
/// its database may be on another machine that alone reaches SQL; the generator runs here. One phase per command:
/// <c>history-warm</c>, <c>history-cold</c> (after the SQL-side cache step, see <c>cold-cache</c>), <c>sync-periodic</c>
/// (connections / 10 min) and <c>sync-wave</c> (a third of the connections over the 8 s jitter window).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class DataCommand
{
    public static readonly string[] Phases = ["history-warm", "history-cold", "sync-periodic", "sync-wave"];

    public static async Task<int> RunAsync(ClusterArguments arguments, CancellationToken cancellationToken)
    {
        string? node = arguments.String("--node");
        string phase = arguments.String("--phase", string.Empty);
        int users = arguments.Int("--users", 0);
        double? rate = arguments.String("--rate") is null ? null : arguments.Double("--rate", 0);
        TimeSpan warmup = arguments.Duration("--warmup", TimeSpan.FromMinutes(1));
        TimeSpan duration = arguments.Duration("--duration", TimeSpan.FromMinutes(5));
        TimeSpan minSteady = arguments.Duration("--min-steady", duration);
        string? sources = arguments.String("--source-addresses");
        bool insecure = arguments.Has("--insecure");
        string output = Path.GetFullPath(arguments.String("--out", "."));
        int ramp = arguments.Int("--ramp", 200);
        List<string> extra = arguments.PassThrough("--wsload:");
        ClusterCommands.Unused(arguments);
        if (node is null || !Uri.TryCreate(node, UriKind.Absolute, out Uri? http) || http.Scheme is not ("http" or "https"))
        {
            throw new UsageException("--node <http(s)://host:port> is required.");
        }

        if (!Phases.Contains(phase))
        {
            throw new UsageException($"--phase must be one of {string.Join(", ", Phases)}.");
        }

        if (users < 1)
        {
            throw new UsageException("--users <n> (the seeded users to sign in as) is required.");
        }

        _ = ClusterCommands.Secret();
        double requests = rate ?? phase switch
        {
            "sync-periodic" => users / 600.0,
            "sync-wave" => users / 3.0 / 8.0,
            _ => 500,
        };
        bool history = phase.StartsWith("history", StringComparison.Ordinal);
        string runId = RunSupport.NewRunId("data" + phase.Replace("-", string.Empty, StringComparison.Ordinal));
        Directory.CreateDirectory(output);
        string report = Path.Combine(output, runId + "-wsload.json");
        var ws = new UriBuilder(http) { Scheme = http.Scheme == "https" ? "wss" : "ws", Path = "/ws" }.Uri;
        var wsArguments = new List<string>
        {
            "--endpoints", ws.ToString(),
            "--users", users.ToString(CultureInfo.InvariantCulture),
            "--ramp", ramp.ToString(CultureInfo.InvariantCulture),
            "--warmup", ClusterArguments.Seconds(warmup),
            "--duration", ClusterArguments.Seconds(duration),
            "--min-steady", ClusterArguments.Seconds(minSteady),
            "--http-rate", RunSupport.Num(requests),
            "--http-history-share", history ? "1" : "0",
            "--report", report,
            "--run-id", runId,
        };
        if (phase == "history-cold")
        {
            wsArguments.Add("--http-distinct");
        }

        if (sources is not null)
        {
            wsArguments.AddRange(["--source-addresses", sources]);
        }

        if (insecure)
        {
            wsArguments.Add("--insecure");
        }

        wsArguments.AddRange(extra);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Data run {runId}: {phase}, {users} users, {requests:F1} requests/s, steady {duration.TotalSeconds:F0} s."));
        if (phase == "history-cold")
        {
            Console.WriteLine("Cold cache: this run is valid only right after the SQL-side step ('yanki-cluster cold-cache' prints it).");
        }

        int exit = await ToolProcess.RunAsync("yanki-wsload", wsArguments, Path.Combine(output, runId + "-wsload.log"), null, null, cancellationToken);
        string summary = Path.Combine(output, runId + "-data-report.json");
        await using (FileStream file = File.Create(summary))
        await using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("tool", "yanki-cluster data");
            json.WriteString("format", "yanki-e2e-data/1");
            json.WriteString("criterion", "docs/m2-plan.md §1.3 item 5 (docs/load-tools.md \"§1.3 madde 5\")");
            json.WriteString("runId", runId);
            json.WriteString("phase", phase);
            json.WriteString("verdict", exit switch { 0 => "passed", 1 => "failed", 3 => "invalid", _ => "error" });
            json.WriteNumber("requestsPerSecond", requests);
            json.WriteNumber("users", users);
            json.WriteString("cache", phase == "history-cold" ? "cold if the SQL-side step ran right before (operator's statement)" : "warm");
            json.WriteString("physicalReads", "SQL side: the cold-cache step's read counter before and after the run");
            RunSupport.CopyFrom(json, report, "generator");
            json.WriteEndObject();
        }

        Console.WriteLine($"Report: {summary}");
        return exit;
    }

    /// <summary>Prints the SQL-side cold-cache step; it never runs it (it runs on the machine that reaches SQL).</summary>
    public static int PrintColdCache(ClusterArguments arguments)
    {
        string database = arguments.String("--database", "yanki_load");
        ClusterCommands.Unused(arguments);
        Console.WriteLine($"""
            Cold cache for §1.3 item 5 (docs/load-tools.md "§1.3 madde 5"): run on the machine that reaches SQL, right before
            'yanki-cluster data --phase history-cold', with the node stopped (it is started after the step). The step is
            database scoped: only {database}'s pages leave the buffer pool, a shared server keeps every other cache. It
            needs ALTER on the database and VIEW SERVER STATE.

              powershell -NoProfile -File deploy\lab\Clear-YankiSqlCache.ps1 -Server <sql instance> -Database {database}

            The script prints and then runs exactly this, nothing else:

              USE [{database}];
              SELECT CASE WHEN OBJECT_ID(N'yanki_seed.state') IS NULL THEN 0 ELSE 1 END;   -- stops unless 1
              SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id = DB_ID(N'{database}');   -- pages before
              CHECKPOINT;
              USE [master];
              ALTER DATABASE [{database}] SET OFFLINE WITH ROLLBACK IMMEDIATE;
              ALTER DATABASE [{database}] SET ONLINE;
              SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id = DB_ID(N'{database}');   -- pages after
              SELECT SUM(num_of_reads), SUM(num_of_bytes_read) FROM sys.dm_io_virtual_file_stats(DB_ID(N'{database}'), NULL);

            Right before the run (node started), '-ReadsOnly' prints the database's pages in memory and the read counter
            for the record; after the run it prints the counter again: the difference over the run's history requests is
            the physical reads per request. '-WholeInstance' (DBCC DROPCLEANBUFFERS, sysadmin) empties the whole instance's cache and
            is for a dedicated SQL Server only.
            """);
        return 0;
    }
}
