using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using Xunit.Abstractions;
using Yanki.Core.Conversations;
using Yanki.Core.Diagnostics;
using Yanki.Core.Ids;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>
/// Fan-out to a conversation of a thousand members, in process (docs/m2-plan.md m2-hub-delivery, "süreç içi 1k
/// üyeli fan-out ölçümü"): encodes per event, allocation per event, and from publish to the socket write the
/// p99 over deliveries and the p99 of each event's slowest recipient. "before" is the M1 path (each connection
/// encodes the frame itself), "after" the hub (one shared encoding). Sends are paced open-loop at 200 msg/s,
/// the exit criterion's rate for a 1k-member channel.
/// </summary>
/// <remarks>
/// Asserts correctness only (every member got every event, one encoding per event); CI makes no timing claim
/// (section 6). Set <c>YANKI_MEASURE=1</c> for the recorded size (2,000 events, three runs each).
/// </remarks>
[Collection(DeliveryInstruments.Collection)]
public sealed class FanOutMeasurement(ITestOutputHelper output)
{
    private const int Members = 1_000;
    private const double RatePerSecond = 200;

    private static bool Measure => Environment.GetEnvironmentVariable("YANKI_MEASURE") == "1";

    [Fact]
    public async Task FanOutToAThousandMembers_EncodesOncePerEvent()
    {
        int events = Measure ? 2_000 : 100;
        int runs = Measure ? 3 : 1;
        for (int run = 0; run < runs; run++)
        {
            Result before = await RunAsync(events, viaHub: false);
            Result after = await RunAsync(events, viaHub: true);
            output.WriteLine($"run {run + 1}: before {before}");
            output.WriteLine($"run {run + 1}: after  {after}");

            Assert.Equal(events, after.Encodes);
        }
    }

    private static async Task<Result> RunAsync(int events, bool viaHub)
    {
        await using var kit = new DeliveryTestKit(o => o.OutboundQueueCapacity = 4_096);
        Guid conversation = UuidV7.Shared.Next();
        Guid[] users = [.. Enumerable.Range(0, Members).Select(_ => UuidV7.Shared.Next())];
        kit.Conversations.Set(DeliveryTestKit.Members(conversation, 1, users));
        var sockets = new StampingSocket[Members];
        var connections = new ClientConnection[Members];
        for (int i = 0; i < Members; i++)
        {
            sockets[i] = new StampingSocket(events);
            connections[i] = kit.ConnectLive(users[i], sockets[i]);
        }

        // Warm the member cache and the code paths outside the measured window.
        await kit.Cache.GetAsync(conversation, CancellationToken.None);
        ChatMessageRecord[] messages = [.. Enumerable.Range(1, events).Select(seq => DeliveryTestKit.Message(conversation, seq, users[0]))];
        long[] starts = new long[events];

        GC.Collect();
        GC.WaitForPendingFinalizers();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();
        double ticksPerEvent = Stopwatch.Frequency / RatePerSecond;
        for (int k = 0; k < events; k++)
        {
            long due = t0 + (long)(k * ticksPerEvent);
            while (Stopwatch.GetTimestamp() < due)
            {
                Thread.SpinWait(50);
            }

            starts[k] = Stopwatch.GetTimestamp();
            if (viaHub)
            {
                await kit.Delivery.PublishAsync(new MessageAppendedEvent(messages[k], 1, ChatEventOrigin.Live), CancellationToken.None);
            }
            else
            {
                // M1: every connection gets the frame object and its writer encodes it.
                Yanki.Protocol.V1.ServerFrame frame = ChatFrames.MessageAppended(messages[k]);
                foreach (ClientConnection connection in connections)
                {
                    connection.Enqueue(frame);
                }
            }
        }

        await DeliveryTestKit.WaitUntilAsync(() => sockets.All(s => s.Count == events), "every member received every event", 60_000);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        var perDelivery = new List<double>(events * Members);
        var slowest = new double[events];
        for (int k = 0; k < events; k++)
        {
            double worst = 0;
            foreach (StampingSocket socket in sockets)
            {
                double ms = Stopwatch.GetElapsedTime(starts[k], socket.Stamps[k]).TotalMilliseconds;
                perDelivery.Add(ms);
                worst = Math.Max(worst, ms);
            }

            slowest[k] = worst;
        }

        perDelivery.Sort();
        Array.Sort(slowest);
        double encodes = kit.Dump.Total(YankiInstruments.Delivery.Encodes);
        double? fanOutP99 = viaHub ? HistogramP99(kit.Dump.ToJson(), YankiInstruments.Delivery.FanOutDuration) : null;
        return new Result(
            viaHub ? (long)encodes : (long)events * Members,
            allocated / events,
            Percentile(perDelivery, 0.50),
            Percentile(perDelivery, 0.99),
            Percentile(slowest, 0.99),
            fanOutP99);
    }

    private static double Percentile(IReadOnlyList<double> sorted, double q) =>
        sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static double? HistogramP99(string json, string instrument)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        foreach (JsonElement series in document.RootElement.EnumerateArray())
        {
            if (series.GetProperty("instrument").GetString() == instrument && series.TryGetProperty("p99", out JsonElement p99))
            {
                return p99.GetDouble();
            }
        }

        return null;
    }

    private sealed record Result(long Encodes, long BytesPerEvent, double P50Ms, double P99Ms, double SlowestP99Ms, double? HubFanOutP99Ms)
    {
        public override string ToString()
        {
            string text = string.Create(CultureInfo.InvariantCulture,
                $"encodes={Encodes} alloc/event={BytesPerEvent / 1024.0:F1} KiB socket p50={P50Ms:F3} ms p99={P99Ms:F3} ms slowest-recipient p99={SlowestP99Ms:F3} ms");
            return HubFanOutP99Ms is { } hub
                ? text + string.Create(CultureInfo.InvariantCulture, $" hub fan-out (accept to last enqueue) p99={hub:F3} ms")
                : text;
        }
    }

    /// <summary>Records the time of every send; allocates nothing per frame.</summary>
    private sealed class StampingSocket(int capacity) : WebSocket
    {
        private int _count;

        public long[] Stamps { get; } = new long[capacity + 16];

        public int Count => Volatile.Read(ref _count);

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => WebSocketState.Open;

        public override string? SubProtocol => null;

        public override void Abort()
        {
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromCanceled<WebSocketReceiveResult>(new CancellationToken(canceled: true));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Stamp();
            return Task.CompletedTask;
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Stamp();
            return ValueTask.CompletedTask;
        }

        private void Stamp()
        {
            int index = _count;
            if (index < Stamps.Length)
            {
                Stamps[index] = Stopwatch.GetTimestamp();
            }

            Volatile.Write(ref _count, index + 1);
        }
    }
}
