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
    public const string EventsFormat = "yanki-wsload-events/1";
    public const string StatusFormat = "yanki-wsload-status/1";

    /// <summary>
    /// The events file, written at the end: every welcomed connection of every client as
    /// <c>[endpoint, welcome, close, closeKind, resume, replayComplete, recoverySync, recoverySyncStatus, recovered]</c>
    /// and the first-arrival timeline by path.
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
            json.WriteEndObject();
            json.Flush();
        }

        json.WriteEndArray();

        ArrivalTimeline timeline = metrics.Timeline;
        json.WriteStartObject("timeline");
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
        int endpoints = options.Endpoints.Count;
        var connected = new int[endpoints];
        var senders = new int[endpoints];
        int welcomed = 0;
        int reconnecting = 0;
        int recovering = 0;
        foreach (VirtualClient client in clients)
        {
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
