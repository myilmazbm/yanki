using System.Diagnostics;
using System.Text.Json;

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

    /// <summary>At least a third of the connected canaries and at least one hot-channel sender were on the node (§1.3 item 4).</summary>
    public bool PlacementMet => CanariesConnected == 0
        ? !CanariesInRun && HotSendersOnNode > 0
        : CanariesOnNode * 3 >= CanariesConnected && HotSendersOnNode > 0;

    public long WindowEnd(long fallback) => Recovered.Ticks != 0 ? Recovered.Ticks : fallback;
}

/// <summary>One welcomed connection from a <c>yanki-wsload-events/1</c> file.</summary>
internal readonly record struct Connection(int Endpoint, long Welcome, long Close, int CloseKind, int Resume, long Replay, long Sync, int SyncStatus, long Recovered);

/// <summary>A client process's events file (the generator's or the canaries').</summary>
internal sealed class EventsFile
{
    public const int Uncontrolled = 3;

    public required string Role { get; init; }

    public long TrafficStart { get; init; }

    public long SteadyStart { get; init; }

    public long SteadyEnd { get; init; }

    public required List<(long Ordinal, List<Connection> Connections)> Clients { get; init; }

    public long TimelineOrigin { get; init; }

    public int BucketMs { get; init; }

    /// <summary>Per path name, first arrivals per bucket.</summary>
    public required Dictionary<string, long[]> Timeline { get; init; }

    public static EventsFile Read(string path, string role)
    {
        using FileStream stream = File.OpenRead(path);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (root.GetProperty("format").GetString() != "yanki-wsload-events/1")
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} is not a yanki-wsload-events/1 file.");
        }

        var clients = new List<(long, List<Connection>)>();
        foreach (JsonElement client in root.GetProperty("clients").EnumerateArray())
        {
            var connections = new List<Connection>();
            foreach (JsonElement c in client.GetProperty("c").EnumerateArray())
            {
                connections.Add(new Connection(
                    c[0].GetInt32(), c[1].GetInt64(), c[2].GetInt64(), c[3].GetInt32(), c[4].GetInt32(), c[5].GetInt64(), c[6].GetInt64(), c[7].GetInt32(), c[8].GetInt64()));
            }

            clients.Add((client.GetProperty("o").GetInt64(), connections));
        }

        JsonElement timeline = root.GetProperty("timeline");
        var paths = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (JsonProperty series in timeline.EnumerateObject())
        {
            if (series.Value.ValueKind == JsonValueKind.Array)
            {
                paths[series.Name] = [.. series.Value.EnumerateArray().Select(static v => v.GetInt64())];
            }
        }

        return new EventsFile
        {
            Role = role,
            TrafficStart = root.GetProperty("trafficStartTicks").GetInt64(),
            SteadyStart = root.GetProperty("steadyStartTicks").GetInt64(),
            SteadyEnd = root.GetProperty("steadyEndTicks").GetInt64(),
            Clients = clients,
            TimelineOrigin = timeline.GetProperty("originTicks").GetInt64(),
            BucketMs = timeline.GetProperty("bucketMs").GetInt32(),
            Timeline = paths,
        };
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
        foreach ((_, List<Connection> connections) in events.Clients)
        {
            int at = connections.FindIndex(c => c.Endpoint == kill.Node && c.Welcome <= kill.Kill.Ticks && (c.Close == 0 || c.Close >= kill.Kill.Ticks));
            if (at < 0)
            {
                continue;
            }

            Affected++;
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

/// <summary>Liveness outside the kill windows (§1.3 item 4): the first-arrival timelines summed over the client processes.</summary>
internal sealed class Liveness
{
    public long Total { get; private set; }

    public long CatchUp { get; private set; }

    public long Http { get; private set; }

    public long GapFill { get; private set; }

    public double Seconds { get; private set; }

    public double GapFillShare => Total == 0 ? 0 : GapFill / (double)Total;

    /// <summary>
    /// Counts, per client process, the buckets of its steady state (plus <paramref name="settle"/>: a steady message may
    /// arrive after the window) that touch no window [t_kill, t_recovered]. Warm-up is outside, as for every number.
    /// </summary>
    public static Liveness Outside(IReadOnlyList<EventsFile> files, IReadOnlyList<(long From, long To)> windows, long settle)
    {
        var result = new Liveness();
        foreach (EventsFile file in files)
        {
            long from = file.SteadyStart;
            long to = file.SteadyEnd + settle;
            long bucket = Stopwatch.Frequency * file.BucketMs / 1000;
            int buckets = file.Timeline.Values.Select(static v => v.Length).DefaultIfEmpty(0).Max();
            double seconds = 0;
            for (int b = 0; b < buckets; b++)
            {
                long start = file.TimelineOrigin + (b * bucket);
                long end = start + bucket;
                if (start < from || end > to || windows.Any(w => start < w.To && end > w.From))
                {
                    continue;
                }

                seconds += file.BucketMs / 1000.0;
                foreach ((string path, long[] counts) in file.Timeline)
                {
                    if (b >= counts.Length)
                    {
                        continue;
                    }

                    long n = counts[b];
                    result.Total += n;
                    switch (path)
                    {
                        case "catchUp":
                            result.CatchUp += n;
                            break;
                        case "http":
                            result.Http += n;
                            break;
                        case "gapFill":
                            result.GapFill += n;
                            break;
                        default:
                            break;
                    }
                }
            }

            result.Seconds = Math.Max(result.Seconds, seconds);
        }

        return result;
    }
}
