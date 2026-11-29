using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;

namespace Yanki.UnitTests.Realtime.Inbound;

/// <summary>The resume replay (T8) against a fake delivery gate and an in-memory replay reader.</summary>
public sealed class ResumeReplayTests
{
    private static readonly Guid Bob = Guid.CreateVersion7();
    private static readonly Guid Alice = Guid.CreateVersion7();

    [Fact]
    public async Task ReplayRunsInPlanOrderThroughTheGateInTwoReads()
    {
        using var harness = new InboundHarness();
        Guid small = harness.Reader.AddConversation([Bob, Alice], messages: 2);
        Guid large = harness.Reader.AddConversation([Bob, Alice], messages: 5);
        Guid foreign = harness.Reader.AddConversation([Alice], messages: 3);
        harness.Reader.Delete(large, 1);
        var hello = new Hello { ProtoVersion = 1 };
        hello.Since.Add(large.ToString().ToUpperInvariant(), 0);
        hello.Since.Add(small.ToString(), -5);
        hello.Since.Add(foreign.ToString(), 0);
        hello.Since.Add("not-a-uuid", 0);
        hello.SinceRev.Add(large.ToString(), 0);

        FakeConnection connection = await harness.ConnectAsync(Bob, hello);
        List<ServerFrame> frames = await connection.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);

        Assert.Equal(ServerFrame.BodyOneofCase.Welcome, frames[0].BodyCase);
        Assert.Equal(50u, frames[0].Welcome.Limits.MaxResumeConversations);
        Assert.Equal(new[] { small, large, foreign }.Order(), harness.Delivery.LastGated!.Order());
        string[] expected =
        [
            $"A {small} 1", $"A {small} 2",
            $"A {large} 1", $"A {large} 2", $"A {large} 3", $"A {large} 4", $"A {large} 5", $"C {large} 1",
        ];
        Assert.Equal(expected, frames.Skip(1).SkipLast(1).Select(Describe));
        Assert.All(frames.Skip(1).SkipLast(1), f => Assert.Equal(DeliveryPath.Replay, f.MessageAppended?.Path ?? f.MessageChanged.Path));

        ReplayComplete complete = frames[^1].ReplayComplete;
        Assert.Equal([small.ToString(), large.ToString()], complete.Cursors.Select(x => x.ConversationId));
        Assert.Equal(2, complete.Cursors[0].ThroughSeq);
        Assert.False(complete.Cursors[0].HasThroughRev);
        Assert.Equal((5L, 1L), (complete.Cursors[1].ThroughSeq, complete.Cursors[1].ThroughRev));

        FakeGate gate = harness.Delivery.GateOf(connection)!;
        await WaitUntilAsync(() => gate.Disposed);
        Assert.Contains((foreign, (long?)null, (long?)null), gate.Completed);
        Assert.Equal(2, harness.Reader.Calls);
    }

    [Fact]
    public async Task ThePlanCapsConversationsAndTheTotal()
    {
        using var harness = new InboundHarness(o =>
        {
            o.ReplayMaxFramesPerConversation = 5;
            o.ReplayMaxFramesPerHello = 8;
            o.ReplayPageSize = 5;
        });
        Guid a = harness.Reader.AddConversation([Bob], messages: 3);
        Guid b = harness.Reader.AddConversation([Bob], messages: 4);
        Guid tooLarge = harness.Reader.AddConversation([Bob], messages: 6);
        Guid ahead = harness.Reader.AddConversation([Bob], messages: 1);
        Guid hidden = harness.Reader.AddConversation([Bob], messages: 9, visibleFromSeq: 8);
        var hello = new Hello { ProtoVersion = 1 };
        foreach (Guid c in new[] { a, b, tooLarge, hidden })
        {
            hello.Since.Add(c.ToString(), 0);
        }

        hello.Since.Add(ahead.ToString(), 7);

        FakeConnection connection = await harness.ConnectAsync(Bob, hello);
        List<ServerFrame> frames = await connection.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);

        // n: hidden 2 (seq 8..9 visible), a 3, b 4 (2 + 3 + 4 > 8), tooLarge 6 > 5, ahead since > lastSeq.
        string[] resync = [.. new[] { b, tooLarge, ahead }.Select(c => c.ToString()).Order(StringComparer.Ordinal)];
        Assert.Equal(resync, frames[1].ResyncRequired.ConversationIds);
        Assert.False(frames[1].ResyncRequired.Full);
        Assert.Equal(
            [$"A {hidden} 8", $"A {hidden} 9", $"A {a} 1", $"A {a} 2", $"A {a} 3"],
            frames.Skip(2).SkipLast(1).Select(Describe));
        Assert.Equal([hidden.ToString(), a.ToString()], frames[^1].ReplayComplete.Cursors.Select(x => x.ConversationId));
    }

    [Fact]
    public async Task TooManyConversationsOrAnEmptyBudgetReplayNothing()
    {
        using var harness = new InboundHarness(o => o.ReplayHelloBurst = 1);
        Guid mine = harness.Reader.AddConversation([Bob], messages: 1);
        var crowded = new Hello { ProtoVersion = 1 };
        for (int i = 0; i < 51; i++)
        {
            crowded.Since.Add(Guid.CreateVersion7().ToString(), 0);
        }

        FakeConnection first = await harness.ConnectAsync(Bob, crowded);
        List<ServerFrame> frames = await first.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        Assert.True(frames[1].ResyncRequired.Full);
        Assert.Empty(frames[2].ReplayComplete.Cursors);
        Assert.Equal(0, harness.Reader.Calls);

        var hello = new Hello { ProtoVersion = 1 };
        hello.Since.Add(mine.ToString(), 0);
        hello.Since.Add(Guid.CreateVersion7().ToString(), 0);
        FakeConnection budgeted = await harness.ConnectAsync(Bob, hello); // takes the only token
        await budgeted.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        harness.Authz.Readable.Add(mine);
        int readsBefore = harness.Reader.Calls;
        FakeConnection overBudget = await harness.ConnectAsync(Bob, hello);
        frames = await overBudget.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        Assert.Empty(harness.Delivery.LastGated!);

        // Over budget, membership comes from the cached authorization: no replay read, no read slot.
        Assert.Equal(readsBefore, harness.Reader.Calls);
        Assert.Equal([mine.ToString()], frames[1].ResyncRequired.ConversationIds);
        Assert.Empty(frames[2].ReplayComplete.Cursors);
    }

    [Fact]
    public async Task ReplayIsFlowControlledAndAStuckClientHoldsNoReadSlot()
    {
        using var harness = new InboundHarness(o => o.ReplayMaxConcurrentReads = 1);
        Guid big = harness.Reader.AddConversation([Bob, Alice], messages: 450);
        var hello = new Hello { ProtoVersion = 1 };
        hello.Since.Add(big.ToString(), 0);

        // A client that reads nothing: its replay stops below half the queue and never overflows it.
        var stuck = await ConnectHeldAsync(harness, Bob, hello);
        await WaitUntilAsync(() => stuck.QueuedFrames >= 128);
        await Task.Delay(50);
        Assert.Equal(128, stuck.PeakQueued);
        Assert.Equal(0, stuck.Overflows);

        // With the only read slot free again, another resume completes meanwhile.
        FakeConnection other = await harness.ConnectAsync(Alice, hello);
        List<ServerFrame> frames = await other.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        Assert.Equal(1 + 450 + 1, frames.Count);

        // The stuck client drains slowly and still gets everything, in order.
        while (stuck.Frames.Count < 1 + 450 + 1)
        {
            stuck.Drain(16);
            await Task.Delay(1);
        }

        Assert.Equal(Enumerable.Range(1, 450).Select(i => (long)i), stuck.Frames.Skip(1).SkipLast(1).Select(f => f.MessageAppended.Message.Seq));
        Assert.True(stuck.PeakQueued <= 128);
        Assert.Equal(0, stuck.Overflows);
    }

    [Fact]
    public async Task TheSwitchFromReplayToLiveHasNoGapAndNoDuplicate()
    {
        for (int round = 0; round < 40; round++)
        {
            using var harness = new InboundHarness();
            harness.Delivery.BufferCapacity = 1_000_000;
            Guid c = harness.Reader.AddConversation([Bob, Alice], messages: 20);
            var hello = new Hello { ProtoVersion = 1 };
            hello.Since.Add(c.ToString(), 5);
            var connection = new FakeConnection(Bob, harness.Options.OutboundQueueCapacity);
            using var stop = new CancellationTokenSource();

            // Commit, then publish: a live event exists for every committed message from activation on.
            Task writer = Task.Run(async () =>
            {
                // At most 400 messages, so the replay never exceeds its per-conversation cap of 500.
                for (int i = 0; i < 400 && !stop.IsCancellationRequested; i++)
                {
                    harness.Reader.Append(c, Alice, m => harness.Delivery.Deliver(connection, ChatFrames.MessageAppended(m)));
                    Thread.SpinWait(1_000);
                    await Task.Yield();
                }
            });

            await Task.Delay(round % 3);
            using (await harness.Handler.EnterHandshakeAsync(CancellationToken.None))
            {
                await harness.Handler.OnAuthenticatedAsync(connection, hello, CancellationToken.None);
            }

            await connection.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
            await Task.Delay(2);
            await stop.CancelAsync();
            await writer;

            long[] seqs = [.. connection.Frames.Where(f => f.BodyCase == ServerFrame.BodyOneofCase.MessageAppended).Select(f => f.MessageAppended.Message.Seq)];
            Assert.Equal(seqs.Length, seqs.Distinct().Count());
            Assert.Equal(Enumerable.Range(6, seqs.Length).Select(i => (long)i), seqs.Order());
            Assert.DoesNotContain(connection.Frames, f => f.BodyCase == ServerFrame.BodyOneofCase.ResyncRequired);
        }
    }

    private static async Task<FakeConnection> ConnectHeldAsync(InboundHarness harness, Guid user, Hello hello)
    {
        var connection = new FakeConnection(user, harness.Options.OutboundQueueCapacity) { AutoDrain = false };
        using (await harness.Handler.EnterHandshakeAsync(CancellationToken.None))
        {
            await harness.Handler.OnAuthenticatedAsync(connection, hello, CancellationToken.None);
        }

        return connection;
    }

    private static string Describe(ServerFrame f) => f.BodyCase switch
    {
        ServerFrame.BodyOneofCase.MessageAppended => $"A {f.MessageAppended.Message.ConversationId} {f.MessageAppended.Message.Seq}",
        ServerFrame.BodyOneofCase.MessageChanged => $"C {f.MessageChanged.Message.ConversationId} {f.MessageChanged.Message.Rev}",
        _ => f.BodyCase.ToString(),
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }
}
