using Microsoft.Extensions.Time.Testing;
using Yanki.Cluster.V1;
using Yanki.Core.Conversations;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Ids;
using Yanki.Protocol.V1;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>
/// M3 hints (docs/protocol.md "İpuçları (M3)", "Mesh (M3)"): who receives each one, locally and from a peer; the mesh
/// kind and class each is published with; their queue class on a full outbound queue; the per-team coalescing of
/// <c>TeamUpdated</c>; and the <c>gap_too_large</c> and <c>member_load_failed</c> resync reasons (P14 a).
/// </summary>
[Collection(DeliveryInstruments.Collection)]
public sealed class DeliveryHintTests
{
    private static readonly Guid Channel = UuidV7.Shared.Next();

    [Fact]
    public async Task OwnReactionsUpdated_GoesToEveryConnectionOfTheReactorOnly_AndToTheMeshAsAPersistentUserHint()
    {
        await using var kit = new DeliveryTestKit();
        (Guid alice, Guid bob) = (UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Channel, 1, alice, bob));
        RecordingSocket[] aliceSockets = [new(), new()];
        var bobSocket = new RecordingSocket();
        kit.ConnectLive(alice, aliceSockets[0]);
        kit.ConnectLive(alice, aliceSockets[1]);
        kit.ConnectLive(bob, bobSocket);

        await kit.Delivery.PublishAsync(new OwnReactionsUpdatedEvent(Channel, alice, UuidV7.Shared.Next(), 4, ["👍"]), CancellationToken.None);

        await DeliveryTestKit.WaitUntilAsync(() => aliceSockets.All(s => s.Count("ownReactionsUpdated") == 1), "both of alice's connections");
        Assert.Empty(bobSocket.Sent);
        ClusterEvent published = Assert.Single(kit.Bus.Published);
        Assert.Equal((EventKind.UserHint, false, 0L, 0L), (published.Kind, published.Ephemeral, published.Seq, published.Rev));
        Assert.Equal([alice], published.UserIds);
    }

    [Fact]
    public async Task ConversationUpdated_ReachesEveryMemberWhateverTheirFrontier_OrOneMembersConnections()
    {
        await using var kit = new DeliveryTestKit();
        (Guid early, Guid late, Guid outsider) = (UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(new ConversationMembersSnapshot(Channel, ConversationType.Channel, 2,
        [
            new MemberRecord(early, ConversationRole.Member, 1, DateTime.UtcNow),
            new MemberRecord(late, ConversationRole.Member, 1_000, DateTime.UtcNow),
        ]));
        var earlySocket = new RecordingSocket();
        var lateSocket = new RecordingSocket();
        var outsiderSocket = new RecordingSocket();
        kit.ConnectLive(early, earlySocket);
        kit.ConnectLive(late, lateSocket);
        kit.ConnectLive(outsider, outsiderSocket);

        await kit.Delivery.PublishAsync(new ConversationUpdatedEvent(Channel, ConversationUpdateScope.Members, 2, null), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => earlySocket.Sent.Count == 1 && lateSocket.Sent.Count == 1, "both members");

        await kit.Delivery.PublishAsync(new ConversationUpdatedEvent(Channel, ConversationUpdateScope.OneMember, 0, late), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => lateSocket.Sent.Count == 2, "the member's own settings");

        await Task.Delay(50);
        Assert.Single(earlySocket.Sent);
        Assert.Empty(outsiderSocket.Sent);
        ClusterEvent[] published = [.. kit.Bus.Published];
        Assert.Equal((EventKind.ConversationHint, 2L, false), (published[0].Kind, published[0].MembersRev, published[0].Ephemeral));
        Assert.Equal((EventKind.UserHint, false), (published[1].Kind, published[1].Ephemeral));
        Assert.Equal([late], published[1].UserIds);
    }

    [Fact]
    public async Task HintsFromAPeer_ReachTheirRecipients_AndAnUnknownKindIsDroppedQuietly()
    {
        await using var kit = new DeliveryTestKit();
        (Guid member, Guid departed, Guid other) = (UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Channel, 3, member));
        var memberSocket = new RecordingSocket();
        var departedSocket = new RecordingSocket();
        var otherSocket = new RecordingSocket();
        kit.ConnectLive(member, memberSocket);
        kit.ConnectLive(departed, departedSocket);
        kit.ConnectLive(other, otherSocket);

        // TeamUpdated of the team itself through the General channel, plus a user who just left the team.
        ServerFrame team = ChatFrames.TeamUpdated(UuidV7.Shared.Next());
        EncodedFrame teamBytes = EncodedFrame.FromUtf8(EncodedFrame.Encode(team).Utf8, ChatFrames.HintTypeTag(EncodedFrame.Encode(team).Utf8.Span), ephemeral: true);
        kit.Delivery.OnPeerEvent("peer-1", new ClusterEvent(EventKind.ConversationHint, Guid.Parse(team.Id), Channel, 0, 0, 3, [departed], null, teamBytes));

        ServerFrame own = ChatFrames.OwnReactionsUpdated(Channel, UuidV7.Shared.Next(), 2, []);
        kit.Delivery.OnPeerEvent("peer-1", new ClusterEvent(EventKind.UserHint, Guid.Parse(own.Id), Channel, 0, 0, 0, [other], null, EncodedFrame.Encode(own)));

        ServerFrame unknown = ChatFrames.ConversationUpdated(Channel);
        kit.Delivery.OnPeerEvent("peer-1", new ClusterEvent((EventKind)99, Guid.Parse(unknown.Id), Channel, 0, 0, 3, [member], null, EncodedFrame.Encode(unknown)));

        await DeliveryTestKit.WaitUntilAsync(
            () => memberSocket.Count("teamUpdated") == 1 && departedSocket.Count("teamUpdated") == 1 && otherSocket.Count("ownReactionsUpdated") == 1,
            "peer hints");
        await Task.Delay(50);
        Assert.Single(memberSocket.Sent);
        Assert.Single(otherSocket.Sent);
    }

    [Fact]
    public async Task OnAFullQueue_TeamUpdatedIsDroppedFirst_AndConversationUpdatedOverflowsIntoAResyncOfItsConversation()
    {
        await using var kit = new DeliveryTestKit(o => { o.OutboundQueueCapacity = 8; o.TeamUpdatedWindowMs = 0; });
        Guid alice = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Channel, 1, alice));
        var socket = new RecordingSocket();
        ClientConnection connection = kit.Connect(alice, socket, startWriter: false);
        kit.Delivery.ActivateLive(connection, []);
        for (int i = 0; i < 7; i++)
        {
            Assert.True(connection.EnqueueShared(EncodedFrame.Encode(ChatFrames.MessageAppended(DeliveryTestKit.Message(Channel, i + 1))), Channel));
        }

        // Above three quarters: the ephemeral hint is dropped, nothing else moves.
        await kit.Delivery.PublishAsync(new TeamUpdatedEvent(Channel, UuidV7.Shared.Next(), TeamUpdateScope.Users, 0, [alice]), CancellationToken.None);
        Assert.Equal(7, connection.QueuedFrames);

        // The eighth fits; the ninth (a persistent hint of the same conversation) does not and collapses the conversation.
        await kit.Delivery.PublishAsync(new OwnReactionsUpdatedEvent(Channel, alice, UuidV7.Shared.Next(), 1, ["👍"]), CancellationToken.None);
        await kit.Delivery.PublishAsync(new OwnReactionsUpdatedEvent(Channel, alice, UuidV7.Shared.Next(), 2, ["👍"]), CancellationToken.None);
        Assert.Equal(1, connection.QueuedFrames);

        Task writer = connection.RunOutboundAsync(CancellationToken.None);
        connection.RequestClose(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done");
        await writer.WaitAsync(TimeSpan.FromSeconds(10));
        ResyncRequired resync = FrameCodec.ParseServerFrame(Assert.Single(socket.Sent)).ResyncRequired;
        Assert.Equal([Channel.ToString("D")], resync.ConversationIds);
        Assert.True(kit.Bus.Published.Single(e => e.Frame.TypeTag == "teamUpdated").Ephemeral);
    }

    [Fact]
    public async Task TeamUpdated_GoesAtOnce_ThenOncePerWindowWithTheMergedRecipients()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var kit = new DeliveryTestKit(o => o.TeamUpdatedWindowMs = 2_000, time);
        Guid team = UuidV7.Shared.Next();
        (Guid member, Guid added, Guid removed) = (UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Channel, 5, member, added));
        var memberSocket = new RecordingSocket();
        var addedSocket = new RecordingSocket();
        var removedSocket = new RecordingSocket();
        kit.ConnectLive(member, memberSocket);
        kit.ConnectLive(added, addedSocket);
        kit.ConnectLive(removed, removedSocket);

        // The first change of the window goes at once: a user-scoped hint to the added member only.
        await kit.Delivery.PublishAsync(new TeamUpdatedEvent(Channel, team, TeamUpdateScope.Users, 0, [added]), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => addedSocket.Sent.Count == 1, "the first change");

        // Three more inside the window: the team renamed, a removal, the same rename again. Nothing goes yet.
        await kit.Delivery.PublishAsync(new TeamUpdatedEvent(Channel, team, TeamUpdateScope.Team, 5, []), CancellationToken.None);
        await kit.Delivery.PublishAsync(new TeamUpdatedEvent(Channel, team, TeamUpdateScope.Users, 0, [removed]), CancellationToken.None);
        await kit.Delivery.PublishAsync(new TeamUpdatedEvent(Channel, team, TeamUpdateScope.Team, 5, []), CancellationToken.None);
        await Task.Delay(50);
        Assert.Single(kit.Bus.Published);
        Assert.Empty(memberSocket.Sent);

        // The window closes: one broadcast through General with the removed user added, to everyone once.
        time.Advance(TimeSpan.FromMilliseconds(2_000));
        await DeliveryTestKit.WaitUntilAsync(
            () => memberSocket.Sent.Count == 1 && addedSocket.Sent.Count == 2 && removedSocket.Sent.Count == 1, "the merged broadcast");
        ClusterEvent merged = kit.Bus.Published.Last();
        Assert.Equal((EventKind.ConversationHint, Channel, 5L, true), (merged.Kind, merged.ConversationId, merged.MembersRev, merged.Ephemeral));
        Assert.Equal([removed], merged.UserIds);
        Assert.Equal(2, kit.Bus.Published.Count);

        // A window that closes with nothing pending ends; the next change goes at once again.
        time.Advance(TimeSpan.FromMilliseconds(2_000));
        await kit.Delivery.PublishAsync(new TeamUpdatedEvent(Channel, team, TeamUpdateScope.Users, 0, [member]), CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => memberSocket.Sent.Count == 2, "a change after the quiet window");
    }

    [Fact]
    public async Task AGapAboveTheFillLimit_IsCountedAsGapTooLarge()
    {
        await using var kit = new DeliveryTestKit(o => o.SequencerGapFillDelayMs = 10);
        Guid alice = UuidV7.Shared.Next();
        Guid conversation = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(conversation, 1, alice));
        var socket = new RecordingSocket();
        kit.ConnectLive(alice, socket);

        await kit.Delivery.PublishAsync(new MessageAppendedEvent(DeliveryTestKit.Message(conversation, 1), 1, ChatEventOrigin.Live), CancellationToken.None);
        await kit.Delivery.PublishAsync(new MessageAppendedEvent(DeliveryTestKit.Message(conversation, 1_500), 1, ChatEventOrigin.Live), CancellationToken.None);

        await DeliveryTestKit.WaitUntilAsync(() => socket.Count("resyncRequired") == 1, "the resync of the large gap");
        Assert.Equal(1, kit.Dump.Total(YankiInstruments.Delivery.ResyncRequired, new(YankiInstruments.Tags.Reason, DeliveryMetrics.Values.GapTooLarge)));
        Assert.Equal(0, kit.Reader.ForwardReads);
    }

    [Theory]
    [InlineData("appended", true)]
    [InlineData("changed", true)]
    [InlineData("membership", true)]
    [InlineData("conversation_hint", true)]
    [InlineData("team_hint", false)]
    public async Task AMemberListThatCannotBeRead_IsCountedAsMemberLoadFailed_ExceptForAnEphemeralHint(string kind, bool resyncs)
    {
        await using var kit = new DeliveryTestKit(o => o.TeamUpdatedWindowMs = 0);
        Guid alice = UuidV7.Shared.Next();
        Guid conversation = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(conversation, 1, alice));
        var socket = new RecordingSocket();
        kit.ConnectLive(alice, socket);

        // A cached list at members_rev 1; the event asks for 2 and every reload fails.
        Assert.NotNull(await kit.Cache.GetAtLeastAsync(conversation, 1, CancellationToken.None));
        kit.Conversations.Fail = true;
        int loadsBefore = kit.Conversations.Loads;
        ChatMessageRecord message = DeliveryTestKit.Message(conversation, 1);
        ChatEvent chatEvent = kind switch
        {
            "appended" => new MessageAppendedEvent(message, 2, ChatEventOrigin.Live),
            "changed" => new MessageChangedEvent(message, 2),
            "membership" => new MembershipChangedEvent(conversation, 2, [UuidV7.Shared.Next()], []),
            "conversation_hint" => new ConversationUpdatedEvent(conversation, ConversationUpdateScope.Members, 2, null),
            _ => new TeamUpdatedEvent(conversation, UuidV7.Shared.Next(), TeamUpdateScope.Team, 2, []),
        };
        await kit.Delivery.PublishAsync(chatEvent, CancellationToken.None);

        await DeliveryTestKit.WaitUntilAsync(() => kit.Conversations.Loads >= loadsBefore + 3, "three member loads");
        await DeliveryTestKit.WaitUntilAsync(() => !kit.Delivery.PipelineOf(conversation)!.IsBusy, "pipeline idle");
        double Reason(string reason) => kit.Dump.Total(YankiInstruments.Delivery.ResyncRequired, new(YankiInstruments.Tags.Reason, reason));
        if (resyncs)
        {
            await DeliveryTestKit.WaitUntilAsync(() => socket.Count("resyncRequired") == 1, "the conversation resync");
            ResyncRequired resync = FrameCodec.ParseServerFrame(Assert.Single(socket.Sent)).ResyncRequired;
            Assert.Equal([conversation.ToString("D")], resync.ConversationIds);
        }
        else
        {
            await Task.Delay(50);
            Assert.Empty(socket.Sent);
        }

        Assert.Equal(resyncs ? 1 : 0, Reason(DeliveryMetrics.Values.MemberLoadFailed));
        Assert.Equal(0, Reason(DeliveryMetrics.Values.GapFillFailed));
    }
}
