using Yanki.Protocol.V1;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Protocol;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Realtime;

public sealed class BackpressureTests
{
    [Fact]
    public async Task AnOverflowingOutboundQueueTurnsIntoResyncRequired()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using RealtimeTestHost host = await RealtimeTestHost.StartAsync(o => o.OutboundQueueCapacity = 8);
        await using RealtimeTestClient client = await host.ConnectAsync(cts.Token);
        Welcome welcome = await client.HandshakeAsync("dev:u1", cts.Token);

        ClientConnection connection = FindConnection(host, welcome.SessionId);

        // Push until a producer is refused: that is the definitive signal that the queue overflowed.
        bool overflowed = false;
        for (int i = 0; i < 200_000 && !overflowed; i++)
        {
            overflowed = !connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch));
        }

        Assert.True(overflowed, "The bounded outbound queue never reported an overflow.");

        ServerFrame? resync = null;
        for (int i = 0; i < 100_000 && resync is null; i++)
        {
            ServerFrame frame = await client.ExpectFrameAsync(cts.Token);
            if (frame.BodyCase == ServerFrame.BodyOneofCase.ResyncRequired)
            {
                resync = frame;
            }
        }

        Assert.NotNull(resync);
        Assert.True(resync.ResyncRequired.Full);
        Assert.Empty(resync.ResyncRequired.ConversationIds);
    }

    [Fact]
    public async Task ProducersAreNeverBlockedOrFaultedByABackedUpClient()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using RealtimeTestHost host = await RealtimeTestHost.StartAsync(o => o.OutboundQueueCapacity = 8);
        await using RealtimeTestClient client = await host.ConnectAsync(cts.Token);
        Welcome welcome = await client.HandshakeAsync("dev:u1", cts.Token);

        ClientConnection connection = FindConnection(host, welcome.SessionId);

        // The client never reads. Enqueue must still return promptly, without throwing.
        for (int i = 0; i < 50_000; i++)
        {
            connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch));
        }

        Assert.True(connection.QueuedFrames <= 8);
        Assert.False(connection.IsClosing);
    }

    [Fact]
    public async Task EphemeralFramesAreDroppedBeforeDurableOnes()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using RealtimeTestHost host = await RealtimeTestHost.StartAsync(o => o.OutboundQueueCapacity = 8);
        host.Accepts.UseSendValve = true;
        await using RealtimeTestClient client = await host.ConnectAsync(cts.Token);
        Welcome welcome = await client.HandshakeAsync("dev:u1", cts.Token);

        ClientConnection connection = FindConnection(host, welcome.SessionId);

        // The writer is held at the socket with the first frame in hand: the queue cannot shrink, so what is checked below
        // still holds when the next frame is offered. (Without the valve the writer drains even when the client reads
        // nothing: the in-memory transport never pushes back, and the queue could fall below the threshold between the
        // check and the offer; that is how this test once failed.)
        host.Accepts.Sends.Close();
        try
        {
            Assert.True(connection.Enqueue(ServerFrames.Pong(0, DateTimeOffset.UnixEpoch)));
            await host.Accepts.Sends.WaitUntilHoldingAsync(cts.Token);
            Assert.Equal(0, connection.QueuedFrames);

            // Below the 75 % threshold (6 of 8) an ephemeral frame is queued; at it, refused, while durable frames
            // still find their room.
            for (int i = 1; i <= 5; i++)
            {
                Assert.True(connection.Enqueue(ServerFrames.Pong(i, DateTimeOffset.UnixEpoch)));
            }

            Assert.True(connection.Enqueue(ServerFrames.Pong(100, DateTimeOffset.UnixEpoch), ephemeral: true));
            Assert.Equal(6, connection.QueuedFrames);
            Assert.False(connection.Enqueue(ServerFrames.Pong(101, DateTimeOffset.UnixEpoch), ephemeral: true));
            Assert.True(connection.Enqueue(ServerFrames.Pong(102, DateTimeOffset.UnixEpoch)));
            Assert.False(connection.Enqueue(ServerFrames.Pong(103, DateTimeOffset.UnixEpoch), ephemeral: true));
            Assert.True(connection.Enqueue(ServerFrames.Pong(104, DateTimeOffset.UnixEpoch)));
            Assert.Equal(8, connection.QueuedFrames);
        }
        finally
        {
            host.Accepts.Sends.Open();
        }
    }

    private static ClientConnection FindConnection(RealtimeTestHost host, string sessionId)
    {
        Assert.True(host.Registry.TryGet(Guid.Parse(sessionId), out ClientConnection? connection));
        return connection;
    }
}
