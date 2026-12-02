using Yanki.Core.Data;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.UnitTests.Realtime.Inbound;

/// <summary>The resume replay (T8) against a fake delivery gate and an in-memory replay reader.</summary>
public sealed class ResumeReplayTests
{
    private static readonly Guid Bob = Guid.CreateVersion7();
    private static readonly Guid Alice = Guid.CreateVersion7();

    [Fact]
    public async Task ReplayRunsInPlanOrderThroughTheGateInAtMostTwoReads()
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

        // Up to date everywhere (n = 0): the plan read fixes the cursors, no page read; a conversation that is
        // behind makes the page read for itself only.
        var current = new Hello { ProtoVersion = 1 };
        current.Since.Add(small.ToString(), 2);
        current.Since.Add(large.ToString(), 5);
        current.SinceRev.Add(large.ToString(), 1);
        FakeConnection again = await harness.ConnectAsync(Bob, current);
        frames = await again.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        Assert.Equal(2, frames.Count);
        Assert.Equal(
            new[] { (small.ToString(), 2L, false, 0L), (large.ToString(), 5L, true, 1L) }.OrderBy(x => x.Item1, StringComparer.Ordinal),
            frames[1].ReplayComplete.Cursors.Select(x => (x.ConversationId, x.ThroughSeq, x.HasThroughRev, x.ThroughRev)));
        Assert.Equal(3, harness.Reader.Calls);

        var mixed = new Hello { ProtoVersion = 1 };
        mixed.Since.Add(small.ToString(), 2);
        mixed.Since.Add(large.ToString(), 3);
        List<IReadOnlyList<ReplayRead>> reads = [];
        harness.Reader.BeforeRead = r =>
        {
            reads.Add(r);
            return Task.CompletedTask;
        };
        FakeConnection behind = await harness.ConnectAsync(Bob, mixed);
        frames = await behind.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        Assert.Equal([$"A {large} 4", $"A {large} 5"], frames.Skip(1).SkipLast(1).Select(Describe));
        Assert.Equal([(small.ToString(), 2L), (large.ToString(), 5L)], frames[^1].ReplayComplete.Cursors.Select(x => (x.ConversationId, x.ThroughSeq)));
        Assert.Equal(2, reads.Count);
        Assert.Equal([large], reads[1].Select(r => r.ConversationId));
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
        using var harness = new InboundHarness(o => o.CatchUpMaxConcurrentReads = 1);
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
    public async Task AFailedOrCancelledReplayReadGivesItsCatchUpSlotBack()
    {
        using var harness = new InboundHarness(o => o.CatchUpMaxConcurrentReads = 1);
        Guid c = harness.Reader.AddConversation([Bob, Alice], messages: 3);
        var hello = new Hello { ProtoVersion = 1 };
        hello.Since.Add(c.ToString(), 1);
        CatchUpAdmission admission = harness.Handler.CatchUpAdmission;

        // The only slot is held by a read that blocks; a second connection's read waits behind it and is closed.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        harness.Reader.BeforeRead = _ => Interlocked.Increment(ref calls) == 1 ? release.Task : Task.CompletedTask;
        FakeConnection blocked = await harness.ConnectAsync(Bob, hello);
        await WaitUntilAsync(() => admission.InFlight == 1);
        FakeConnection waiting = await harness.ConnectAsync(Alice, hello);
        await WaitUntilAsync(() => admission.Queued == 1);
        harness.Handler.OnClosed(waiting);
        await WaitUntilAsync(() => admission.Queued == 0);
        Assert.Equal(1, admission.InFlight);

        // The blocked read fails: its replay ends with a ReplayComplete and the slot goes back.
        release.SetException(new InvalidOperationException("read failed"));
        await blocked.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        await WaitUntilAsync(() => admission.InFlight == 0);

        // The node's one slot serves the next resume.
        FakeConnection next = await harness.ConnectAsync(Alice, hello);
        List<ServerFrame> frames = await next.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        Assert.Equal(1 + 2 + 1, frames.Count);
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    [Fact]
    public async Task ThePlanReadQueuesWithTheFirstReadsAndThePageReadGoesFirst()
    {
        using var harness = new InboundHarness(o => o.CatchUpMaxConcurrentReads = 1);
        Guid c = harness.Reader.AddConversation([Bob], messages: 3);
        var hello = new Hello { ProtoVersion = 1 };
        hello.Since.Add(c.ToString(), 1);
        CatchUpAdmission admission = harness.Handler.CatchUpAdmission;
        Guid carol = Guid.CreateVersion7();

        // The plan read is a first read: it waits behind an HTTP read that queued before it.
        IDisposable held = (await admission.EnterHttpAsync(CatchUpKind.Sync, carol, CancellationToken.None))!;
        Task<IDisposable?> earlier = admission.EnterHttpAsync(CatchUpKind.Changes, carol, CancellationToken.None).AsTask();
        var queuedHttp = new TaskCompletionSource<Task<IDisposable?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int queuedAtPageRead = -1;
        harness.Reader.BeforeRead = _ =>
        {
            if (harness.Reader.Calls == 2)
            {
                // The page read holds the only slot: whoever is still queued now was not admitted before it.
                queuedAtPageRead = admission.Queued;
                pageRead.TrySetResult();
            }

            return Task.CompletedTask;
        };

        // Between the plan read and the page read: an HTTP read takes the free slot and another one queues.
        IDisposable? between = null;
        harness.BeforeFirstReplayRead = _ => async () =>
        {
            between = await admission.EnterHttpAsync(CatchUpKind.Sync, carol, CancellationToken.None);
            queuedHttp.SetResult(admission.EnterHttpAsync(CatchUpKind.Changes, carol, CancellationToken.None).AsTask());
        };

        FakeConnection connection = await harness.ConnectAsync(Bob, hello);
        await WaitUntilAsync(() => admission.Queued == 2);
        held.Dispose();
        IDisposable first = (await earlier)!;
        Assert.Equal(0, harness.Reader.Calls);
        first.Dispose();
        Task<IDisposable?> later = await queuedHttp.Task;

        // The page read is a started replay's: it is admitted before the HTTP read that queued before it.
        await WaitUntilAsync(() => admission.Queued == 2);
        between!.Dispose();

        // Which of the two awaits resumes first says nothing about the order of admission (both complete through the
        // thread pool, the later one often first): the page read must have run while the HTTP read still waited. Had
        // the HTTP read been admitted first, the page read would wait behind its slot, which is held until the end.
        await Task.WhenAny(pageRead.Task, later);
        Assert.True(pageRead.Task.IsCompleted, "the HTTP read was admitted before the page read");
        Assert.Equal(1, queuedAtPageRead);
        await connection.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
        (await later)!.Dispose();
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    [Fact]
    public async Task TheSwitchFromReplayToLiveHasNoGapAndNoDuplicate()
    {
        for (int round = 0; round < 40; round++)
        {
            using var harness = new InboundHarness();
            harness.Delivery.BufferCapacity = 1_000_000;
            Guid c = harness.Reader.AddConversation([Bob, Alice], messages: 20);

            // Odd rounds resume up to date (since = lastSeq): the plan read alone fixes the bound.
            long since = round % 2 == 0 ? 5 : 20;
            var hello = new Hello { ProtoVersion = 1 };
            hello.Since.Add(c.ToString(), since);
            var connection = new FakeConnection(Bob, harness.Options.OutboundQueueCapacity);
            using var stop = new CancellationTokenSource();

            // Commit, then publish: a live event exists for every committed message from activation on.
            // At most 400 messages, so the replay never exceeds its per-conversation cap of 500.
            async Task WriteAsync()
            {
                for (int i = 0; i < 400 && !stop.IsCancellationRequested; i++)
                {
                    harness.Reader.Append(c, Alice, m => harness.Delivery.Deliver(connection, ChatFrames.MessageAppended(m)));
                    Thread.SpinWait(1_000);
                    await Task.Yield();
                }
            }

            // Even rounds write from before the Hello. Odd ones resume up to date and start writing after the plan
            // read, before the replay completes: what is committed then waits in the gate and must follow the plan's
            // bound.
            Task? writer = round % 2 == 0 ? Task.Run(WriteAsync) : null;
            harness.BeforeFirstReplayRead = round % 2 == 0 ? null : _ => () =>
            {
                harness.Reader.Append(c, Alice, m => harness.Delivery.Deliver(connection, ChatFrames.MessageAppended(m)));
                writer = Task.Run(WriteAsync);
                return ValueTask.CompletedTask;
            };
            await Task.Delay(round % 3);
            using (await harness.Handler.EnterHandshakeAsync(CancellationToken.None))
            {
                await harness.Handler.OnAuthenticatedAsync(connection, hello, CancellationToken.None);
            }

            await connection.UntilAsync(f => f.BodyCase == ServerFrame.BodyOneofCase.ReplayComplete);
            await Task.Delay(2);
            await stop.CancelAsync();
            await writer!;

            long[] seqs = [.. connection.Frames.Where(f => f.BodyCase == ServerFrame.BodyOneofCase.MessageAppended).Select(f => f.MessageAppended.Message.Seq)];
            Assert.Equal(seqs.Length, seqs.Distinct().Count());
            Assert.Equal(Enumerable.Range((int)since + 1, seqs.Length).Select(i => (long)i), seqs.Order());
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
