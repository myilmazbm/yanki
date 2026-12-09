using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>What the load and chaos runs share: run folder, wsload arguments, status reading, dumps and report pieces.</summary>
[SupportedOSPlatform("windows")]
internal static class RunSupport
{
    public static string NewRunId(string kind) => kind + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    public static string RunFolder(ClusterDescription cluster, string runId)
    {
        string folder = Path.Combine(cluster.Root, "runs", runId);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>The traffic of §1.3 item 3 as <c>yanki-wsload</c> arguments, with the run's own overrides.</summary>
    public sealed record Traffic(
        int Users,
        int Ramp,
        string? FanoutChannel,
        double FanoutRate,
        int FanoutSenders,
        double ChatRate,
        TimeSpan Warmup,
        TimeSpan Duration,
        TimeSpan Settle,
        TimeSpan MinSteady,
        string SourceAddresses,
        string SourcePorts = "20000-44999")
    {
        public static Traffic From(ClusterArguments arguments, ClusterDescription cluster, int users, TimeSpan? minSteady = null)
        {
            TimeSpan duration = arguments.Duration("--duration", TimeSpan.FromMinutes(20));
            return new Traffic(
                users,
                arguments.Int("--ramp", 500),
                arguments.String("--fanout-channel") ?? cluster.Users.LargeChannels.FirstOrDefault(),
                arguments.Double("--fanout-rate", 200),
                arguments.Int("--fanout-senders", 50),
                arguments.Double("--chat-rate", 500),
                arguments.Duration("--warmup", TimeSpan.FromMinutes(2)),
                duration,
                arguments.Duration("--settle", TimeSpan.FromSeconds(10)),
                arguments.Duration("--min-steady", minSteady ?? TimeSpan.FromMinutes(20)),
                arguments.String("--source-addresses", "127.0.0.1-127.0.0.16"),
                arguments.String("--source-ports", "20000-44999"));
        }

        public List<string> Arguments(IEnumerable<NodeInfo> endpoints, int userOffset, bool withFanout)
        {
            var list = new List<string>
            {
                "--endpoints", string.Join(",", endpoints.Select(static n => n.WsUrl)),
                "--first-endpoint", "spread",
                "--users", Users.ToString(CultureInfo.InvariantCulture),
                "--user-offset", userOffset.ToString(CultureInfo.InvariantCulture),
                "--ramp", Ramp.ToString(CultureInfo.InvariantCulture),
                "--warmup", ClusterArguments.Seconds(Warmup),
                "--duration", ClusterArguments.Seconds(Duration),
                "--settle", ClusterArguments.Seconds(Settle),
                "--min-steady", ClusterArguments.Seconds(MinSteady),
                "--source-addresses", SourceAddresses,
            };
            if (SourcePorts != "system")
            {
                list.AddRange(["--source-ports", SourcePorts]);
            }

            if (withFanout && FanoutChannel is not null && FanoutRate > 0)
            {
                list.AddRange(["--fanout-channel", FanoutChannel, "--fanout-rate", Num(FanoutRate), "--fanout-senders", FanoutSenders.ToString(CultureInfo.InvariantCulture)]);
            }

            if (ChatRate > 0)
            {
                list.AddRange(["--chat-rate", Num(ChatRate)]);
            }

            return list;
        }

        public void Write(Utf8JsonWriter json)
        {
            json.WriteStartObject("traffic");
            json.WriteNumber("users", Users);
            json.WriteNumber("rampPerSecond", Ramp);
            json.WriteString("fanoutChannel", FanoutChannel);
            json.WriteNumber("fanoutRate", FanoutRate);
            json.WriteNumber("fanoutSenders", FanoutSenders);
            json.WriteNumber("chatRate", ChatRate);
            json.WriteNumber("warmupSeconds", Warmup.TotalSeconds);
            json.WriteNumber("durationSeconds", Duration.TotalSeconds);
            json.WriteNumber("settleSeconds", Settle.TotalSeconds);
            json.WriteNumber("sourceAddresses", WsLoadSourceCount(SourceAddresses));
            json.WriteString("sourcePorts", SourcePorts == "system" ? "system dynamic range" : "explicit " + SourcePorts + " per source address");
            json.WriteEndObject();
        }
    }

    /// <summary>
    /// Waits until the seed's last rows are older than a mesh node's catch-up window (margin 10 s + skew 0.5 s, with
    /// slack). Seeded ids carry the seeding moment, not <c>created_at</c>: a node that starts right after the seed reads
    /// its last seconds as new on its first mesh link and pushes them to clients during the ramp (seen at small scale:
    /// queue overflows on a survivor before any kill).
    /// </summary>
    public static async Task WaitPastSeedAsync(ClusterDescription cluster, CancellationToken cancellationToken)
    {
        string report = cluster.PathOf("seed-report.json");
        if (!File.Exists(report))
        {
            return;
        }

        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(report, cancellationToken));
        if (!document.RootElement.TryGetProperty("generatedUtc", out JsonElement at))
        {
            return;
        }

        TimeSpan left = at.GetDateTime().ToUniversalTime() + TimeSpan.FromSeconds(15) - DateTime.UtcNow;
        if (left > TimeSpan.Zero)
        {
            await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"Waiting {left.TotalSeconds:F0} s until the seed's last rows are out of the catch-up window."));
            await Task.Delay(left, cancellationToken);
        }
    }

    /// <summary>
    /// The database's cache state when the generator starts and when it ends (P14 (d)): the record writes the run's
    /// cache condition from here, not from memory.
    /// </summary>
    public static void WriteCacheState(Utf8JsonWriter json, SqlSide.CacheState before, SqlSide.CacheState after)
    {
        json.WriteStartObject("sqlCache");
        foreach ((string name, SqlSide.CacheState state) in new[] { ("beforeGenerator", before), ("afterGenerator", after) })
        {
            json.WriteStartObject(name);
            json.WriteString("readUtc", state.ReadUtc);
            json.WriteBoolean("autoClose", state.AutoClose);
            json.WriteNumber("bufferPages", state.BufferPages);
            json.WriteNumber("cachedPlans", state.CachedPlans);
            json.WriteEndObject();
        }

        json.WriteEndObject();
    }

    public static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>The number of source addresses of a <c>--source-addresses</c> value (the report names no address).</summary>
    public static int WsLoadSourceCount(string text)
    {
        int count = 0;
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] range = part.Split('-');
            count += range.Length == 2 && int.TryParse(range[0][(range[0].LastIndexOf('.') + 1)..], CultureInfo.InvariantCulture, out int a)
                && int.TryParse(range[1][(range[1].LastIndexOf('.') + 1)..], CultureInfo.InvariantCulture, out int b)
                ? (b - a) + 1
                : 1;
        }

        return count;
    }

    /// <summary>A client process's live status (<c>yanki-wsload-status/1</c>), or null while it is not there yet.</summary>
    public sealed record Status(string Phase, long Ticks, long SteadyStart, long SteadyEnd, int Users, int Welcomed, int Reconnecting, int Recovering, int[] Connected, int[] HotSenders, int Rehoming, int RehomeSeq, int RehomeUnclosed, long RehomeFaults);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A status file that is being replaced or half written is read again on the next poll.")]
    public static Status? ReadStatus(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument document = JsonDocument.Parse(stream);
            JsonElement r = document.RootElement;
            return new Status(
                r.GetProperty("phase").GetString() ?? string.Empty,
                r.GetProperty("ticks").GetInt64(),
                r.GetProperty("steadyStartTicks").GetInt64(),
                r.GetProperty("steadyEndTicks").GetInt64(),
                r.GetProperty("users").GetInt32(),
                r.GetProperty("welcomed").GetInt32(),
                r.GetProperty("reconnecting").GetInt32(),
                r.GetProperty("recovering").GetInt32(),
                [.. r.GetProperty("connectedByEndpoint").EnumerateArray().Select(static v => v.GetInt32())],
                [.. r.GetProperty("fanoutSendersByEndpoint").EnumerateArray().Select(static v => v.GetInt32())],
                r.TryGetProperty("rehoming", out JsonElement rehoming) ? rehoming.GetInt32() : 0,
                r.TryGetProperty("rehomeSeq", out JsonElement rehomeSeq) ? rehomeSeq.GetInt32() : 0,
                r.TryGetProperty("rehomeUnclosed", out JsonElement unclosed) ? unclosed.GetInt32() : 0,
                r.TryGetProperty("rehomeFaults", out JsonElement faults) ? faults.GetInt64() : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Applies the SQL mask to the LocalDB process this cluster created (only that one: nothing shared is touched).</summary>
    public static async Task<string> ApplySqlAffinityAsync(ClusterDescription cluster, CancellationToken cancellationToken)
    {
        if (cluster.Affinity.Sql is not { } mask)
        {
            return "none";
        }

        if (!cluster.Database.CreatedInstance || cluster.Database.LocalDbInstance is null)
        {
            return "not applied (SQL instance not created by this cluster)";
        }

        // The lead asked for the binding inside SQL Server (2026-12-01), but LocalDB accepts ALTER SERVER CONFIGURATION SET
        // PROCESS AFFINITY without effect (affinity_type stays AUTO, its 8 schedulers float over the process mask) and
        // undoes a process mask set from outside within about a minute. A job object's affinity holds: the process is
        // confined once and read back, and a run whose mask does not hold says so in its report.
        string connection = SqlSide.ConnectionString(cluster.Database);
        string held = await SqlSide.ConfineAsync(connection, Native.ParseHex(mask), cancellationToken);
        return held == mask ? mask : $"confined to {mask} but the process mask reads {held}";
    }

    /// <summary>The totals of a node's instrument dump the item-3 and item-4 verdicts read.</summary>
    public sealed record DumpTotals(bool Present, double FramesDropped, double QueueOverflows, double ResyncRequired, double GapFills, double CatchUpMessages, double MeshFramesDropped)
    {
        /// <summary>The node's runtime monitor (collections, thread pool, pause detector); null in a dump written before it existed.</summary>
        public JsonElement? Runtime { get; init; }

        /// <summary>The session lookup instruments (<c>yanki.identity.*</c>), as the dump has them; empty in an older dump.</summary>

        public IReadOnlyList<JsonElement> SessionLookups { get; init; } = [];
    }

    public static DumpTotals ReadDump(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return new DumpTotals(false, 0, 0, 0, 0, 0, 0);
        }

        using FileStream stream = File.OpenRead(path);
        using JsonDocument document = JsonDocument.Parse(stream);
        double Sum(string instrument, string? tag = null, string? value = null)
        {
            double total = 0;
            foreach (JsonElement series in document.RootElement.EnumerateArray())
            {
                if (series.GetProperty("instrument").GetString() != instrument)
                {
                    continue;
                }

                if (tag is not null && !(series.GetProperty("tags").TryGetProperty(tag, out JsonElement t) && t.GetString() == value))
                {
                    continue;
                }

                total += series.GetProperty("sum").GetDouble();
            }

            return total;
        }

        return new DumpTotals(
            true,
            Sum("yanki.realtime.frames", "direction", "dropped"),
            Sum("yanki.realtime.delivery.queue_overflows"),
            Sum("yanki.realtime.delivery.resync_required"),
            Sum("yanki.realtime.delivery.gap_fills"),
            Sum("yanki.realtime.delivery.catch_up_messages"),
            Sum("yanki.cluster.frames_dropped"))
        {
            Runtime = document.RootElement.EnumerateArray()
                .Where(static s => s.GetProperty("instrument").GetString() == "yanki.runtime" && s.TryGetProperty("runtime", out _))
                .Select(static s => (JsonElement?)s.GetProperty("runtime").Clone())
                .FirstOrDefault(),
            SessionLookups = [.. document.RootElement.EnumerateArray()
                .Where(static s => s.GetProperty("instrument").GetString()?.StartsWith("yanki.identity.session_", StringComparison.Ordinal) == true)
                .Select(static s => s.Clone())],
        };
    }

    public static void WriteDump(Utf8JsonWriter json, string name, DumpTotals dump)
    {
        json.WriteStartObject(name);
        json.WriteBoolean("present", dump.Present);
        json.WriteNumber("framesDropped", dump.FramesDropped);
        json.WriteNumber("queueOverflows", dump.QueueOverflows);
        json.WriteNumber("resyncRequired", dump.ResyncRequired);
        json.WriteNumber("gapFills", dump.GapFills);
        json.WriteNumber("catchUpMessages", dump.CatchUpMessages);
        json.WriteNumber("meshFramesDropped", dump.MeshFramesDropped);
        WriteRuntimeSummary(json, dump.Runtime);
        json.WriteStartArray("sessionLookups");
        foreach (JsonElement series in dump.SessionLookups)
        {
            series.WriteTo(json);
        }

        json.WriteEndArray();
        json.WriteEndObject();
    }

    /// <summary>
    /// The short form of a process's runtime monitor (node dump or wsload report): collections, the longest pauses, the
    /// pause detector's largest lateness of each sleeper, memory and thread-pool peaks. <c>runtime: null</c> when the
    /// file was written before the monitor existed. The collector's mode, heap count and adaptive mode
    /// (<c>gcDynamicAdaptationMode</c>: the runtime's own <c>GCDynamicAdaptationMode</c>, 0 = DATAS off; null when the
    /// runtime did not report it) and the processors the process counted are what it ran with, so a record's conditions
    /// can quote them for every run (m4-testnode-runtime).
    /// </summary>
    public static void WriteRuntimeSummary(Utf8JsonWriter json, JsonElement? runtime)
    {
        if (runtime is not { } r)
        {
            json.WriteNull("runtime");
            return;
        }

        json.WriteStartObject("runtime");
        JsonElement gc = r.GetProperty("gc");
        json.WriteString("gcMode", gc.GetProperty("mode").GetString());
        json.WritePropertyName("gcHeaps");
        gc.GetProperty("heaps").WriteTo(json);
        if (gc.TryGetProperty("configuration", out JsonElement configuration)
            && configuration.TryGetProperty("GCDynamicAdaptationMode", out JsonElement adaptation)
            && long.TryParse(adaptation.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long mode))
        {
            json.WriteNumber("gcDynamicAdaptationMode", mode);
        }
        else
        {
            json.WriteNull("gcDynamicAdaptationMode");
        }

        if (r.TryGetProperty("processorCount", out JsonElement processors))
        {
            json.WritePropertyName("processorCount");
            processors.WriteTo(json);
        }
        else
        {
            json.WriteNull("processorCount");
        }

        json.WritePropertyName("collections");
        gc.GetProperty("collections").WriteTo(json);
        json.WriteNumber("gcTotalPauseMs", gc.GetProperty("totalPauseMs").GetDouble());
        json.WriteNumber("gcPausesOverThreshold", gc.GetProperty("pausesOverThreshold").GetArrayLength());
        json.WriteStartArray("longestGcPauses");
        foreach (JsonElement pause in gc.GetProperty("longestPauses").EnumerateArray().Take(5))
        {
            pause.WriteTo(json);
        }

        json.WriteEndArray();
        json.WritePropertyName("memory");
        gc.GetProperty("memory").WriteTo(json);
        json.WritePropertyName("threadPool");
        r.GetProperty("threadPool").WriteTo(json);
        JsonElement detector = r.GetProperty("pauseDetector");
        json.WriteStartObject("pauseDetector");
        json.WriteNumber("thresholdMs", detector.GetProperty("thresholdMs").GetDouble());
        foreach (string sleeper in new[] { "dedicatedThread", "threadPoolTimer" })
        {
            JsonElement s = detector.GetProperty(sleeper);
            json.WriteStartObject(sleeper);
            json.WriteNumber("maxLatenessMs", s.GetProperty("maxLatenessMs").GetDouble());
            json.WriteNumber("overThreshold", s.GetProperty("overThreshold").GetInt64());
            json.WriteEndObject();
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>Machine class, masks and SQL conditions (plan §6), without any name.</summary>
    public static void WriteConditions(Utf8JsonWriter json, ClusterDescription cluster, string? nodeMask, string sqlMask, int nodes, bool mesh, string? generatorMask = null, string? seedReport = null)
    {
        json.WriteStartObject("conditions");
        json.WriteString("machine", string.Create(
            CultureInfo.InvariantCulture,
            $"{cluster.Affinity.Topology}, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024):F0} GB memory"));
        json.WriteNumber("nodes", nodes);
        json.WriteBoolean("mesh", mesh);
        json.WriteString("transport", "ws (loopback)");
        json.WriteStartObject("processorMasks");
        json.WriteString("node", nodeMask ?? "none");
        json.WriteString("generator", generatorMask ?? cluster.Affinity.Generator ?? "none");
        json.WriteString("sql", sqlMask);
        json.WriteString("note", "masks do not reserve cores; other work on the machine may run on them");
        json.WriteEndObject();
        json.WriteString("sqlInstance", cluster.Database.LocalDbInstance is null ? "from YANKILOAD_CONNECTION" : "LocalDB (own instance)");
        WriteStrings(json, "runtimeOverrideVariables", RuntimeOverrideVariables());
        CopyFrom(json, seedReport ?? cluster.PathOf("seed-report.json"), "seed", ["generatedUtc", "sql", "parameters", "plan", "tables", "indexes"]);
        json.WriteEndObject();
    }

    /// <summary>Copies selected top-level properties of a JSON file (or the whole of it when <paramref name="only"/> is null) under <paramref name="name"/>.</summary>
    public static void CopyFrom(Utf8JsonWriter json, string path, string name, string[]? only = null)
    {
        if (!File.Exists(path))
        {
            json.WriteNull(name);
            return;
        }

        using FileStream stream = File.OpenRead(path);
        using JsonDocument document = JsonDocument.Parse(stream);
        if (only is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            json.WritePropertyName(name);
            document.RootElement.WriteTo(json);
            return;
        }

        json.WriteStartObject(name);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (only.Contains(property.Name, StringComparer.Ordinal))
            {
                property.WriteTo(json);
            }
        }

        json.WriteEndObject();
    }

    /// <summary>The <c>invalidReasons</c> of a wsload report that concern the generator itself (ports, saturation).</summary>
    public static List<string> GeneratorInvalidity(string reportPath)
    {
        var reasons = new List<string>();
        if (!File.Exists(reportPath))
        {
            reasons.Add("no generator report");
            return reasons;
        }

        using FileStream stream = File.OpenRead(reportPath);
        using JsonDocument document = JsonDocument.Parse(stream);
        if (document.RootElement.TryGetProperty("invalidReasons", out JsonElement invalid))
        {
            foreach (JsonElement reason in invalid.EnumerateArray())
            {
                string text = reason.GetString() ?? string.Empty;
                if (text.StartsWith("port exhaustion", StringComparison.Ordinal) || text.StartsWith("generator saturated", StringComparison.Ordinal))
                {
                    reasons.Add(text);
                }
            }
        }

        return reasons;
    }

    /// <summary>
    /// The names (never the values) of the DOTNET_* and COMPlus_* variables in the driver's environment. NodeHost.Prepare
    /// removes only DOTNET_ENVIRONMENT of them, so every other one reaches both kinds of node and may override their
    /// runtime configuration (collector, tiered compilation, PGO, affinity). A field for the record's conditions, not a
    /// validity rule (m4-testnode-runtime).
    /// </summary>
    public static IEnumerable<string> RuntimeOverrideVariables() =>
        Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(static k => (k.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)
                    || k.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase))
                && !k.Equals("DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase);

    public static void WriteStrings(Utf8JsonWriter json, string name, IEnumerable<string> values)
    {
        json.WriteStartArray(name);
        foreach (string value in values)
        {
            json.WriteStringValue(value);
        }

        json.WriteEndArray();
    }

    public static Dictionary<string, string> ToolEnvironment(ClusterDescription cluster) =>
        new() { [SqlSide.ConnectionVariable] = SqlSide.ConnectionString(cluster.Database) };
}
