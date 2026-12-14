using Yanki.Cluster.V1;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Ids;
using Yanki.Protocol.V1;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Hub.Delivery;
using Yanki.Realtime.Protocol;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>
/// The delivery rules a regression would otherwise break silently: the sequencer (T2), the member cache's
/// version rule (T4), catch-up membership (T3 i), conversation-scoped overflow, the resume gate and presence.
/// </summary>
[Collection(DeliveryInstruments.Collection)]
public sealed class DeliveryTests
{
    private static readonly Guid Conversation = UuidV7.Shared.Next();

    [Fact]
    public void Sequencer_NewlyCreated_DeliversInFlightEventsAndDropsOnlyItsOwnDuplicates()
    {
        var sequencer = new Sequencer(bufferCapacity: 64);
        var ready = new List<SequencedMessage>();

        sequencer.Offer(Live(10), ready);
        sequencer.Offer(Live(9), ready);   // in flight from another node, below the first seq this sequencer saw
        sequencer.Offer(Live(10), ready);  // its own delivery: dropped
        sequencer.Offer(Live(12), ready);  // waits for 11
        Assert.Equal([10L, 9L], ready.Select(m => m.Seq));

        sequencer.Offer(Live(11), ready);
        Assert.Equal([10L, 9L, 11L, 12L], ready.Select(m => m.Seq));
        Assert.Equal(0, sequencer.PendingCount);
    }

    [Fact]
    public void Sequencer_GivingUpDeliversWhatItHolds_AndASkippedSeqThatArrivesLateIsDelivered()
    {
        var sequencer = new Sequencer(bufferCapacity: 64);
        var ready = new List<SequencedMessage>();
        sequencer.Offer(Live(1), ready);
        sequencer.Offer(Live(3), ready);

        sequencer.GiveUp(ready);
        sequencer.Offer(Live(2), ready);
        sequencer.Offer(Live(4), ready);

        Assert.Equal([1L, 3L, 2L, 4L], ready.Select(m => m.Seq));
    }

    [Fact]
    public void Sequencer_AForgottenSeqIsDeliveredAgain()
    {
        var sequencer = new Sequencer(bufferCapacity: 64);
        var ready = new List<SequencedMessage>();
        sequencer.Offer(Live(1), ready);
        sequencer.Offer(Live(2), ready);
        sequencer.Offer(Live(3), ready);

        sequencer.Forget(2);
        sequencer.Offer(Live(2), ready);
        sequencer.Offer(Live(3), ready);
        sequencer.Offer(Live(4), ready);

        Assert.Equal([1L, 2L, 3L, 2L, 4L], ready.Select(m => m.Seq));
    }

    [Fact]
    public void SeqRanges_RemoveSplitsAndTrimsIntervals()
    {
        var ranges = new SeqRanges();
        for (long seq = 1; seq <= 5; seq++)
        {
            ranges.Add(seq);
        }

        ranges.Remove(3);
        ranges.Remove(1);
        ranges.Remove(5);
        ranges.Remove(9);

        Assert.Equal(2, ranges.IntervalCount);
        Assert.Equal([2L, 4L], Enumerable.Range(0, 7).Select(i => (long)i).Where(ranges.Contains));
        ranges.Remove(2);
        ranges.Remove(4);
        Assert.Equal(0, ranges.IntervalCount);
    }

    [Fact]
    public async Task AnEventNotFannedOutForWantOfAMemberList_IsDeliveredByALaterCatchUp()
    {
        await using var kit = new DeliveryTestKit();
        Guid alice = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice));
        var socket = new RecordingSocket();
        kit.ConnectLive(alice, socket);

        // No cached member list on this node and SQL unreachable through every retry: nothing to resync from.
        kit.Conversations.Fail = true;
        ChatMessageRecord first = DeliveryTestKit.Message(Conversation, 1);
        await kit.Delivery.PublishAsync(new MessageAppendedEvent(first, 1, ChatEventOrigin.Live), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => kit.Conversations.Loads >= 3, "three member loads");
        await DeliveryTestKit.WaitUntilAsync(() => !kit.Delivery.PipelineOf(Conversation)!.IsBusy, "pipeline idle");
        Assert.Empty(socket.Sent);
        Assert.False(kit.Delivery.PipelineOf(Conversation)!.Sequencer.HasDelivered(1));

        kit.Conversations.Fail = false;
        kit.Reader.QueueRecent(new RecentPage([new RecentMessage(first, 1)], null));
        await kit.CatchUp.RunOnceAsync(ClusterLinkEventKind.LostUncontrolled, new CatchUpWindow(DateTime.UtcNow.AddSeconds(-10)), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => socket.Sent.Count == 1, "seq 1 from catch-up");
        Assert.Equal("1", SeqOf(socket.Sent.Single()));
    }

    [Fact]
    public async Task WithNoLiveTarget_TheSequencerIsRetired_SoTheReconnectWaveDoesNotGapFill()
    {
        await using var kit = new DeliveryTestKit();
        Guid alice = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice));
        ClientConnection first = kit.ConnectLive(alice, new RecordingSocket());
        await PublishAsync(kit, 1, membersRev: 1);
        await DeliveryTestKit.WaitUntilAsync(() => kit.Delivery.PipelineOf(Conversation) is { IsBusy: false }, "seq 1 delivered");

        kit.Delivery.OnConnectionClosed(first);
        await PublishAsync(kit, 2, membersRev: 1);
        Assert.Null(kit.Delivery.PipelineOf(Conversation));

        var socket = new RecordingSocket();
        kit.ConnectLive(alice, socket);
        await PublishAsync(kit, 50, membersRev: 1);
        await DeliveryTestKit.WaitUntilAsync(() => socket.Sent.Count == 1, "seq 50");
        Assert.Equal("50", SeqOf(socket.Sent.Single()));
        Assert.Equal(0, kit.Reader.ForwardReads);
        Assert.Equal(0, kit.Delivery.PipelineOf(Conversation)!.Sequencer.PendingCount);
    }

    [Fact]
    public async Task GapIsFilledFromSql_AndAFailedFillResyncsAndDeliversWithoutWaitingAgain()
    {
        await using var kit = new DeliveryTestKit(o => o.SequencerGapFillDelayMs = 20);
        Guid alice = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice));
        var socket = new RecordingSocket();
        kit.ConnectLive(alice, socket);

        kit.Reader.Store(DeliveryTestKit.Message(Conversation, 2));
        await PublishAsync(kit, 1, membersRev: 1);
        await PublishAsync(kit, 3, membersRev: 1);
        await DeliveryTestKit.WaitUntilAsync(() => socket.Sent.Count == 3, "seq 1, 2 and 3");
        Assert.Equal(["1", "2", "3"], socket.Sent.Select(SeqOf));
        Assert.Contains("DELIVERY_PATH_GAP_FILL", socket.Sent.ElementAt(1), StringComparison.Ordinal);

        kit.Reader.Fail = true;
        await PublishAsync(kit, 5, membersRev: 1);
        await DeliveryTestKit.WaitUntilAsync(() => socket.Sent.Count == 5, "resync and seq 5");
        Assert.Contains("resyncRequired", socket.Sent.ElementAt(3), StringComparison.Ordinal);
        Assert.Equal("5", SeqOf(socket.Sent.ElementAt(4)));
        Assert.Equal(0, kit.Delivery.PipelineOf(Conversation)!.Sequencer.PendingCount);
    }

    [Fact]
    public async Task MemberCache_ReloadsOnlyOnAGreaterVersion_AndTheEventWaitsForTheReload()
    {
        await using var kit = new DeliveryTestKit();
        Guid alice = UuidV7.Shared.Next();
        Guid bob = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice, bob));
        var aliceSocket = new RecordingSocket();
        var bobSocket = new RecordingSocket();
        kit.ConnectLive(alice, aliceSocket);
        kit.ConnectLive(bob, bobSocket);

        await PublishAsync(kit, 1, membersRev: 1);
        await DeliveryTestKit.WaitUntilAsync(() => aliceSocket.Sent.Count == 1 && bobSocket.Sent.Count == 1, "seq 1 to both");
        Assert.Equal(1, kit.Conversations.Loads);

        // Bob is removed (members_rev 2); the next send carries 2, the one after it an older value.
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 2, alice));
        kit.Conversations.LoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await PublishAsync(kit, 2, membersRev: 2);
        await PublishAsync(kit, 3, membersRev: 1);
        await Task.Delay(100);
        Assert.Single(aliceSocket.Sent);

        kit.Conversations.LoadGate.SetResult();
        await DeliveryTestKit.WaitUntilAsync(() => aliceSocket.Sent.Count == 3, "seq 2 and 3 after the reload");
        await DeliveryTestKit.WaitUntilAsync(() => !kit.Delivery.PipelineOf(Conversation)!.IsBusy, "pipeline idle");
        Assert.Single(bobSocket.Sent);
        Assert.Equal(2, kit.Conversations.Loads);
    }

    [Fact]
    public async Task CatchUp_DropsWhatWasDelivered_AndAMemberRemovedWhileTheLinkWasDownGetsNothing()
    {
        await using var kit = new DeliveryTestKit();
        Guid alice = UuidV7.Shared.Next();
        Guid removed = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice, removed));
        var aliceSocket = new RecordingSocket();
        var removedSocket = new RecordingSocket();
        kit.ConnectLive(alice, aliceSocket);
        kit.ConnectLive(removed, removedSocket);

        ChatMessageRecord first = DeliveryTestKit.Message(Conversation, 1);
        await kit.Delivery.PublishAsync(new MessageAppendedEvent(first, 1, ChatEventOrigin.Live), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => aliceSocket.Sent.Count == 1 && removedSocket.Sent.Count == 1, "seq 1 to both");

        // On another node the member was removed and seq 2 written; no hint and no event reached this node.
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 2, alice));
        ChatMessageRecord second = DeliveryTestKit.Message(Conversation, 2);
        kit.Reader.QueueRecent(new RecentPage([new RecentMessage(first, 2), new RecentMessage(second, 2)], null));

        long read = await kit.CatchUp.RunOnceAsync(ClusterLinkEventKind.LostUncontrolled, new CatchUpWindow(DateTime.UtcNow.AddSeconds(-10)), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => aliceSocket.Sent.Count == 2, "seq 2 to the member");
        await DeliveryTestKit.WaitUntilAsync(() => !kit.Delivery.PipelineOf(Conversation)!.IsBusy, "pipeline idle");

        Assert.Equal(2, read);
        Assert.Equal(["1", "2"], aliceSocket.Sent.Select(SeqOf));
        Assert.Contains("DELIVERY_PATH_CATCH_UP", aliceSocket.Sent.ElementAt(1), StringComparison.Ordinal);
        Assert.Single(removedSocket.Sent);
    }

    [Fact]
    public async Task QueueOverflow_IsScopedToTheConversationWhoseFramesItHolds()
    {
        await using var kit = new DeliveryTestKit(o => o.OutboundQueueCapacity = 8);
        var socket = new RecordingSocket();
        ClientConnection connection = kit.Connect(UuidV7.Shared.Next(), socket, startWriter: false);
        Guid c = UuidV7.Shared.Next();
        Guid d = UuidV7.Shared.Next();
        for (int i = 0; i < 4; i++)
        {
            Assert.True(connection.EnqueueShared(Frame(c, i + 1), c));
            Assert.True(connection.EnqueueShared(Frame(d, i + 1), d));
        }

        Assert.False(connection.EnqueueShared(Frame(c, 5), c));
        Assert.Equal(5, connection.QueuedFrames);

        Task writer = connection.RunOutboundAsync(CancellationToken.None);
        connection.RequestClose(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done");
        await writer.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(4, socket.Count(d.ToString("D")));
        string resync = Assert.Single(socket.Sent, s => s.Contains(c.ToString("D"), StringComparison.Ordinal));
        Assert.Contains("resyncRequired", resync, StringComparison.Ordinal);
        Assert.DoesNotContain("\"full\"", resync, StringComparison.Ordinal);

        // HI-1: the resync stands where the first dropped C frame stood, ahead of every frame queued after it
        // (a ReplayComplete among them would otherwise carry C's cursor past the dropped frames).
        Assert.Same(resync, socket.Sent.First());
    }

    [Fact]
    public async Task ReplayGate_ReleasesBufferedEventsAboveTheBound_AndAnOverflowResyncsOnlyThatConversation()
    {
        await using var kit = new DeliveryTestKit(o => o.ReplayLiveBufferCapacity = 3);
        Guid alice = UuidV7.Shared.Next();
        Guid other = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice));
        kit.Conversations.Set(DeliveryTestKit.Members(other, 1, alice));
        var socket = new RecordingSocket();
        ClientConnection connection = kit.Connect(alice, socket);
        using IReplayGate gate = kit.Delivery.ActivateLive(connection, [Conversation, other])!;

        await PublishAsync(kit, 5, membersRev: 1);
        await PublishAsync(kit, 6, membersRev: 1);
        await DeliveryTestKit.WaitUntilAsync(() => !kit.Delivery.PipelineOf(Conversation)!.IsBusy, "two events buffered");
        await PublishAsync(kit, 1, membersRev: 1, other);
        await PublishAsync(kit, 2, membersRev: 1, other);   // buffer full: the other conversation is lost
        await DeliveryTestKit.WaitUntilAsync(() => socket.Count("resyncRequired") == 1, "resync of the overflowing conversation");
        Assert.Contains(other.ToString("D"), Assert.Single(socket.Sent), StringComparison.Ordinal);
        Assert.False(gate.TryEnqueueReplay(other, ChatFrames.MessageAppended(DeliveryTestKit.Message(other, 1), DeliveryPath.Replay)));
        Assert.False(gate.Complete(other, 2, null));

        Assert.True(gate.TryEnqueueReplay(Conversation, ChatFrames.MessageAppended(DeliveryTestKit.Message(Conversation, 4), DeliveryPath.Replay)));
        Assert.True(gate.TryEnqueueReplay(Conversation, ChatFrames.MessageAppended(DeliveryTestKit.Message(Conversation, 5), DeliveryPath.Replay)));
        Assert.True(gate.Complete(Conversation, throughSeq: 5, throughRev: null));
        await PublishAsync(kit, 7, membersRev: 1);
        await DeliveryTestKit.WaitUntilAsync(() => socket.Sent.Count == 5, "replay 4, 5, buffered 6, live 7");

        Assert.Equal(["4", "5", "6", "7"], socket.Sent.Skip(1).Select(SeqOf));
    }

    [Fact]
    public async Task Presence_FollowsLocalConnectionsAndPeers_AndPublishesOnlyLocalTransitions()
    {
        await using var kit = new DeliveryTestKit();
        Guid watcher = UuidV7.Shared.Next();
        Guid user = UuidV7.Shared.Next();
        var watcherSocket = new RecordingSocket();
        ClientConnection watching = kit.ConnectLive(watcher, watcherSocket);
        IReadOnlyList<PresenceEntry>? snapshot = null;
        Assert.Equal(PresenceSubscribeResult.Accepted, kit.Presence.ReplaceSubscriptions(watching, [user], entries => snapshot = entries));
        Assert.Equal(PresenceStatus.Offline, Assert.Single(snapshot!).Status);

        ClientConnection userConnection = kit.ConnectLive(user);
        kit.Presence.OnPeerPresence("peer-1", snapshot: true, ClusterPresence.Users([user], []));
        kit.Delivery.OnConnectionClosed(userConnection);
        Assert.Equal(PresenceStatus.Online, kit.Presence.GetStatus(user));

        kit.Presence.OnPeerGone("peer-1");
        await DeliveryTestKit.WaitUntilAsync(() => watcherSocket.Sent.Count == 2, "online then offline");

        Assert.Contains("PRESENCE_STATUS_ONLINE", watcherSocket.Sent.First(), StringComparison.Ordinal);
        Assert.Contains("PRESENCE_STATUS_OFFLINE", watcherSocket.Sent.Last(), StringComparison.Ordinal);
        Assert.Equal(PresenceStatus.Offline, kit.Presence.GetStatus(user));
        Assert.Equal(["online", "offline"], kit.Bus.Presence
            .Where(p => p.Online.Contains(user) || p.Offline.Contains(user))
            .Select(p => p.Online.Contains(user) ? "online" : "offline"));
    }

    [Fact]
    public async Task APeerChange_ReachesOnlyTheMembersWhoSeeTheChangedMessage()
    {
        await using var kit = new DeliveryTestKit();
        Guid early = UuidV7.Shared.Next();
        Guid late = UuidV7.Shared.Next();
        kit.Conversations.Set(new ConversationMembersSnapshot(Conversation, ConversationType.Group, 1,
        [
            new MemberRecord(early, ConversationRole.Member, 1, DateTime.UtcNow),
            new MemberRecord(late, ConversationRole.Member, 10, DateTime.UtcNow),
        ]));
        var earlySocket = new RecordingSocket();
        var lateSocket = new RecordingSocket();
        kit.ConnectLive(early, earlySocket);
        kit.ConnectLive(late, lateSocket);

        // K7 on the mesh path: the header carries the changed message's seq, the frontier decides.
        foreach (long seq in new long[] { 3, 12 })
        {
            ChatMessageRecord changed = DeliveryTestKit.Message(Conversation, seq) with { Rev = seq };
            ServerFrame frame = ChatFrames.MessageChanged(changed);
            kit.Delivery.OnPeerEvent("peer-1", new ClusterEvent(EventKind.MessageChanged, Guid.Parse(frame.Id), Conversation,
                changed.Seq, changed.Rev, 1, [], null, EncodedFrame.Encode(frame)));
        }

        await DeliveryTestKit.WaitUntilAsync(() => earlySocket.Sent.Count == 2 && lateSocket.Sent.Count == 1, "changes delivered");
        Assert.Equal(12, FrameCodec.ParseServerFrame(Assert.Single(lateSocket.Sent)).MessageChanged.Message.Seq);
    }

    private static SequencedMessage Live(long seq) =>
        SequencedMessage.Live(seq, 1, EncodedFrame.Encode(ChatFrames.MessageAppended(DeliveryTestKit.Message(Conversation, seq))), DeliveryPath.Unspecified, 0);

    private static EncodedFrame Frame(Guid conversationId, long seq) =>
        EncodedFrame.Encode(ChatFrames.MessageAppended(DeliveryTestKit.Message(conversationId, seq)));

    private static ValueTask PublishAsync(DeliveryTestKit kit, long seq, long membersRev, Guid? conversationId = null) =>
        kit.Delivery.PublishAsync(
            new MessageAppendedEvent(DeliveryTestKit.Message(conversationId ?? Conversation, seq), membersRev, ChatEventOrigin.Live),
            CancellationToken.None);

    private static string SeqOf(string json)
    {
        ServerFrame frame = FrameCodec.ParseServerFrame(json);
        return frame.MessageAppended?.Message?.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-";
    }
}
