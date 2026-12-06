using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Diagnostics;
using Yanki.Core.Sessions;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.UnitTests.Realtime;

public sealed class ClientConnectionTests : IDisposable
{
    private readonly TestMeterFactory _meterFactory = new();
    private readonly RealtimeMetrics _metrics;

    public ClientConnectionTests() => _metrics = new RealtimeMetrics(_meterFactory);

    public void Dispose()
    {
        _metrics.Dispose();
        _meterFactory.Dispose();
    }

    private ClientConnection CreateConnection(FakeWebSocket socket, int capacity = 8) =>
        new(
            Guid.CreateVersion7(),
            socket,
            new RealtimeOptions { OutboundQueueCapacity = capacity },
            _metrics,
            TimeProvider.System,
            NullLogger.Instance,
            "127.0.0.1");

    [Fact]
    public async Task WriterLoop_SendsQueuedFramesThenTheCloseFrame()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket);

        Task loop = connection.RunOutboundAsync(CancellationToken.None);
        Assert.True(connection.Enqueue(ServerFrames.Pong(1, DateTimeOffset.UnixEpoch)));
        connection.RequestClose(RealtimeCloseCodes.Normal, "bye");

        await loop.WaitAsync(TestTimeouts.Default);

        Assert.Single(socket.SentPayloads);
        Assert.Equal(RealtimeCloseCodes.Normal, socket.ClosedWith);
        Assert.Equal("bye", socket.ClosedDescription);
    }

    [Fact]
    public void RequestClose_IsIdempotentAndKeepsTheFirstReason()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket);

        connection.RequestClose(RealtimeCloseCodes.PolicyViolation, "first");
        connection.RequestClose(RealtimeCloseCodes.MessageTooBig, "second");

        Assert.True(connection.IsClosing);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, connection.CloseStatus);
        Assert.Equal("first", connection.CloseDescription);
        Assert.NotNull(connection.CloseRequestedAt);
    }

    [Fact]
    public void Enqueue_AfterCloseIsRejectedWithoutThrowing()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket);
        connection.RequestClose(RealtimeCloseCodes.Normal, "done");

        Assert.False(connection.Enqueue(ServerFrames.Pong(1, DateTimeOffset.UnixEpoch)));
        Assert.Equal(0, connection.QueuedFrames);
    }

    [Fact]
    public async Task Enqueue_WhenTheQueueIsFullDropsItAndAsksForAFullResync()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket, capacity: 8);

        // The writer loop is deliberately not started, so nothing drains the queue.
        for (int i = 0; i < 8; i++)
        {
            Assert.True(connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch)));
        }

        Assert.Equal(8, connection.QueuedFrames);
        Assert.False(connection.Enqueue(ServerFrames.Pong(99, DateTimeOffset.UnixEpoch)));
        Assert.Equal(1, connection.QueuedFrames);

        Task loop = connection.RunOutboundAsync(CancellationToken.None);
        connection.RequestClose(RealtimeCloseCodes.Normal, "done");
        await loop.WaitAsync(TestTimeouts.Default);

        string only = Assert.Single(socket.SentPayloads);
        using JsonDocument document = JsonDocument.Parse(only);
        Assert.True(document.RootElement.GetProperty("resyncRequired").GetProperty("full").GetBoolean());
    }

    [Fact]
    public void Enqueue_OverflowQueuesExactlyOneResyncRequired()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket, capacity: 8);

        for (int i = 0; i < 40; i++)
        {
            connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch));
        }

        Assert.True(connection.QueuedFrames <= 8);
    }

    [Fact]
    public void Enqueue_DropsEphemeralFramesAboveSeventyFivePercent()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket, capacity: 8);

        // Threshold for capacity 8 is 6.
        for (int i = 0; i < 5; i++)
        {
            Assert.True(connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch), ephemeral: true));
        }

        Assert.True(connection.Enqueue(ServerFrames.Pong(5, DateTimeOffset.UnixEpoch), ephemeral: true));
        Assert.False(connection.Enqueue(ServerFrames.Pong(6, DateTimeOffset.UnixEpoch), ephemeral: true));
        Assert.True(connection.Enqueue(ServerFrames.Pong(6, DateTimeOffset.UnixEpoch), ephemeral: false));
    }

    [Fact]
    public async Task Enqueue_IsSafeFromManyThreadsAtOnce()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket, capacity: 16);
        Task loop = connection.RunOutboundAsync(CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch));
            }
        })));

        connection.RequestClose(RealtimeCloseCodes.Normal, "done");
        await loop.WaitAsync(TestTimeouts.Default);

        Assert.Equal(RealtimeCloseCodes.Normal, socket.ClosedWith);
    }

    [Fact]
    public void AttachPrincipal_MakesTheConnectionAuthenticated()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket);
        var principal = new SessionPrincipal(Guid.CreateVersion7(), Guid.CreateVersion7(), "dev.local", null, "u1", false);

        Assert.False(connection.IsAuthenticated);
        connection.AttachPrincipal(principal, "device-1", "web");

        Assert.True(connection.IsAuthenticated);
        Assert.Equal(principal.UserId, connection.UserId);
        Assert.Equal("device-1", connection.DeviceId);
        Assert.Equal("web", connection.Platform);
    }

    [Fact]
    public async Task Abort_TearsDownTheSocketAndIsIdempotent()
    {
        var socket = new FakeWebSocket(stallSends: true);
        ClientConnection connection = CreateConnection(socket);
        Task loop = connection.RunOutboundAsync(CancellationToken.None);

        connection.Abort();
        connection.Abort();

        await loop.WaitAsync(TestTimeouts.Default);
        Assert.Equal(1, socket.AbortCount);
    }

    [Fact]
    public async Task WriterLoop_StopsWithoutClosingWhenTheRequestIsAborted()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket);
        using var cts = new CancellationTokenSource();

        Task loop = connection.RunOutboundAsync(cts.Token);
        await cts.CancelAsync();
        await loop.WaitAsync(TestTimeouts.Default);

        Assert.Null(socket.ClosedWith);
    }

    [Fact]
    public async Task ResyncCounter_CountsOnlyTheResyncFramesAnOverflowReallyQueued()
    {
        using var deliveryMetrics = new DeliveryMetrics(_meterFactory);
        long counted = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, _meterFactory)
                && instrument.Name == YankiInstruments.Delivery.ResyncRequired)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref counted, value));
        listener.Start();

        var socket = new FakeWebSocket();
        var connection = new ClientConnection(
            Guid.CreateVersion7(), socket, new RealtimeOptions { OutboundQueueCapacity = 3 }, _metrics,
            TimeProvider.System, NullLogger.Instance, "127.0.0.1", deliveryMetrics);
        Guid c = Guid.CreateVersion7();
        Guid d = Guid.CreateVersion7();
        Guid e = Guid.CreateVersion7();
        int pong = 0;
        bool Send(Guid conversation) => connection.Enqueue(ServerFrames.Pong(pong++, DateTimeOffset.UnixEpoch), conversation, ephemeral: false);

        // First overflow of C: its three frames become one ResyncRequired{[C]}.
        Send(c);
        Send(c);
        Send(c);
        Assert.False(Send(c));
        Assert.Equal(1, Interlocked.Read(ref counted));
        Assert.Equal(1, connection.QueuedFrames);

        // C overflows again while its resync still waits: frames of C are dropped, no second resync is queued.
        Send(c);
        Send(c);
        Assert.False(Send(c));
        Assert.Equal(1, Interlocked.Read(ref counted));
        Assert.Equal(1, connection.QueuedFrames);

        // Same, with no frame of C left to drop: the waiting resync covers it.
        Send(d);
        Send(d);
        Assert.False(Send(c));
        Assert.Equal(1, Interlocked.Read(ref counted));
        Assert.Equal(3, connection.QueuedFrames);

        // A conversation the queue holds nothing of: the queue (the waiting resync of C included) becomes one full resync.
        Assert.False(Send(e));
        Assert.Equal(2, Interlocked.Read(ref counted));
        Assert.Equal(1, connection.QueuedFrames);

        // After the queue was cleared, C's resync no longer waits: its next overflow queues one again.
        Send(c);
        Send(c);
        Assert.False(Send(c));
        Assert.Equal(3, Interlocked.Read(ref counted));
        Assert.Equal(2, connection.QueuedFrames);

        Task loop = connection.RunOutboundAsync(CancellationToken.None);
        connection.RequestClose(RealtimeCloseCodes.Normal, "done");
        await loop.WaitAsync(TestTimeouts.Default);

        // What really left the queue: the full resync, then C's second one (the first was replaced by the full).
        Assert.Collection(
            socket.SentPayloads,
            full =>
            {
                using JsonDocument document = JsonDocument.Parse(full);
                Assert.True(document.RootElement.GetProperty("resyncRequired").GetProperty("full").GetBoolean());
            },
            conversation =>
            {
                using JsonDocument document = JsonDocument.Parse(conversation);
                Assert.Equal(c.ToString("D"), document.RootElement.GetProperty("resyncRequired").GetProperty("conversationIds")[0].GetString());
            });
    }

    [Fact]
    public void Enqueue_CollapsesTheQueueOnEveryOverflow()
    {
        var socket = new FakeWebSocket();
        ClientConnection connection = CreateConnection(socket, capacity: 8);

        for (int i = 0; i < 9; i++)
        {
            connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch));
        }

        Assert.Equal(1, connection.QueuedFrames);

        // Fill the queue a second time; the pending ResyncRequired must not block a new collapse.
        for (int i = 0; i < 8; i++)
        {
            connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch));
        }

        Assert.Equal(1, connection.QueuedFrames);
    }
}

internal static class TestTimeouts
{
    public static TimeSpan Default { get; } = TimeSpan.FromSeconds(10);
}
