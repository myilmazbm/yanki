using System.Diagnostics;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>
/// The two files the chaos driver reads (docs/load-tools.md, "Kaos sürücüsü"). Times are Stopwatch ticks (QPC on
/// Windows), comparable across processes of one host, with the frequency and one (ticks, UTC) pair to convert.
/// Ordinals and endpoint indexes only: no token, user name, host or address.
/// </summary>
internal static class RunEvents
{
    public const string EventsFormat = "yanki-wsload-events/2";
    public const string StatusFormat = "yanki-wsload-status/1";
    public const string ControlFormat = "yanki-wsload-control/1";

    /// <summary>A rehome request of the control file: its number (increasing) and the interval it is spread over.</summary>
    internal readonly record struct ControlRequest(int Rehome, double SpreadMs);

    /// <summary>The control file's request, or null while the file is missing, being replaced or not a control file.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A control file that is being replaced or half written is read again on the next tick.")]
    public static ControlRequest? ReadControl(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument document = JsonDocument.Parse(stream);
            JsonElement root = document.RootElement;
            return root.GetProperty("format").GetString() == ControlFormat
                ? new ControlRequest(root.GetProperty("rehome").GetInt32(), Math.Max(0, root.GetProperty("spreadMs").GetDouble()))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The events file, written at the end: every welcomed connection of every client as
    /// <c>[endpoint, welcome, close, closeKind, resume, replayComplete, recoverySync, recoverySyncStatus, recovered]</c>,
    /// per client its failed sends (<c>s</c>: <c>[intended, resolved, endpoint, kind]</c>, kind 0 error, 1 timeout,
    /// 2 rate limited) and failed recovery <c>/sync</c>s (<c>f</c>: <c>[at, status, kind]</c>, kind 0 reconnect,
    /// 1 ResyncRequired), every <c>ResyncRequired</c> received (<c>r</c>: <c>[at, endpoint, conversations]</c>, 0
    /// conversations for a full one; P14 (b)), the first-arrival timeline by path and the wire duplicates by path in the same buckets
    /// (the allowed repeats at or below a replay bound apart, as <c>replayBoundRepeats</c>), and the
    /// scheduler lag per bucket of intended time (samples, over the limit, largest in microseconds).
    /// </summary>
    public static void WriteEvents(LoadOptions options, RunMetrics metrics, RunContext context, IReadOnlyList<VirtualClient> clients, Stream destination)
    {
        using var json = new Utf8JsonWriter(destination);
        json.WriteStartObject();
        json.WriteString("format", EventsFormat);
        json.WriteString("runId", metrics.RunId);
        json.WriteNumber("frequency", Stopwatch.Frequency);
        json.WriteNumber("startedTicks", metrics.StartedTicks);
        json.WriteString("startedUtc", metrics.StartedUtc);
        json.WriteNumber("endpoints", options.Endpoints.Count);
        json.WriteNumber("trafficStartTicks", metrics.TrafficStartTicks);
        json.WriteNumber("steadyStartTicks", metrics.SteadyStart);
        json.WriteNumber("steadyEndTicks", metrics.SteadyEnd);
        json.WriteStartArray("closeKinds");
        foreach (string name in Enum.GetNames<VirtualClient.CloseKind>())
        {
            json.WriteStringValue(name);
        }

        json.WriteEndArray();
        json.WriteStartArray("fanoutSenders");
        foreach (VirtualClient sender in context.FanoutSenders)
        {
            json.WriteNumberValue(sender.Ordinal);
        }

        json.WriteEndArray();

        json.WriteStartArray("clients");
        foreach (VirtualClient client in clients)
        {
            json.WriteStartObject();
            json.WriteNumber("o", client.Ordinal);
            json.WriteStartArray("c");
            foreach (VirtualClient.ConnectionRecord c in client.Connections)
            {
                json.WriteStartArray();
                json.WriteNumberValue(c.Endpoint);
                json.WriteNumberValue(c.Welcome);
                json.WriteNumberValue(c.Close);
                json.WriteNumberValue(c.CloseKind);
                json.WriteNumberValue(c.Resume);
                json.WriteNumberValue(c.Replay);
                json.WriteNumberValue(c.Sync);
                json.WriteNumberValue(c.SyncStatus);
                json.WriteNumberValue(c.RecoveredAt);
                json.WriteEndArray();
            }

            json.WriteEndArray();
            List<(long Intended, long Resolved, int Endpoint, int Kind)> sends = client.SendFailures;
            if (sends.Count > 0)
            {
                json.WriteStartArray("s");
                foreach ((long intended, long resolved, int endpoint, int kind) in sends)
                {
                    json.WriteStartArray();
                    json.WriteNumberValue(intended);
                    json.WriteNumberValue(resolved);
                    json.WriteNumberValue(endpoint);
                    json.WriteNumberValue(kind);
                    json.WriteEndArray();
                }

                json.WriteEndArray();
            }

            List<(long At, int Status, int Kind)> syncs = client.SyncFailures;
            if (syncs.Count > 0)
            {
                json.WriteStartArray("f");
                foreach ((long at, int status, int kind) in syncs)
                {
                    json.WriteStartArray();
                    json.WriteNumberValue(at);
                    json.WriteNumberValue(status);
                    json.WriteNumberValue(kind);
                    json.WriteEndArray();
                }

                json.WriteEndArray();
            }

            List<(long At, int Endpoint, int Conversations)> resyncs = client.Resyncs;
            if (resyncs.Count > 0)
            {
                json.WriteStartArray("r");
                foreach ((long at, int endpoint, int conversations) in resyncs)
                {
                    json.WriteStartArray();
                    json.WriteNumberValue(at);
                    json.WriteNumberValue(endpoint);
                    json.WriteNumberValue(conversations);
                    json.WriteEndArray();
                }

                json.WriteEndArray();
            }

            json.WriteEndObject();
            json.Flush();
        }

        json.WriteEndArray();
        WriteTimeline(json, "timeline", metrics.Timeline);
        WriteTimeline(json, "wireDuplicates", metrics.WireDuplicates);
        WriteTimeline(json, "replayBoundRepeats", metrics.ReplayBoundRepeatTimeline);
        WriteTimeline(json, "unmovedTimeline", metrics.UnmovedTimeline);
        json.WriteNumber("rehomeFaults", Interlocked.Read(ref metrics.RehomeFaults));
        if (metrics.LagTimeline is { } lag)
        {
            int used = 0;
            for (int i = lag.Samples.Length - 1; i >= 0; i--)
            {
                if (Interlocked.Read(ref lag.Samples[i]) != 0)
                {
                    used = i + 1;
                    break;
                }
            }

            json.WriteStartObject("schedulerLag");
            json.WriteNumber("bucketMs", ArrivalTimeline.BucketMs);
            json.WriteNumber("originTicks", lag.Origin);
            json.WriteNumber("limitMs", lag.LimitMs);
            json.WriteStartArray("samples");
            for (int i = 0; i < used; i++)
            {
                json.WriteNumberValue(Interlocked.Read(ref lag.Samples[i]));
            }

            json.WriteEndArray();
            json.WriteStartArray("over");
            for (int i = 0; i < used; i++)
            {
                json.WriteNumberValue(Interlocked.Read(ref lag.Over[i]));
            }

            json.WriteEndArray();

            // The largest lag of each bucket, in whole microseconds (lead decision 2 of 2026-11-30: a generator stop).
            json.WriteStartArray("maxUs");
            for (int i = 0; i < used; i++)
            {
                json.WriteNumberValue(Interlocked.Read(ref lag.Max[i]) * 1_000_000 / Stopwatch.Frequency);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndObject();
    }

    private static void WriteTimeline(Utf8JsonWriter json, string name, ArrivalTimeline timeline)
    {
        json.WriteStartObject(name);
        json.WriteNumber("bucketMs", ArrivalTimeline.BucketMs);
        json.WriteNumber("originTicks", timeline.Origin);
        int used = 0;
        foreach (long[] counts in timeline.Counts)
        {
            for (int i = counts.Length - 1; i >= used; i--)
            {
                if (Interlocked.Read(ref counts[i]) != 0)
                {
                    used = i + 1;
                    break;
                }
            }
        }

        for (int path = 0; path < DeliveryPaths.Count; path++)
        {
            json.WriteStartArray(DeliveryPaths.Names[path]);
            long[] counts = timeline.Counts[path];
            for (int i = 0; i < used; i++)
            {
                json.WriteNumberValue(Interlocked.Read(ref counts[i]));
            }

            json.WriteEndArray();
        }

        json.WriteEndObject();
    }

    /// <summary>Rewrites the status file every 500 ms until cancelled, and once more at the end.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A status file that cannot be written (a reader holds it) is skipped; the next tick writes it.")]
    public static async Task StatusLoopAsync(string path, LoadOptions options, RunMetrics metrics, RunContext context, Func<VirtualClient[]> clients, Func<string> phase, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            do
            {
                try
                {
                    WriteStatus(path, options, metrics, context, clients(), phase());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Next tick.
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // Run over.
        }
    }

    public static void WriteStatus(string path, LoadOptions options, RunMetrics metrics, RunContext context, VirtualClient[] clients, string phase)
    {
        // The request number first: ControlAsync publishes it only after every client of that request is marked
        // rehoming, so the counts below are complete for it (read the other way round, a pass running ahead of the
        // control loop could show request k with none of its clients rehoming yet).
        int rehomeSeq = Volatile.Read(ref metrics.RehomeSeq);
        int endpoints = options.Endpoints.Count;
        var connected = new int[endpoints];
        var senders = new int[endpoints];
        int welcomed = 0;
        int reconnecting = 0;
        int recovering = 0;
        int rehoming = 0;
        int rehomeUnclosed = 0;
        foreach (VirtualClient client in clients)
        {
            if (client.Rehoming)
            {
                rehoming++;
            }

            if (client.RehomeUnclosed)
            {
                rehomeUnclosed++;
            }

            if (client.Welcomed)
            {
                welcomed++;
                connected[Math.Clamp(client.Endpoint, 0, endpoints - 1)]++;
            }

            if (client.ReconnectPending)
            {
                reconnecting++;
            }

            if (client.Recovering)
            {
                recovering++;
            }
        }

        foreach (VirtualClient sender in context.FanoutSenders)
        {
            if (sender.Welcomed)
            {
                senders[Math.Clamp(sender.Endpoint, 0, endpoints - 1)]++;
            }
        }

        string temporary = path + ".tmp";
        using (FileStream file = File.Create(temporary))
        using (var json = new Utf8JsonWriter(file))
        {
            json.WriteStartObject();
            json.WriteString("format", StatusFormat);
            json.WriteString("runId", metrics.RunId);
            json.WriteNumber("ticks", Stopwatch.GetTimestamp());
            json.WriteString("phase", phase);
            json.WriteNumber("steadyStartTicks", metrics.SteadyStart == long.MaxValue ? 0 : metrics.SteadyStart);
            json.WriteNumber("steadyEndTicks", metrics.SteadyEnd == long.MaxValue ? 0 : metrics.SteadyEnd);
            json.WriteNumber("users", clients.Length);
            json.WriteNumber("welcomed", welcomed);
            json.WriteNumber("reconnecting", reconnecting);
            json.WriteNumber("recovering", recovering);
            json.WriteNumber("rehoming", rehoming);
            json.WriteNumber("rehomeSeq", rehomeSeq);
            json.WriteNumber("rehomeUnclosed", rehomeUnclosed);
            json.WriteNumber("rehomeFaults", Interlocked.Read(ref metrics.RehomeFaults));
            WriteArray(json, "connectedByEndpoint", connected);
            WriteArray(json, "fanoutSendersByEndpoint", senders);
            json.WriteEndObject();
        }

        File.Move(temporary, path, overwrite: true);
    }

    private static void WriteArray(Utf8JsonWriter json, string name, int[] values)
    {
        json.WriteStartArray(name);
        foreach (int value in values)
        {
            json.WriteNumberValue(value);
        }

        json.WriteEndArray();
    }
}
