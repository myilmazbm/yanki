using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Yanki.Cluster.V1;
using Yanki.Core.Calls;
using Yanki.Core.Ids;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Protocol.V1;
using Yanki.Realtime.Connections;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Hub.Delivery;
using Yanki.Realtime.Protocol;
using DomainKind = Yanki.Core.Domain.CallKind;
using DomainOutcome = Yanki.Core.Domain.CallOutcome;
using DomainRole = Yanki.Core.Domain.CallParticipantRole;
using DomainSeatState = Yanki.Core.Domain.CallParticipantState;
using DomainState = Yanki.Core.Domain.CallState;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>
/// M5 (m5-calls; docs/protocol.md "Arama ipucu (T1)"): who gets a call hint and with which person's fields, and what a
/// full outbound queue makes of one (the queue's existing rule, unchanged: a resync of the call's conversation).
/// </summary>
[Collection(DeliveryInstruments.Collection)]
public sealed class CallHintTests
{
    private static readonly Guid Conversation = UuidV7.Shared.Next();

    [Fact]
    public async Task A_new_call_tells_each_person_their_own_state_and_nobody_else_the_seats_request()
    {
        await using var kit = new DeliveryTestKit();
        (Guid alice, Guid bob, Guid carol) = (UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice, bob, carol));
        var aliceSocket = new RecordingSocket();
        var bobSocket = new RecordingSocket();
        var carolSocket = new RecordingSocket();
        kit.ConnectLive(alice, aliceSocket);
        kit.ConnectLive(bob, bobSocket);
        kit.ConnectLive(carol, carolSocket);
        Guid seatRequest = Guid.NewGuid();
        CallSnapshot call = Call(DomainState.Ringing, alice, seatRequest, (bob, DomainSeatState.Ringing), (carol, DomainSeatState.Ringing));

        await Publisher(kit).PublishAsync(call, Created(call), CancellationToken.None);

        // Each person: their own hint; every member: the conversation's hint (no person's field).
        await DeliveryTestKit.WaitUntilAsync(() => new[] { aliceSocket, bobSocket, carolSocket }.All(s => s.Count("callHint") == 2), "two hints each");
        CallHint[] alices = Hints(aliceSocket);
        CallHint[] bobs = Hints(bobSocket);
        Assert.Contains(alices, h => h.OwnState == CallParticipantState.Joined && h.SeatRequestId == seatRequest.ToString("D"));
        Assert.Contains(bobs, h => h.OwnState == CallParticipantState.Ringing && h.RingRemainingMs > 0);
        Assert.Contains(bobs, h => h.OwnState == CallParticipantState.Unspecified);
        foreach (RecordingSocket other in new[] { bobSocket, carolSocket })
        {
            Assert.DoesNotContain(seatRequest.ToString("D"), string.Concat(other.Sent), StringComparison.Ordinal);
        }

        // On the mesh: one user hint per person (that person only), one conversation hint; persistent (the call has a conversation).
        ClusterEvent[] published = [.. kit.Bus.Published];
        Assert.Equal(3, published.Count(e => e.Kind == EventKind.UserHint));
        Assert.All(published.Where(e => e.Kind == EventKind.UserHint), e => Assert.Single(e.UserIds));
        ClusterEvent toConversation = Assert.Single(published, e => e.Kind == EventKind.ConversationHint);
        Assert.DoesNotContain(seatRequest.ToString("D"), System.Text.Encoding.UTF8.GetString(toConversation.Frame.Utf8.Span), StringComparison.Ordinal);
        Assert.All(published, e => Assert.False(e.Ephemeral));
        Assert.All(published, e => Assert.Equal(CallFrames.HintTypeTag, ChatFrames.HintTypeTag(e.Frame.Utf8.Span)));
    }

    [Fact]
    public async Task A_write_that_does_not_change_the_calls_state_tells_only_the_people_whose_row_changed()
    {
        await using var kit = new DeliveryTestKit();
        (Guid alice, Guid bob, Guid carol) = (UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice, bob, carol));
        var sockets = new[] { new RecordingSocket(), new RecordingSocket(), new RecordingSocket() };
        kit.ConnectLive(alice, sockets[0]);
        kit.ConnectLive(bob, sockets[1]);
        kit.ConnectLive(carol, sockets[2]);

        // A group call bob answered first (the state changed: everybody, carol still ringing) ...
        Guid bobsRequest = Guid.NewGuid();
        DateTime answered = DateTime.UtcNow;
        CallSnapshot active = Call(DomainState.Active, alice, Guid.NewGuid(), (bob, DomainSeatState.Joined), (carol, DomainSeatState.Ringing)) with
        {
            AnsweredAt = answered,
            Participants = [Seat(alice, DomainSeatState.Joined, Guid.NewGuid(), answered.AddSeconds(-5)), Seat(bob, DomainSeatState.Joined, bobsRequest, answered), Seat(carol, DomainSeatState.Ringing, null, null)],
        };
        CallSeatChange accepted = new(bob, DomainSeatState.Ringing, DomainSeatState.Joined, DomainRole.Participant, bobsRequest, Guid.NewGuid(), null, SeatTaken: true, null);
        await Publisher(kit).PublishAsync(active, [accepted], CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => sockets.All(s => s.Count("callHint") == 2), "the state change to everybody");
        CallHint carols = Assert.Single(Hints(sockets[2]), h => h.OwnState != CallParticipantState.Unspecified);
        Assert.Equal((CallState.Active, CallParticipantState.Ringing), (carols.State, carols.OwnState));
        Assert.Equal(string.Empty, carols.SeatRequestId);

        // ... then carol declines: only carol's row changed.
        CallSnapshot declined = active with { Version = active.Version + 1, Participants = [.. active.Participants.Select(p => p.UserId == carol ? p with { State = DomainSeatState.Declined } : p)] };
        CallSeatChange decline = new(carol, DomainSeatState.Ringing, DomainSeatState.Declined, DomainRole.Participant, null, null, null, SeatTaken: false, null);
        await Publisher(kit).PublishAsync(declined, [decline], CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => sockets[2].Count("callHint") == 3, "carol's own row");
        await Task.Delay(50);
        Assert.Equal(2, sockets[0].Count("callHint"));
        Assert.Equal(2, sockets[1].Count("callHint"));
    }

    [Fact]
    public async Task In_a_meeting_a_role_change_tells_only_its_person_and_people_coming_and_going_tell_nobody_else()
    {
        // P49: the person whose role changed learns it from a read that their own hint starts. The protocol's rule (a write
        // that changes one person's row tells that person, with the new version) holds for the co-host change made and
        // unmade, and a meeting in which people come and go sends nobody else a hint (no read wave).
        await using var kit = new DeliveryTestKit();
        (Guid host, Guid bob, Guid carol, Guid dave) = (UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, host, bob, carol, dave));
        var sockets = new Dictionary<Guid, RecordingSocket> { [host] = new(), [bob] = new(), [carol] = new(), [dave] = new() };
        foreach ((Guid user, RecordingSocket socket) in sockets)
        {
            kit.ConnectLive(user, socket);
        }

        DateTime now = DateTime.UtcNow;
        CallSeat Seated(Guid user, DomainRole role) => new(user, DomainSeatState.Joined, role, Guid.NewGuid(), Guid.NewGuid(), "PA_" + user.ToString("N"), now, null);
        var meeting = new CallSnapshot(
            Guid.NewGuid(), Conversation, DomainKind.Meeting, DomainState.Active, DomainOutcome.None, 1, host, now, now, null,
            null, false, null, null, "media-1", "RM_test", null,
            [Seated(host, DomainRole.Host), Seated(bob, DomainRole.Participant), Seated(carol, DomainRole.Participant)]);
        CallHintPublisher publisher = Publisher(kit);
        DateTime later = now.AddSeconds(5); // the steps come after the meeting began (not the instant it became active)
        // Every step waits for its own hint before the next one starts. The publisher only queues the hint on the
        // connection; the writer loop sends it later. A step that read the count while an earlier hint to the same person
        // was still queued would wait for a count the writer may pass in one stride (two sends between two polls).
        async Task<CallSnapshot> StepAsync(CallSnapshot call, CallEvent callEvent, Guid told, CallParticipantState ownState)
        {
            CallDecision decision = CallStateMachine.Decide(call, callEvent, later, CallRules.Default);
            Assert.Equal(CallAnswer.Ok, decision.Answer);
            CallSnapshot after = ApplyDecision(call, decision, later);
            int had = sockets[told].Count("callHint");
            await publisher.PublishAsync(after, decision.Changes, CancellationToken.None);
            await DeliveryTestKit.WaitUntilAsync(() => sockets[told].Count("callHint") > had, "the person's own hint");
            CallHint hint = Hints(sockets[told])[had];
            Assert.Equal((after.Version, CallState.Active, ownState), ((long)hint.Version, hint.State, hint.OwnState));
            return after;
        }

        // Dave joins and leaves twice: each time only his own devices are told.
        CallSnapshot call = meeting;
        for (int round = 0; round < 2; round++)
        {
            call = await StepAsync(call, new CallJoinEvent(dave, Guid.NewGuid(), Guid.NewGuid()), dave, CallParticipantState.Joined);
            call = await StepAsync(call, new CallLeaveEvent(dave), dave, CallParticipantState.Left);
        }

        await Task.Delay(50);
        Assert.Equal(4, sockets[dave].Count("callHint"));
        Assert.Equal(0, sockets[host].Count("callHint") + sockets[bob].Count("callHint") + sockets[carol].Count("callHint"));

        // Bob is made co-host, then not: bob's own hint each time (nothing it shows changed, its version is newer); nobody else.
        call = await StepAsync(call, new CallSetCohostEvent(host, bob, Cohost: true), bob, CallParticipantState.Joined);
        Assert.Equal(DomainRole.Cohost, call.SeatOf(bob)!.Role);
        call = await StepAsync(call, new CallSetCohostEvent(host, bob, Cohost: false), bob, CallParticipantState.Joined);
        Assert.Equal(DomainRole.Participant, call.SeatOf(bob)!.Role);
        await Task.Delay(50);
        Assert.Equal(2, sockets[bob].Count("callHint"));
        Assert.Equal(0, sockets[host].Count("callHint") + sockets[carol].Count("callHint"));
    }

    [Fact]
    public async Task A_call_hint_on_a_full_queue_becomes_a_resync_of_its_conversation()
    {
        await using var kit = new DeliveryTestKit(o => o.OutboundQueueCapacity = 8);
        Guid alice = UuidV7.Shared.Next();
        Guid bob = UuidV7.Shared.Next();
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice, bob));
        var socket = new RecordingSocket();
        ClientConnection connection = kit.Connect(bob, socket, startWriter: false);
        kit.Delivery.ActivateLive(connection, []);
        for (int i = 0; i < 8; i++)
        {
            Assert.True(connection.EnqueueShared(EncodedFrame.Encode(ChatFrames.MessageAppended(DeliveryTestKit.Message(Conversation, i + 1))), Conversation));
        }

        // The queue is full: bob's own hint of a new call does not fit and collapses the conversation (OutboundQueue's rule).
        CallSnapshot call = Call(DomainState.Ringing, alice, Guid.NewGuid(), (bob, DomainSeatState.Ringing));
        ((ICallLocalHints)Publisher(kit)).TellLocal(call, call.SeatOf(bob)!, DateTime.UtcNow);
        Assert.Equal(1, connection.QueuedFrames);

        Task writer = connection.RunOutboundAsync(CancellationToken.None);
        connection.RequestClose(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done");
        await writer.WaitAsync(TimeSpan.FromSeconds(10));
        ResyncRequired resync = FrameCodec.ParseServerFrame(Assert.Single(socket.Sent)).ResyncRequired;
        Assert.Equal([Conversation.ToString("D")], resync.ConversationIds);
    }

    [Fact]
    public async Task A_local_hint_goes_to_this_nodes_connections_only_and_to_nobody_once_the_ring_deadline_passed()
    {
        await using var kit = new DeliveryTestKit();
        (Guid alice, Guid bob, Guid carol) = (UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice, bob, carol));
        var sockets = new[] { new RecordingSocket(), new RecordingSocket(), new RecordingSocket() };
        kit.ConnectLive(alice, sockets[0]);
        kit.ConnectLive(bob, sockets[1]);
        kit.ConnectLive(carol, sockets[2]);

        // A group call bob answered while carol still rings: carol's ring to her connection here, nothing to the mesh (P70).
        CallSnapshot call = Call(DomainState.Active, alice, Guid.NewGuid(), (bob, DomainSeatState.Joined), (carol, DomainSeatState.Ringing));
        ICallLocalHints local = Publisher(kit);
        Assert.Equal(1, local.TellLocal(call, call.SeatOf(carol)!, DateTime.UtcNow));
        await DeliveryTestKit.WaitUntilAsync(() => sockets[2].Count("callHint") == 1, "carol's re-announce");
        Assert.Empty(kit.Bus.Published);

        // Past the deadline, before the deadline's write: a RINGING row with no time left is neither told nor repaired (the
        // link repair still tells the two seated people).
        CallSnapshot late = call with { RingDeadline = DateTime.UtcNow.AddSeconds(-1) };
        Assert.Equal(0, local.TellLocal(late, late.SeatOf(carol)!, DateTime.UtcNow));
        Assert.Equal(2, Publisher(kit).RepairLocal(late, DateTime.UtcNow));
        await DeliveryTestKit.WaitUntilAsync(() => sockets[0].Count("callHint") == 1 && sockets[1].Count("callHint") == 1, "the seated people's repair");
        await Task.Delay(50);
        Assert.Equal(1, sockets[2].Count("callHint"));
    }

    [Fact]
    public async Task A_call_whose_room_was_never_placed_is_told_to_nobody_and_its_end_only_to_its_conversation()
    {
        await using var kit = new DeliveryTestKit();
        (Guid alice, Guid bob) = (UuidV7.Shared.Next(), UuidV7.Shared.Next());
        kit.Conversations.Set(DeliveryTestKit.Members(Conversation, 1, alice, bob));
        var sockets = new[] { new RecordingSocket(), new RecordingSocket() };
        kit.ConnectLive(alice, sockets[0]);
        kit.ConnectLive(bob, sockets[1]);

        // P20: the start's request died (or failed) before the placement: no write's hint, re-announce or repair tells of it.
        CallSnapshot unplaced = Call(DomainState.Ringing, alice, Guid.NewGuid(), (bob, DomainSeatState.Ringing)) with { MediaNode = null, MediaRoomId = null };
        CallHintPublisher publisher = Publisher(kit);
        await publisher.PublishAsync(unplaced, Created(unplaced), CancellationToken.None);
        Assert.Equal(0, ((ICallLocalHints)publisher).TellLocal(unplaced, unplaced.SeatOf(bob)!, DateTime.UtcNow));
        Assert.Equal(0, publisher.RepairLocal(unplaced, DateTime.UtcNow));

        // It ends (failed placement, or its deadline): the conversation hint only, no person's own state (no missed call).
        CallSnapshot ended = unplaced with
        {
            Version = 2,
            State = DomainState.Ended,
            Outcome = DomainOutcome.Failed,
            RingDeadline = null,
            Participants = [.. unplaced.Participants.Select(p => p.State == DomainSeatState.Ringing ? p with { State = DomainSeatState.Missed } : p with { State = DomainSeatState.Left, SeatRequestId = null })],
        };
        await publisher.PublishAsync(ended, [], CancellationToken.None);
        await DeliveryTestKit.WaitUntilAsync(() => sockets.All(s => s.Count("callHint") == 1), "the end to the conversation");
        await Task.Delay(50);
        Assert.All(sockets, s => Assert.Equal((CallState.Ended, CallParticipantState.Unspecified), (Hints(s)[0].State, Hints(s)[0].OwnState)));
        Assert.All(sockets, s => Assert.Equal(1, s.Count("callHint")));
        Assert.DoesNotContain(kit.Bus.Published, e => e.Kind == EventKind.UserHint);
    }

    [Fact]
    public async Task A_failed_refresh_of_the_web_push_key_keeps_announcing_the_last_good_key()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var keys = new FlakyKeyStore();
        await using ServiceProvider services = new ServiceCollection()
            .AddSingleton<ICallWelcomeSource>(keys)
            .BuildServiceProvider();
        var announcement = new CallAnnouncement(services, time, NullLogger.Instance);

        string good = (await announcement.GetAsync(CancellationToken.None)).WebPushPublicKey!;
        Assert.NotEmpty(good);

        // The key's lifetime ends and the refresh fails: the stale key is announced while it runs and after it failed.
        keys.Fail = true;
        time.Advance(CallAnnouncement.KeyLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(good, (await announcement.GetAsync(CancellationToken.None)).WebPushPublicKey);
        await keys.Failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.Equal(good, (await announcement.GetAsync(CancellationToken.None)).WebPushPublicKey);
    }

    private sealed class FlakyKeyStore : ICallWelcomeSource
    {
        public bool Fail { get; set; }

        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CallsAvailable => true;

        public bool WebPushOperable => true;

        public ValueTask<byte[]?> GetWebPushPublicKeyAsync(CancellationToken cancellationToken)
        {
            if (Fail)
            {
                Failed.TrySetResult();
                throw new InvalidOperationException("transient");
            }

            byte[] key = new byte[65];
            key[0] = 4;
            return ValueTask.FromResult<byte[]?>(key);
        }

    }

    private static CallHintPublisher Publisher(DeliveryTestKit kit) => new(kit.Delivery, kit.TimeProvider, NullLogger<CallHintPublisher>.Instance);

    private static CallHint[] Hints(RecordingSocket socket) =>
        [.. socket.Sent.Where(s => s.Contains("callHint", StringComparison.Ordinal)).Select(s => FrameCodec.ParseServerFrame(s).CallHint)];

    private static CallSeat Seat(Guid user, DomainSeatState state, Guid? request, DateTime? joinedAt) =>
        new(user, state, DomainRole.Participant, request, request is null ? null : Guid.NewGuid(), null, joinedAt, null);

    private static CallSnapshot Call(DomainState state, Guid caller, Guid callerRequest, params (Guid User, DomainSeatState State)[] others)
    {
        DateTime now = DateTime.UtcNow;
        var seats = new List<CallSeat> { Seat(caller, DomainSeatState.Joined, callerRequest, now) };
        seats.AddRange(others.Select(o => Seat(o.User, o.State, o.State == DomainSeatState.Joined ? Guid.NewGuid() : null, null)));
        return new CallSnapshot(
            Guid.NewGuid(), Conversation, DomainKind.Group, state, DomainOutcome.None, 1, caller, now, null, null,
            now.AddSeconds(30), false, null, null, "media-1", "RM_test", null, seats);
    }

    /// <summary>The call as the store would leave it after <paramref name="decision"/> (the version one up).</summary>
    private static CallSnapshot ApplyDecision(CallSnapshot call, CallDecision decision, DateTime now)
    {
        Assert.True(decision.Write);
        var seats = call.Participants.ToDictionary(static p => p.UserId);
        foreach (CallSeatChange change in decision.Changes)
        {
            seats[change.UserId] = new CallSeat(
                change.UserId, change.To, change.Role, change.SeatRequestId, change.SeatSessionId, change.MediaSessionId,
                change.SeatTaken ? now : seats.GetValueOrDefault(change.UserId)?.JoinedAt, change.RemovedBy);
        }

        return call with { State = decision.State, Outcome = decision.Outcome, Version = call.Version + 1, Participants = [.. seats.Values] };
    }

    private static List<CallSeatChange> Created(CallSnapshot call) =>
        [.. call.Participants.Select(p => new CallSeatChange(p.UserId, null, p.State, p.Role, p.SeatRequestId, p.SeatSessionId, null, p.State == DomainSeatState.Joined, null))];
}
