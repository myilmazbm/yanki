using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yanki.Cluster;

/// <summary>One kill of a chaos run as the driver saw it (Stopwatch ticks and UTC; 0 / null = did not happen).</summary>
internal sealed class KillRecord
{
    public int Number { get; init; }

    public int Node { get; init; }

    public required string NodeId { get; init; }

    public Stamp Kill { get; set; }

    public Stamp Exited { get; set; }

    public Stamp Restarted { get; set; }

    public Stamp Ready { get; set; }

    public Stamp Alive { get; set; }

    public Stamp LinksUp { get; set; }

    public Stamp Recovered { get; set; }

    public bool RecoveredInTime { get; set; }

    public int CanariesOnNode { get; init; }

    public int CanariesConnected { get; init; }

    public int HotSendersOnNode { get; init; }

    public int HotSendersConnected { get; init; }

    public int GeneratorClientsOnNode { get; init; }

    /// <summary>The run has a canary process: no canary connected at the kill (or no status) is then placement not met.</summary>
    public bool CanariesInRun { get; init; }

    /// <summary>The generator's connected clients per endpoint at the kill (its status, at most 1 s old).</summary>
    public int[] GeneratorByEndpoint { get; init; } = [];

    /// <summary>The generator's clients (its <c>--users</c>).</summary>
    public int GeneratorUsers { get; init; }

    /// <summary>The nodes that were running at the kill.</summary>
    public int[] RunningNodes { get; init; } = [];

    /// <summary>The canaries' connected clients per endpoint at the kill.</summary>
    public int[] CanariesByEndpoint { get; init; } = [];

    /// <summary>At least a third of the connected canaries and at least one hot-channel sender were on the node (§1.3 item 4).</summary>
    public bool PlacementMet => CanariesConnected == 0
        ? !CanariesInRun && HotSendersOnNode > 0
        : CanariesOnNode * 3 >= CanariesConnected && HotSendersOnNode > 0;

    /// <summary>
    /// The kill counts (lead decision 1 of the instruments part): every running node held 80–120 % of the generator's
    /// clients / n.
    /// </summary>
    [JsonIgnore]
    public bool Counted => KillBalance.IsBalanced(GeneratorByEndpoint, GeneratorUsers, RunningNodes);

    public long WindowEnd(long fallback) => Recovered.Ticks != 0 ? Recovered.Ticks : fallback;
}

/// <summary>The balance rule of a counted kill.</summary>
internal static class KillBalance
{
    public const double Low = 0.8;
    public const double High = 1.2;

    /// <summary>Clients / n per node, n being every endpoint of the run.</summary>
    public static double Expected(int[] byEndpoint, int users) => byEndpoint.Length == 0 ? 0 : users / (double)byEndpoint.Length;

    /// <summary>True when every running node holds between 80 % and 120 % of <paramref name="users"/> / n.</summary>
    public static bool IsBalanced(int[] byEndpoint, int users, IReadOnlyList<int> running)
    {
        double expected = Expected(byEndpoint, users);
        return expected > 0 && running.Count > 0
            && running.All(i => i >= 0 && i < byEndpoint.Length && byEndpoint[i] >= Low * expected && byEndpoint[i] <= High * expected);
    }
}

/// <summary>
/// One rehome interval (lead decision 1): after a kill's <c>t_recovered</c> the driver asks both client processes to
/// bring every client connected away from its first endpoint back, spread over <c>--rehome-spread</c>, and waits until
/// no client is rehoming, reconnecting or recovering. <see cref="End"/> is that moment (0: it did not come).
/// </summary>
internal sealed class RehomeRecord
{
    public int Number { get; init; }

    public Stamp Start { get; set; }

    public Stamp End { get; set; }

    public bool Finished { get; set; }

    public int[] GeneratorBefore { get; set; } = [];

    public int[] GeneratorAfter { get; set; } = [];

    public int[] CanariesBefore { get; set; } = [];

    public int[] CanariesAfter { get; set; } = [];

    /// <summary>When the rehome did not end in time: clients never closed by the generator (a tool fault).</summary>
    public int UnclosedAtTimeout { get; set; }

    /// <summary>When the rehome did not end in time: clients closed and still reconnecting or recovering (the product's).</summary>
    public int MovingAtTimeout { get; set; }

    public long WindowEnd(long fallback) => End.Ticks != 0 ? End.Ticks : fallback;
}

/// <summary>The passengers of a run: whether they ran, their exit code and their report (lead decision 5).</summary>
internal sealed record PassengerRun
{
    public bool Run { get; init; }

    public int Clients { get; init; }

    public int Exit { get; init; } = -1;
}

/// <summary>
/// What the driver recorded during a chaos run (<c>driver.json</c> in the run folder, format
/// <c>yanki-e2e-chaos-driver/1</c>): enough to judge the run again from its files (<c>chaos-verdict</c>). No secret,
/// no address; ordinals and node indexes only.
/// </summary>
internal sealed record ChaosRun
{
    public const string FormatName = "yanki-e2e-chaos-driver/1";

    public string Format { get; init; } = FormatName;

    public required string RunId { get; init; }

    public int Seed { get; init; }

    public required RunSupport.Traffic Traffic { get; init; }

    public int Canaries { get; init; }

    public int Kills { get; init; }

    public int RequiredKills { get; init; }

    public double RehomeSpreadSeconds { get; init; }

    public string SqlMask { get; init; } = "none";

    /// <summary>The node masks and the generator mask of the run (a later verdict reads them from here, not from the cluster).</summary>
    public string NodeMasks { get; init; } = "none";

    public string GeneratorMask { get; init; } = "none";

    /// <summary>
    /// Copied into the run folder at the end of the run (review finding R4): <c>seed-report.json</c> and, per node
    /// index, <c>node-&lt;i&gt;-dump.json</c> (the node's last start). A verdict of the folder reads these, never the
    /// cluster as it is later.
    /// </summary>
    public const string SeedReportFile = "seed-report.json";

    /// <summary>SQL's connectivity ring buffer and error log of the run (raw; may name the local account; not committed).</summary>
    public const string SqlConnectivityFile = "sql-connectivity.txt";

    public static string DumpFile(int node) => $"node-{node.ToString(System.Globalization.CultureInfo.InvariantCulture)}-dump.json";

    public List<KillRecord> KillRecords { get; init; } = [];

    public List<RehomeRecord> Rehomes { get; init; } = [];

    /// <summary>What went wrong in the run itself (each one makes the run invalid).</summary>
    public List<string> Notes { get; init; } = [];

    /// <summary>What a best-effort step of the driver could not do (the SQL connectivity record, say): reported, never judged.</summary>
    public List<string> Remarks { get; init; } = [];

    public List<string> LoopFailures { get; init; } = [];

    public int MainExit { get; set; } = -1;

    public int CanaryExit { get; set; } = -1;

    public int AuditExit { get; set; } = -1;

    public PassengerRun Passengers { get; set; } = new();

    public static string FileIn(string folder) => Path.Combine(folder, "driver.json");

    public void Write(string folder) =>
        File.WriteAllText(FileIn(folder), JsonSerializer.Serialize(this, ChaosJson.Default.ChaosRun));

    public static ChaosRun Read(string folder)
    {
        using FileStream stream = File.OpenRead(FileIn(folder));
        ChaosRun run = JsonSerializer.Deserialize(stream, ChaosJson.Default.ChaosRun) ?? throw new InvalidDataException("driver.json is empty.");
        return run.Format == FormatName ? run : throw new InvalidDataException($"driver.json is not a {FormatName} file.");
    }
}

[JsonSerializable(typeof(ChaosRun))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class ChaosJson : JsonSerializerContext;

/// <summary>One welcomed connection from a <c>yanki-wsload-events/2</c> file.</summary>
internal readonly record struct Connection(int Endpoint, long Welcome, long Close, int CloseKind, int Resume, long Replay, long Sync, int SyncStatus, long Recovered);

/// <summary>A failed send: intended and resolution ticks, endpoint it was sent on, kind (0 error, 1 timeout, 2 rate limited).</summary>
internal readonly record struct SendFailure(long Intended, long Resolved, int Endpoint, int Kind);

/// <summary>A recovery <c>/sync</c> that did not return 200: tick, status, kind (0 after a reconnect, 1 after ResyncRequired).</summary>
internal readonly record struct SyncFailure(long At, int Status, int Kind);

/// <summary>A <c>ResyncRequired</c> a client received (P14 (b)): tick, endpoint of its connection, conversations named (0: full).</summary>
internal readonly record struct ResyncEvent(long At, int Endpoint, int Conversations);

/// <summary>A client of a client process's events file.</summary>
internal sealed record EventsClient(long Ordinal, List<Connection> Connections, List<SendFailure> SendFailures, List<SyncFailure> SyncFailures)
{
    /// <summary>Its <c>ResyncRequired</c>s (empty in a file written before P14 (b); the report's count then shows them unplaced).</summary>
    public List<ResyncEvent> Resyncs { get; init; } = [];
}

/// <summary>A client process's events file (the generator's or the canaries').</summary>
internal sealed class EventsFile
{
    public const string Format = "yanki-wsload-events/2";

    public required string Role { get; init; }

    public long TrafficStart { get; init; }

    public long SteadyStart { get; init; }

    public long SteadyEnd { get; init; }

    /// <summary>Close kind indexes by name (the file lists the names).</summary>
    public int Uncontrolled { get; init; } = -1;

    public int Rehome { get; init; } = -1;

    public required List<EventsClient> Clients { get; init; }

    public long TimelineOrigin { get; init; }

    public int BucketMs { get; init; }

    /// <summary>Per path name, first arrivals per bucket.</summary>
    public required Dictionary<string, long[]> Timeline { get; init; }

    /// <summary>Per path name, wire duplicates (the server sent a seq twice) per bucket, same buckets.</summary>
    public required Dictionary<string, long[]> WireDuplicates { get; init; }

    /// <summary>
    /// Per path name, the allowed repeats at or below a connection's replay bound (P34, m5-replay-duplicates), same buckets;
    /// null in a file written before they were counted apart. Reported, never judged (m5-measure-load).
    /// </summary>
    public Dictionary<string, long[]>? ReplayBoundRepeats { get; init; }

    /// <summary>
    /// Per path name, the first arrivals at clients a rehome was not moving, same buckets (lead decision R3); null in
    /// a file written before it existed.
    /// </summary>
    public Dictionary<string, long[]>? UnmovedTimeline { get; init; }

    /// <summary>Rehome tasks of the process that ended in an exception (a tool fault, lead decision R2).</summary>
    public long RehomeFaults { get; init; }

    /// <summary>
    /// Scheduler lag samples, those over the limit and (null in older files) the largest lag in microseconds, per bucket
    /// of intended time; null in files written before the lag timeline existed.
    /// </summary>
    public (long Origin, double LimitMs, long[] Samples, long[] Over, long[]? MaxUs)? Lag { get; init; }

    public long BucketTicks => Stopwatch.Frequency * BucketMs / 1000;

    public static EventsFile Read(string path, string role)
    {
        using FileStream stream = File.OpenRead(path);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (root.GetProperty("format").GetString() != Format)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} is not a {Format} file.");
        }

        List<string> kinds = [.. root.GetProperty("closeKinds").EnumerateArray().Select(static k => k.GetString() ?? string.Empty)];
        var clients = new List<EventsClient>();
        foreach (JsonElement client in root.GetProperty("clients").EnumerateArray())
        {
            var connections = new List<Connection>();
            foreach (JsonElement c in client.GetProperty("c").EnumerateArray())
            {
                connections.Add(new Connection(
                    c[0].GetInt32(), c[1].GetInt64(), c[2].GetInt64(), c[3].GetInt32(), c[4].GetInt32(), c[5].GetInt64(), c[6].GetInt64(), c[7].GetInt32(), c[8].GetInt64()));
            }

            var sends = new List<SendFailure>();
            if (client.TryGetProperty("s", out JsonElement s))
            {
                sends.AddRange(s.EnumerateArray().Select(static f => new SendFailure(f[0].GetInt64(), f[1].GetInt64(), f[2].GetInt32(), f[3].GetInt32())));
            }

            var syncs = new List<SyncFailure>();
            if (client.TryGetProperty("f", out JsonElement f))
            {
                syncs.AddRange(f.EnumerateArray().Select(static x => new SyncFailure(x[0].GetInt64(), x[1].GetInt32(), x[2].GetInt32())));
            }

            var resyncs = new List<ResyncEvent>();
            if (client.TryGetProperty("r", out JsonElement r))
            {
                resyncs.AddRange(r.EnumerateArray().Select(static x => new ResyncEvent(x[0].GetInt64(), x[1].GetInt32(), x[2].GetInt32())));
            }

            clients.Add(new EventsClient(client.GetProperty("o").GetInt64(), connections, sends, syncs) { Resyncs = resyncs });
        }

        JsonElement timeline = root.GetProperty("timeline");
        return new EventsFile
        {
            Role = role,
            TrafficStart = root.GetProperty("trafficStartTicks").GetInt64(),
            SteadyStart = root.GetProperty("steadyStartTicks").GetInt64(),
            SteadyEnd = root.GetProperty("steadyEndTicks").GetInt64(),
            Uncontrolled = kinds.IndexOf("Uncontrolled"),
            Rehome = kinds.IndexOf("Rehome"),
            Clients = clients,
            TimelineOrigin = timeline.GetProperty("originTicks").GetInt64(),
            BucketMs = timeline.GetProperty("bucketMs").GetInt32(),
            Timeline = Series(timeline),
            WireDuplicates = Series(root.GetProperty("wireDuplicates")),
            ReplayBoundRepeats = root.TryGetProperty("replayBoundRepeats", out JsonElement repeats) ? Series(repeats) : null,
            UnmovedTimeline = root.TryGetProperty("unmovedTimeline", out JsonElement unmoved) ? Series(unmoved) : null,
            RehomeFaults = root.TryGetProperty("rehomeFaults", out JsonElement faults) ? faults.GetInt64() : 0,
            Lag = root.TryGetProperty("schedulerLag", out JsonElement lag)
                ? (lag.GetProperty("originTicks").GetInt64(), lag.GetProperty("limitMs").GetDouble(),
                    [.. lag.GetProperty("samples").EnumerateArray().Select(static v => v.GetInt64())],
                    [.. lag.GetProperty("over").EnumerateArray().Select(static v => v.GetInt64())],
                    lag.TryGetProperty("maxUs", out JsonElement max) ? [.. max.EnumerateArray().Select(static v => v.GetInt64())] : null)
                : null,
        };
    }

    private static Dictionary<string, long[]> Series(JsonElement element)
    {
        var paths = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (JsonProperty series in element.EnumerateObject())
        {
            if (series.Value.ValueKind == JsonValueKind.Array)
            {
                paths[series.Name] = [.. series.Value.EnumerateArray().Select(static v => v.GetInt64())];
            }
        }

        return paths;
    }
}

/// <summary>Latencies in milliseconds with their count, p50, p99 and maximum (nearest rank).</summary>
internal sealed class Latencies
{
    private readonly List<double> _values = [];

    public int Count => _values.Count;

    public void Add(double ms) => _values.Add(ms);

    public double Max => _values.Count == 0 ? double.NaN : _values.Max();

    public double Percentile(double p)
    {
        if (_values.Count == 0)
        {
            return double.NaN;
        }

        List<double> sorted = [.. _values.Order()];
        int rank = (int)Math.Ceiling(p / 100 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
    }

    public int Above(double limit) => _values.Count(v => v > limit);

    public void Write(Utf8JsonWriter json, string name)
    {
        json.WriteStartObject(name);
        json.WriteNumber("count", Count);
        if (Count > 0)
        {
            json.WriteNumber("p50", Math.Round(Percentile(50), 1));
            json.WriteNumber("p99", Math.Round(Percentile(99), 1));
            json.WriteNumber("max", Math.Round(Max, 1));
        }

        json.WriteEndObject();
    }
}

/// <summary>The reconnect side of one kill for one client process: §1.3 item 4's per-client rules from the events file.</summary>
internal sealed class KillClients
{
    public int Affected { get; set; }

    /// <summary>The affected clients' ordinals (the affected set of the kill).</summary>
    public HashSet<long> Ordinals { get; } = [];

    /// <summary>t_kill → Welcome.</summary>
    public Latencies Welcome { get; } = new();

    /// <summary>t_kill → <c>ReplayComplete</c>, for reconnects whose Hello carried a resume set.</summary>
    public Latencies Replay { get; } = new();

    /// <summary>t_kill → reconnected: Welcome, or <c>ReplayComplete</c> when the Hello carried a resume set (the 5 s rule).</summary>
    public Latencies Reconnect { get; } = new();

    /// <summary>t_kill → last byte of the first <c>/sync</c> after the reconnect (the 15 s rule).</summary>
    public Latencies Sync { get; } = new();

    public int MissingWelcome { get; set; }

    public int MissingReplay { get; set; }

    public int MissingSync { get; set; }

    public void Collect(EventsFile events, KillRecord kill)
    {
        double ms = 1000.0 / Stopwatch.Frequency;
        foreach (EventsClient client in events.Clients)
        {
            List<Connection> connections = client.Connections;
            int at = connections.FindIndex(c => c.Endpoint == kill.Node && c.Welcome <= kill.Kill.Ticks && (c.Close == 0 || c.Close >= kill.Kill.Ticks));
            if (at < 0)
            {
                continue;
            }

            Affected++;
            Ordinals.Add(client.Ordinal);
            int next = connections.FindIndex(at + 1, c => c.Welcome > kill.Kill.Ticks);
            if (next < 0)
            {
                MissingWelcome++;
                MissingSync++;
                continue;
            }

            Connection again = connections[next];
            double welcome = (again.Welcome - kill.Kill.Ticks) * ms;
            Welcome.Add(welcome);
            if (again.Resume > 0)
            {
                if (again.Replay == 0)
                {
                    MissingReplay++;
                }
                else
                {
                    double replay = (again.Replay - kill.Kill.Ticks) * ms;
                    Replay.Add(replay);
                    Reconnect.Add(replay);
                }
            }
            else
            {
                Reconnect.Add(welcome);
            }

            if (again.Sync == 0 || again.SyncStatus != 200)
            {
                MissingSync++;
            }
            else
            {
                Sync.Add((again.Sync - kill.Kill.Ticks) * ms);
            }
        }
    }

    public void Write(Utf8JsonWriter json, string name)
    {
        json.WriteStartObject(name);
        json.WriteNumber("affected", Affected);
        Reconnect.Write(json, "reconnectMs");
        Welcome.Write(json, "welcomeMs");
        Replay.Write(json, "replayCompleteMs");
        Sync.Write(json, "syncMs");
        json.WriteNumber("missingWelcome", MissingWelcome);
        json.WriteNumber("missingReplayComplete", MissingReplay);
        json.WriteNumber("missingSync", MissingSync);
        json.WriteEndObject();
    }
}

/// <summary>The clients of one rehome interval for one client process: who moved, and how long each took.</summary>
internal sealed class RehomeClients
{
    public HashSet<long> Ordinals { get; } = [];

    /// <summary>Graceful close → reconnected (Welcome, or <c>ReplayComplete</c> with a resume set).</summary>
    public Latencies Reconnect { get; } = new();

    /// <summary>Graceful close → last byte of the first <c>/sync</c> after the reconnect.</summary>
    public Latencies Sync { get; } = new();

    public int NotBack { get; set; }

    /// <summary>Rehomed clients whose next connection carried a resume set and never got <c>ReplayComplete</c>.</summary>
    public int MissingReplay { get; set; }

    /// <summary>Rehomed clients whose next connection has no successful <c>/sync</c>.</summary>
    public int MissingSync { get; set; }

    public void Collect(EventsFile events, long from, long to)
    {
        double ms = 1000.0 / Stopwatch.Frequency;
        foreach (EventsClient client in events.Clients)
        {
            List<Connection> connections = client.Connections;
            for (int i = 0; i < connections.Count; i++)
            {
                Connection c = connections[i];
                if (c.CloseKind != events.Rehome || c.Close < from || c.Close > to)
                {
                    continue;
                }

                Ordinals.Add(client.Ordinal);
                if (i + 1 >= connections.Count)
                {
                    NotBack++;
                    continue;
                }

                // A rehomed client is a reconnecting client (lead decision R6): measured from its own close.
                Connection again = connections[i + 1];
                if (again.Resume > 0 && again.Replay == 0)
                {
                    MissingReplay++;
                }
                else
                {
                    Reconnect.Add(((again.Resume > 0 ? again.Replay : again.Welcome) - c.Close) * ms);
                }

                if (again.Sync != 0 && again.SyncStatus == 200)
                {
                    Sync.Add((again.Sync - c.Close) * ms);
                }
                else
                {
                    MissingSync++;
                }
            }
        }
    }

    public void Write(Utf8JsonWriter json, string name)
    {
        json.WriteStartObject(name);
        json.WriteNumber("rehomed", Ordinals.Count);
        json.WriteNumber("notBack", NotBack);
        Reconnect.Write(json, "reconnectMs");
        Sync.Write(json, "syncMs");
        json.WriteNumber("missingReplayComplete", MissingReplay);
        json.WriteNumber("missingSync", MissingSync);
        json.WriteEndObject();
    }
}

/// <summary>A kill or rehome interval with its affected clients per client process (role, ordinal).</summary>
internal sealed record Interval(string Kind, int Number, long From, long To, int Node, HashSet<(string Role, long Ordinal)> Affected)
{
    public bool Contains(long ticks) => ticks >= From && ticks <= To;

    public bool Overlaps(long start, long end) => start < To && end > From;

    public string Name => $"{Kind} {Number}";
}

/// <summary>
/// The generator's checks in the chaos verdict (lead decisions 2 and 3): what happened outside every kill and rehome
/// interval, and the counts inside each.
/// </summary>
internal sealed class IntervalChecks
{
    public Dictionary<string, (long Errors, long Timeouts, long WireDuplicates, long SyncFailures, long RateLimited)> Inside { get; } = new(StringComparer.Ordinal);

    public long ErrorsOutside { get; private set; }

    public long TimeoutsOutside { get; private set; }

    /// <summary>
    /// Sends answered <c>RATE_LIMITED</c> outside every interval, placed like the other send failures: they fail the run
    /// (lead decision 4 of the fourth block of 2026-11-30, <see cref="RateLimitRule"/>). The ones inside are counted per
    /// interval and not judged (decision 3 of the second block).
    /// </summary>
    public long RateLimitedOutside { get; private set; }

    /// <summary>Sends answered <c>RATE_LIMITED</c> the events files hold, per client process role, inside or outside.</summary>
    public Dictionary<string, long> RateLimitedPlaced { get; } = new(StringComparer.Ordinal);

    public long WireDuplicatesOutside { get; private set; }

    /// <summary>
    /// The allowed repeats at or below a connection's replay bound (P34), per kill or rehome interval and outside every
    /// interval, by arrival bucket like the wire duplicates. Reported, never judged (m5-replay-duplicates' decision 2;
    /// m5-measure-load). Null when no events file carried them.
    /// </summary>
    public Dictionary<string, long> ReplayBoundRepeatsInside { get; } = new(StringComparer.Ordinal);

    public long? ReplayBoundRepeatsOutside { get; private set; }

    /// <summary>
    /// <c>ResyncRequired</c>s outside every interval (P14 (c), decision 3 of the fifth block of 2026-11-30): they fail the
    /// run. Scope like a recovery <c>/sync</c>: a kill interval excuses every client by time, a rehome interval only the
    /// clients it moved.
    /// </summary>
    public long ResyncOutside { get; private set; }

    /// <summary>The ones outside, as (role, ordinal, tick, conversations) for the report; at most 200 kept.</summary>
    public List<(string Role, long Ordinal, long At, int Conversations)> ResyncOutsideList { get; } = [];

    /// <summary><c>ResyncRequired</c>s inside each interval (counted, not judged).</summary>
    public Dictionary<string, long> ResyncInside { get; } = new(StringComparer.Ordinal);

    /// <summary><c>ResyncRequired</c>s the events files hold, per client process role.</summary>
    public Dictionary<string, long> ResyncPlaced { get; } = new(StringComparer.Ordinal);

    public long SyncFailuresOutside { get; private set; }

    /// <summary>Recovery <c>/sync</c> failures of rehomed clients inside their rehome interval: nothing was killed (lead decision R6).</summary>
    public long SyncFailuresRehomed { get; private set; }

    /// <summary>
    /// The interval a failed send belongs to. A kill interval: its intended time is inside it, or it was unanswered
    /// when the kill came and was sent on the killed node (a kill touches every node: time scope). A rehome interval
    /// excuses only its own clients, the ones it moved (lead decision R3): intended inside it, or unanswered when it
    /// began, and sent by one of them.
    /// </summary>
    public static Interval? Of(IReadOnlyList<Interval> intervals, string role, long ordinal, SendFailure failure) =>
        intervals.FirstOrDefault(i => i.Contains(failure.Intended) && (i.Kind == "kill" || i.Affected.Contains((role, ordinal))))
        ?? intervals.FirstOrDefault(i => failure.Intended < i.From && failure.Resolved >= i.From
            && (i.Kind == "kill" ? failure.Endpoint == i.Node : i.Affected.Contains((role, ordinal))));

    public static IntervalChecks Evaluate(IReadOnlyList<EventsFile> files, IReadOnlyList<Interval> intervals, long settle)
    {
        var result = new IntervalChecks();
        foreach (Interval interval in intervals)
        {
            result.Inside[interval.Name] = (0, 0, 0, 0, 0);
        }

        void AddInside(Interval interval, long errors = 0, long timeouts = 0, long duplicates = 0, long syncs = 0, long rateLimited = 0)
        {
            (long e, long t, long d, long s, long r) = result.Inside[interval.Name];
            result.Inside[interval.Name] = (e + errors, t + timeouts, d + duplicates, s + syncs, r + rateLimited);
        }

        List<ResyncWindow> windows = [.. intervals.Select(static i => new ResyncWindow(i.Name, i.Kind == "kill", i.From, i.To, i.Affected))];
        foreach (EventsFile file in files)
        {
            foreach (EventsClient client in file.Clients)
            {
                foreach (SendFailure failure in client.SendFailures)
                {
                    // RATE_LIMITED (kind 2) is placed with the same scope as the other failures: inside a kill interval
                    // for any client, inside a rehome interval for the clients it moved. Inside it is counted, not
                    // judged (lead decision 3 of the second block of 2026-11-30); outside it fails the run (decision 4 of
                    // the fourth block).
                    Interval? interval = Of(intervals, file.Role, client.Ordinal, failure);
                    if (failure.Kind == 2)
                    {
                        result.RateLimitedPlaced[file.Role] = result.RateLimitedPlaced.GetValueOrDefault(file.Role) + 1;
                        if (interval is not null)
                        {
                            AddInside(interval, rateLimited: 1);
                        }
                        else
                        {
                            result.RateLimitedOutside++;
                        }

                        continue;
                    }

                    if (interval is not null)
                    {
                        AddInside(interval, errors: failure.Kind == 0 ? 1 : 0, timeouts: failure.Kind == 1 ? 1 : 0);
                    }
                    else if (failure.Kind == 0)
                    {
                        result.ErrorsOutside++;
                    }
                    else
                    {
                        result.TimeoutsOutside++;
                    }
                }

                foreach (ResyncEvent resync in client.Resyncs)
                {
                    result.ResyncPlaced[file.Role] = result.ResyncPlaced.GetValueOrDefault(file.Role) + 1;
                    if (ResyncRule.Of(windows, file.Role, client.Ordinal, resync.At) is { } window)
                    {
                        result.ResyncInside[window.Name] = result.ResyncInside.GetValueOrDefault(window.Name) + 1;
                    }
                    else
                    {
                        result.ResyncOutside++;
                        if (result.ResyncOutsideList.Count < 200)
                        {
                            result.ResyncOutsideList.Add((file.Role, client.Ordinal, resync.At, resync.Conversations));
                        }
                    }
                }

                // A recovery /sync failure is excused only for a client of the kill interval it happened in; a
                // rehomed client's is reported with its rehome and fails the run (nothing was killed, decision R6).
                foreach (SyncFailure failure in client.SyncFailures)
                {
                    if (intervals.FirstOrDefault(i => i.Contains(failure.At) && i.Affected.Contains((file.Role, client.Ordinal))) is { } interval)
                    {
                        AddInside(interval, syncs: 1);
                        if (interval.Kind == "rehome")
                        {
                            result.SyncFailuresRehomed++;
                        }
                    }
                    else
                    {
                        result.SyncFailuresOutside++;
                    }
                }
            }

            // Wire duplicates by arrival bucket, from the traffic start to the steady end plus settle.
            long bucket = file.BucketTicks;
            int buckets = file.WireDuplicates.Values.Select(static v => v.Length).DefaultIfEmpty(0).Max();
            for (int b = 0; b < buckets; b++)
            {
                long start = file.TimelineOrigin + (b * bucket);
                long end = start + bucket;
                long n = file.WireDuplicates.Values.Sum(v => b < v.Length ? v[b] : 0);
                if (n == 0)
                {
                    continue;
                }

                if (intervals.FirstOrDefault(i => i.Overlaps(start, end)) is { } interval)
                {
                    AddInside(interval, duplicates: n);
                }
                else if (end > file.TrafficStart && start < file.SteadyEnd + settle)
                {
                    result.WireDuplicatesOutside += n;
                }
            }

            if (file.ReplayBoundRepeats is { } repeats)
            {
                result.ReplayBoundRepeatsOutside ??= 0;
                int repeatBuckets = repeats.Values.Select(static v => v.Length).DefaultIfEmpty(0).Max();
                for (int b = 0; b < repeatBuckets; b++)
                {
                    long start = file.TimelineOrigin + (b * bucket);
                    long end = start + bucket;
                    long n = repeats.Values.Sum(v => b < v.Length ? v[b] : 0);
                    if (n == 0)
                    {
                        continue;
                    }

                    if (intervals.FirstOrDefault(i => i.Overlaps(start, end)) is { } interval)
                    {
                        result.ReplayBoundRepeatsInside[interval.Name] = result.ReplayBoundRepeatsInside.GetValueOrDefault(interval.Name) + n;
                    }
                    else if (end > file.TrafficStart && start < file.SteadyEnd + settle)
                    {
                        result.ReplayBoundRepeatsOutside += n;
                    }
                }
            }
        }

        return result;
    }
}

/// <summary>
/// Where a client process's scheduler lag went over the saturation limit, and how large it got: steady-state samples in
/// buckets that touch a kill or rehome interval and in the others. Reported, not judged (lead decision 2 of 2026-11-30,
/// (a)); the generator's stops are judged by <see cref="GeneratorStops"/>.
/// </summary>
internal static class LagSplit
{
    public static void Write(Utf8JsonWriter json, EventsFile file, IReadOnlyList<(long From, long To)> intervals)
    {
        if (file.Lag is not { } lag)
        {
            return;
        }

        long bucket = file.BucketTicks;
        long inSamples = 0, inOver = 0, outSamples = 0, outOver = 0, inMax = 0, outMax = 0;
        for (int b = 0; b < lag.Samples.Length; b++)
        {
            long start = lag.Origin + (b * bucket);
            long end = start + bucket;
            if (end <= file.SteadyStart || start >= file.SteadyEnd)
            {
                continue;
            }

            long max = lag.MaxUs is { } m && b < m.Length ? m[b] : 0;
            if (intervals.Any(w => start < w.To && end > w.From))
            {
                inSamples += lag.Samples[b];
                inOver += b < lag.Over.Length ? lag.Over[b] : 0;
                inMax = Math.Max(inMax, max);
            }
            else
            {
                outSamples += lag.Samples[b];
                outOver += b < lag.Over.Length ? lag.Over[b] : 0;
                outMax = Math.Max(outMax, max);
            }
        }

        json.WriteStartObject(file.Role);
        json.WriteNumber("limitMs", lag.LimitMs);
        json.WriteStartObject("insideIntervals");
        json.WriteNumber("samples", inSamples);
        json.WriteNumber("overLimit", inOver);
        json.WriteNumber("shareOverLimit", inSamples == 0 ? 0 : Math.Round(inOver / (double)inSamples, 6));
        WriteLargest(json, lag.MaxUs is not null, inMax);
        json.WriteEndObject();
        json.WriteStartObject("outsideIntervals");
        json.WriteNumber("samples", outSamples);
        json.WriteNumber("overLimit", outOver);
        json.WriteNumber("shareOverLimit", outSamples == 0 ? 0 : Math.Round(outOver / (double)outSamples, 6));
        WriteLargest(json, lag.MaxUs is not null, outMax);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteLargest(Utf8JsonWriter json, bool known, long maxUs)
    {
        if (known)
        {
            json.WriteNumber("largestMs", Math.Round(maxUs / 1000.0, 3));
        }
        else
        {
            json.WriteNull("largestMs");
        }
    }
}

/// <summary>
/// The generator's stops (lead decision 2 of 2026-11-30): in chaos the generator's saturation is not judged, its stop
/// is. (b) A steady second that touches no kill or rehome interval and whose largest scheduler lag is 1 s or more makes
/// the run invalid. (c) A bound exceeded inside an interval fails the run, unless the client process that measured it
/// lagged, somewhere in that interval, at least as much as the bound was exceeded by: then the run is invalid. Each
/// process is judged on its own lag. A file without the per-bucket largest lag (written before it existed) is judged
/// on the process's steady-state maximum from its report, an upper bound of every second's largest: the rule holds
/// when that maximum is below the number it is compared with, and the run is invalid (cannot be told) otherwise.
/// </summary>
internal sealed class GeneratorStops
{
    public const double StopMs = 1_000;

    private readonly EventsFile _file;
    private readonly double _steadyMaxMs;

    public GeneratorStops(EventsFile file, double steadyMaxMs)
    {
        _file = file;
        _steadyMaxMs = steadyMaxMs;
    }

    public string Role => _file.Role;

    /// <summary>The events file has the largest lag per 100 ms bucket; otherwise every answer is the steady maximum.</summary>
    public bool PerBucket => _file.Lag is { MaxUs: not null };

    public double SteadyMaxMs => _steadyMaxMs;

    /// <summary>The largest lag (ms) of the buckets of intended time that overlap [from, to] in the steady window.</summary>
    public double LargestIn(long from, long to)
    {
        if (_file.Lag is not { MaxUs: { } max } lag)
        {
            return _steadyMaxMs;
        }

        long bucket = _file.BucketTicks;
        long largest = 0;
        for (int b = 0; b < max.Length; b++)
        {
            long start = lag.Origin + (b * bucket);
            long end = start + bucket;
            if (end <= _file.SteadyStart || start >= _file.SteadyEnd || end <= from || start > to)
            {
                continue;
            }

            largest = Math.Max(largest, max[b]);
        }

        return largest / 1000.0;
    }

    /// <summary>
    /// The steady seconds (counted from the steady start) that touch no interval and whose largest lag is at or over
    /// <see cref="StopMs"/>, with that lag; with no per-bucket file, one entry (second -1) when the steady maximum is.
    /// </summary>
    public List<(int Second, double LargestMs)> StopsOutside(IReadOnlyList<(long From, long To)> intervals)
    {
        var stops = new List<(int, double)>();
        if (_file.Lag is not { MaxUs: { } max } lag)
        {
            if (_steadyMaxMs >= StopMs)
            {
                stops.Add((-1, _steadyMaxMs));
            }

            return stops;
        }

        long second = Stopwatch.Frequency;
        long bucket = _file.BucketTicks;
        for (long from = _file.SteadyStart; from < _file.SteadyEnd; from += second)
        {
            long to = Math.Min(from + second, _file.SteadyEnd);
            if (intervals.Any(w => from < w.To && to > w.From))
            {
                continue;
            }

            long largest = 0;
            for (long b = Math.Max(0, (from - lag.Origin) / bucket); b < max.Length && lag.Origin + (b * bucket) < to; b++)
            {
                if (lag.Origin + (b * bucket) >= from)
                {
                    largest = Math.Max(largest, max[b]);
                }
            }

            if (largest / 1000.0 >= StopMs)
            {
                stops.Add(((int)((from - _file.SteadyStart) / second), largest / 1000.0));
            }
        }

        return stops;
    }
}

/// <summary>One bound exceeded inside an interval, with the measuring process's largest lag there (decision 2 (c)).</summary>
internal sealed record Exceedance(string Interval, string Process, string Bound, double OvershootMs, double LargestLagMs, bool LagFromSteadyMaximum, bool WithMissing)
{
    /// <summary>The process lagged at least as much as the bound was exceeded by: the exceedance cannot be told from a generator stop.</summary>
    public bool LagCovers => LargestLagMs >= OvershootMs;

    /// <summary>A missing Welcome, ReplayComplete or /sync of the same clients fails the run whatever the lag.</summary>
    public bool Invalid => LagCovers && !WithMissing;
}

/// <summary>
/// Liveness outside the kill windows (§1.3 item 4): the first-arrival timelines summed over the client processes.
/// Inside a rehome interval only the moved clients are excused (lead decision R3): there the timeline of the clients
/// the rehome was not moving counts.
/// </summary>
internal sealed class Liveness
{
    public long Total { get; private set; }

    public long CatchUp { get; private set; }

    public long Http { get; private set; }

    public long GapFill { get; private set; }

    public double Seconds { get; private set; }

    /// <summary>Of <see cref="Seconds"/>, the part inside rehome intervals (judged on the unmoved clients).</summary>
    public double RehomeSeconds { get; private set; }

    /// <summary>Of the counts, the part inside rehome intervals.</summary>
    public long RehomeTotal { get; private set; }

    public long RehomeCatchUp { get; private set; }

    public long RehomeHttp { get; private set; }

    public long RehomeGapFill { get; private set; }

    public double GapFillShare => Total == 0 ? 0 : GapFill / (double)Total;

    /// <summary>
    /// Counts, per client process, the buckets of its steady state (plus <paramref name="settle"/>: a steady message may
    /// arrive after the window) that touch no kill window; a bucket that touches a rehome window counts the unmoved
    /// clients' arrivals only (skipped when the file has no such timeline). Warm-up is outside, as for every number.
    /// </summary>
    public static Liveness Outside(IReadOnlyList<EventsFile> files, IReadOnlyList<(long From, long To)> kills, IReadOnlyList<(long From, long To)> rehomes, long settle)
    {
        var result = new Liveness();
        foreach (EventsFile file in files)
        {
            long from = file.SteadyStart;
            long to = file.SteadyEnd + settle;
            long bucket = file.BucketTicks;
            int buckets = file.Timeline.Values.Select(static v => v.Length).DefaultIfEmpty(0).Max();
            double seconds = 0;
            double rehomeSeconds = 0;
            for (int b = 0; b < buckets; b++)
            {
                long start = file.TimelineOrigin + (b * bucket);
                long end = start + bucket;
                if (start < from || end > to || kills.Any(w => start < w.To && end > w.From))
                {
                    continue;
                }

                bool inRehome = rehomes.Any(w => start < w.To && end > w.From);
                Dictionary<string, long[]>? series = inRehome ? file.UnmovedTimeline : file.Timeline;
                if (series is null)
                {
                    continue;
                }

                seconds += file.BucketMs / 1000.0;
                if (inRehome)
                {
                    rehomeSeconds += file.BucketMs / 1000.0;
                }

                foreach ((string path, long[] counts) in series)
                {
                    if (b >= counts.Length)
                    {
                        continue;
                    }

                    long n = counts[b];
                    result.Total += n;
                    result.RehomeTotal += inRehome ? n : 0;
                    switch (path)
                    {
                        case "catchUp":
                            result.CatchUp += n;
                            result.RehomeCatchUp += inRehome ? n : 0;
                            break;
                        case "http":
                            result.Http += n;
                            result.RehomeHttp += inRehome ? n : 0;
                            break;
                        case "gapFill":
                            result.GapFill += n;
                            result.RehomeGapFill += inRehome ? n : 0;
                            break;
                        default:
                            break;
                    }
                }
            }

            result.Seconds = Math.Max(result.Seconds, seconds);
            result.RehomeSeconds = Math.Max(result.RehomeSeconds, rehomeSeconds);
        }

        return result;
    }
}
