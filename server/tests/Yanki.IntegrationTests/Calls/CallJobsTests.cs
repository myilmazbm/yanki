using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.Data.Calls;
using Yanki.Data.Chat;
using Yanki.IntegrationTests.Data;
using Yanki.Server.CallJobs;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-jobs): the ring deadline, the re-announcement, the chains that run them, and the call card, against real
/// SQL on the fake clock (the media side is the small stand-in; the reconciliation's tests use the fake LiveKit).
/// </summary>
public sealed class CallJobsTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task The_deadline_rings_out_a_direct_call_once_and_its_card_moves_nobodys_cursor()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        (long lastBefore, Dictionary<Guid, (long Read, int Mentions)> before) = await kit.CursorsAsync(conversation, Ct);

        // Before the deadline the pass changes nothing (the re-announce is each node's own, P70).
        Assert.Equal(0, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
        Assert.Empty(kit.Hints.Published);

        fixture.Clock.Advance(call.RingDeadline!.Value - kit.Transitions.Now() + TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
        Assert.Equal(0, await kit.Ring.PassAsync(null, kit.Transitions, Ct));

        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Missed, CallParticipantState.Missed), (ended.State, ended.Outcome, ended.SeatOf(people[1])!.State));
        Assert.Contains(kit.Hints.Published, p => p.Call.CallId == call.CallId && p.Call.State == CallState.Ended);

        // One card: kind call, no body, sender the caller, the card in metadata; recorded on the call; published live.
        var card = Assert.Single(await kit.MessagesAsync(conversation, Ct));
        Assert.Equal(((byte)MessageKind.Call, people[0], (string?)null), (card.Kind, card.Sender, card.Body));
        CallCardRecord stored = CallCardForm.Decode(card.Metadata)!;
        Assert.Equal((call.CallId, CallKind.Direct, CallOutcome.Missed, 0), (stored.CallId, stored.Kind, stored.Outcome, stored.DurationSeconds));
        Assert.Equal(SqlCallCardWriter.KeyFor(people[0], call.CallId), card.Key);
        Assert.NotNull(ended.CardMessageId);
        MessageAppendedEvent live = Assert.Single(kit.Events.Published.OfType<MessageAppendedEvent>());
        Assert.Equal((ended.CardMessageId!.Value, MessageKind.Call, call.CallId), (live.Message.Id, live.Message.Kind, live.Message.Call!.CallId));

        // The seq moved by one; nobody's read cursor nor mention counter did, the starter's included (P12).
        (long lastAfter, Dictionary<Guid, (long Read, int Mentions)> after) = await kit.CursorsAsync(conversation, Ct);
        Assert.Equal(lastBefore + 1, lastAfter);
        Assert.Equal(before, after);
    }

    [RequiresSqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task In_a_group_one_member_answered_the_deadline_rings_out_the_others_and_the_call_goes_on_in_either_order(bool deadlineFirst)
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(3, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Group, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        DateTime deadline = call.RingDeadline!.Value;

        // The last rung member answers at the deadline: whichever comes first, the server's clock decides (P17): the row
        // is missed and the answer is a join of the live call.
        fixture.Clock.Advance(deadline - kit.Transitions.Now());
        CallTransitionResult late;
        if (deadlineFirst)
        {
            Assert.Equal(1, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
            Assert.Equal(CallParticipantState.Missed, (await kit.Store.ReadAsync(call.CallId, Ct))!.SeatOf(people[2])!.State);
            late = await kit.ActAsync(call, people[2], new CallAcceptEvent(people[2], Guid.NewGuid(), sessions[2]), Ct);
        }
        else
        {
            late = await kit.ActAsync(call, people[2], new CallAcceptEvent(people[2], Guid.NewGuid(), sessions[2]), Ct);
            Assert.Equal(0, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
        }

        Assert.Equal(CallAnswer.Ok, late.Answer);
        CallSnapshot stored = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Active, (DateTime?)null), (stored.State, stored.RingDeadline));
        Assert.Equal(CallParticipantState.Joined, stored.SeatOf(people[2])!.State);
        Assert.Empty(await kit.MessagesAsync(conversation, Ct));
    }

    [RequiresSqlServerFact]
    public async Task A_call_that_fails_in_the_ring_pass_does_not_stop_the_other_calls()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid first, Guid[] people1, Guid[] sessions1) = await kit.ConversationAsync(2, Ct);
        (Guid second, Guid[] people2, Guid[] sessions2) = await kit.ConversationAsync(2, Ct);
        CallSnapshot failing = await kit.RingAsync(first, CallKind.Direct, people1, sessions1, Ct);
        CallSnapshot other = await kit.RingAsync(second, CallKind.Direct, people2, sessions2, Ct);

        // The failing call has the earliest deadline, so it is read first in every pass; its ring-out's write fails, and
        // the pass still rings out the other.
        fixture.Clock.Advance(other.RingDeadline!.Value - kit.Transitions.Now() + TimeSpan.FromMilliseconds(1));
        var failingWrites = new CallTransitions(
            new WriteFailsFor(kit.Store, failing.CallId), kit.Get<ICallAccessStore>(), kit.Hints, kit.Get<IOptions<Core.Configuration.MediaOptions>>(),
            new ServiceCollection().BuildServiceProvider(), fixture.Clock, NullLogger<CallTransitions>.Instance);
        Assert.Equal(1, await kit.Ring.PassAsync(null, failingWrites, Ct));
        Assert.True((await kit.Store.ReadAsync(failing.CallId, Ct))!.IsLive);
        Assert.Equal(CallState.Ended, (await kit.Store.ReadAsync(other.CallId, Ct))!.State);

        // The next pass rings it out too (and leaves no ringing call to the class's other tests).
        Assert.Equal(1, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
        Assert.Equal(CallState.Ended, (await kit.Store.ReadAsync(failing.CallId, Ct))!.State);
    }

    /// <summary>The store whose guarded write of one call fails (a transient SQL error), every other member as it is.</summary>
    private sealed class WriteFailsFor(ICallStore inner, Guid callId) : ICallStore
    {
        public Task<CallApplyResult> ApplyAsync(CallSnapshot basis, CallDecision decision, DateTime now, CancellationToken cancellationToken) =>
            basis.CallId == callId ? throw new InvalidOperationException("The write failed (test).") : inner.ApplyAsync(basis, decision, now, cancellationToken);

        public Task<CallCreateResult> CreateAsync(NewCall request, CancellationToken cancellationToken) => inner.CreateAsync(request, cancellationToken);

        public Task<CallSnapshot?> ReadAsync(Guid callId, CancellationToken cancellationToken) => inner.ReadAsync(callId, cancellationToken);

        public Task<CallPlacement?> SetPlacementAsync(Guid callId, string? expectedNode, CallPlacement placement, CancellationToken cancellationToken) =>
            inner.SetPlacementAsync(callId, expectedNode, placement, cancellationToken);

        public Task<IReadOnlyList<LiveCallSummary>> ReadLiveCallsForUserAsync(Guid userId, CancellationToken cancellationToken) =>
            inner.ReadLiveCallsForUserAsync(userId, cancellationToken);

        public Task<IReadOnlyList<RingingCall>> ReadRingingAsync(DateTime dueBy, int max, CancellationToken cancellationToken) =>
            inner.ReadRingingAsync(dueBy, max, cancellationToken);

        public Task<IReadOnlyList<CallSnapshot>> ReadRingingPageAsync(RingingCursor? after, int max, CancellationToken cancellationToken) =>
            inner.ReadRingingPageAsync(after, max, cancellationToken);

        public Task<IReadOnlyList<LiveCallOnNode>> ReadLiveCallsOnNodeAsync(string nodeName, DateTime now, CancellationToken cancellationToken) =>
            inner.ReadLiveCallsOnNodeAsync(nodeName, now, cancellationToken);

        public Task<IReadOnlyList<LiveCallRead>> ReadLiveCallsAsync(LiveCallCursor? after, int max, DateTime now, CancellationToken cancellationToken) =>
            inner.ReadLiveCallsAsync(after, max, now, cancellationToken);

        public Task<IReadOnlyDictionary<string, int>> ReadNodeLoadsAsync(CancellationToken cancellationToken) => inner.ReadNodeLoadsAsync(cancellationToken);

        public Task<IReadOnlyList<Guid>> ReadUncardedAsync(DateTime endedBefore, int max, CancellationToken cancellationToken) =>
            inner.ReadUncardedAsync(endedBefore, max, cancellationToken);

        public Task<bool> SetCardMessageAsync(Guid callId, Guid messageId, CancellationToken cancellationToken) =>
            inner.SetCardMessageAsync(callId, messageId, cancellationToken);
    }

    [RequiresSqlServerFact]
    public async Task A_call_never_placed_is_never_announced_ends_by_its_deadline_and_gets_no_card()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct, place: false);
        Assert.Equal(0, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));

        // P20: the deadline applies as to any call (one expiry), silently: no card, only the mark; its end reaches only the
        // conversation (no seat change is published for a call nobody heard ring).
        Assert.Equal(1, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
        Assert.Equal(0, await kit.Ring.PassAsync(null, kit.Transitions, Ct));
        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Missed, (string?)null), (ended.State, ended.Outcome, ended.MediaNode));
        Assert.Empty(await kit.MessagesAsync(conversation, Ct));
        Assert.Equal(CallCards.NoCard, ended.CardMessageId);
        Assert.Empty(await kit.Store.ReadUncardedAsync(kit.Transitions.Now().AddMinutes(1), 10, Ct));
    }

    [RequiresSqlServerFact]
    public async Task A_meeting_never_placed_is_ended_as_failed_by_the_reconciliation_after_a_minute()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        DateTime now = kit.Transitions.Now();
        CallSnapshot meeting = (await kit.Store.CreateAsync(
            new NewCall(CallKind.Meeting, conversation, people[0], Guid.NewGuid(), sessions[0], null, false, null, null, [], now), Ct)).Call;
        var noGhosts = new HashSet<string>();

        // Within the minute a placement may still be running: left alone.
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Reconcile.PassAsync(noGhosts, Ct);
        Assert.True((await kit.Store.ReadAsync(meeting.CallId, Ct))!.IsLive);

        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Reconcile.PassAsync(noGhosts, Ct);
        CallSnapshot ended = (await kit.Store.ReadAsync(meeting.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Failed), (ended.State, ended.Outcome));
        Assert.Empty(await kit.MessagesAsync(conversation, Ct));
        Assert.Equal(CallCards.NoCard, ended.CardMessageId);
    }

    [RequiresSqlServerFact]
    public async Task The_card_is_written_once_under_a_repeated_end_two_writers_at_once_and_a_starter_who_left()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        fixture.Clock.Advance(TimeSpan.FromSeconds(75));

        // The caller left the conversation meanwhile: the card needs no membership. Its end and a repeated end.
        await kit.ExecAsync("DELETE FROM dbo.conversation_members WHERE conversation_id = @c AND user_id = @u;", Ct, ("@c", conversation), ("@u", people[0]));
        CallTransitionResult ended = await kit.Transitions.RunAsync(call.CallId, _ => new CallEndEvent(people[0]), Ct);
        CallTransitionResult again = await kit.Transitions.RunAsync(call.CallId, _ => new CallEndEvent(people[0]), Ct);
        Assert.Equal((true, false), (ended.Applied, again.Applied));

        // Two nodes write at once (the trigger of each, or the recovery beside a trigger), and the recovery after them.
        CallSnapshot snapshot = (await kit.Store.ReadAsync(call.CallId, Ct))! with { CardMessageId = null };
        string[] both = await Task.WhenAll(kit.Cards.WriteAsync(snapshot, Ct), kit.Cards.WriteAsync(snapshot, Ct));
        Assert.All(both, r => Assert.Equal("repeated", r));
        Assert.Equal(0, await kit.Cards.RecoverAsync(kit.Transitions.Now().AddMinutes(1), TimeSpan.Zero, 10, Ct));

        var card = Assert.Single(await kit.MessagesAsync(conversation, Ct));
        CallCardRecord stored = CallCardForm.Decode(card.Metadata)!;
        Assert.Equal((CallOutcome.Completed, 75, people[0]), (stored.Outcome, stored.DurationSeconds, card.Sender));
        Assert.Single(kit.Events.Published.OfType<MessageAppendedEvent>());

        // A second call of the same conversation, whose card's two writers race from the start: one card.
        CallSnapshot second = await kit.RingAsync(conversation, CallKind.Direct, [people[1], people[0]], [sessions[1], sessions[0]], Ct);
        CallSnapshot cancelled = (await new CallTransitions(
                kit.Store, kit.Get<ICallAccessStore>(), kit.Hints, kit.Get<IOptions<Core.Configuration.MediaOptions>>(),
                new ServiceCollection().BuildServiceProvider(), fixture.Clock, NullLogger<CallTransitions>.Instance)
            .RunAsync(second.CallId, _ => new CallCancelEvent(people[1]), Ct)).Call!;
        string[] raced = await Task.WhenAll(kit.Cards.WriteAsync(cancelled, Ct), kit.Cards.WriteAsync(cancelled, Ct), kit.Cards.WriteAsync(cancelled, Ct));
        Assert.Equal(["repeated", "repeated", "written"], raced.Order());
        Assert.Equal(2, (await kit.MessagesAsync(conversation, Ct)).Count);
    }

    [RequiresSqlServerFact]
    public async Task The_card_is_announced_beside_slow_media_calls_and_outlives_the_request_that_ended_the_call()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);

        // The leaver's page navigates away as it leaves, so its request is aborted while the media node is still asked to
        // delete the room; that node answers only once the card is out, or after ten seconds.
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Events.OnPublished = e =>
        {
            if (e is MessageAppendedEvent { Message.Kind: MessageKind.Call })
            {
                announced.TrySetResult();
            }
        };
        using var request = new CancellationTokenSource();
        var mediaAnswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.StandIn.OnDeleteRoom = async _ =>
        {
            await request.CancelAsync();
            Task first = await Task.WhenAny(announced.Task, Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, CancellationToken.None));
            mediaAnswered.TrySetResult(first == announced.Task);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => kit.Transitions.RunAsync(call.CallId, _ => new CallEndEvent(people[0]), request.Token));

        // The card went out while the media call was still running, and the aborted request did not take it along.
        Assert.True(await mediaAnswered.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System), "the card waited for the media calls");
        await announced.Task.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System);
        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        MessageAppendedEvent live = Assert.Single(kit.Events.Published.OfType<MessageAppendedEvent>());
        Assert.Equal((CallState.Ended, ended.CardMessageId), (ended.State, (Guid?)live.Message.Id));
        Assert.Single(await kit.MessagesAsync(conversation, Ct));
        Assert.Contains("delete media-1", kit.StandIn.Calls);
    }

    [RequiresSqlServerFact]
    public async Task An_end_committed_while_the_node_drains_still_sends_its_hints_card_and_room_deletion()
    {
        // The host signals ApplicationStopping before the drain, while Kestrel still serves requests and webhooks.
        using var lifetime = new DrainingLifetime();
        await using var kit = new CallJobsKit(fixture, lifetime: lifetime);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
        bool deletedLive = false;
        kit.StandIn.OnDeleteRoom = ct =>
        {
            deletedLive = !ct.IsCancellationRequested;
            return Task.CompletedTask;
        };

        Assert.True((await kit.Transitions.RunAsync(call.CallId, _ => new CallEndEvent(people[0]), Ct)).Applied);

        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Contains(kit.Hints.Published, h => h.Call.CallId == call.CallId && h.Call.State == CallState.Ended);
        MessageAppendedEvent live = Assert.Single(kit.Events.Published.OfType<MessageAppendedEvent>());
        Assert.Equal(ended.CardMessageId, (Guid?)live.Message.Id);
        Assert.Single(await kit.MessagesAsync(conversation, Ct));
        Assert.True(deletedLive, "the room deletion ran on a cancelled token");
    }

    /// <summary>A host that is draining: stopping is signalled, stopped is not yet.</summary>
    private sealed class DrainingLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public DrainingLifetime() => _stopping.Cancel();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication()
        {
        }

        public void Dispose()
        {
            _stopping.Dispose();
            _stopped.Dispose();
        }
    }

    [RequiresSqlServerFact]
    public async Task A_key_the_starters_client_took_first_does_not_keep_the_card_out()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);

        // The caller's own client sends a text message under the card's derived key before the call ends.
        var writer = fixture.Resolve<IChatMessageWriter>();
        AppendResult text = await writer.AppendAsync(new ChatAppendRequest(conversation, people[0], SqlCallCardWriter.KeyFor(people[0], call.CallId), "hi", null), Ct);
        Assert.Equal(AppendStatus.Appended, text.Status);

        await kit.Transitions.RunAsync(call.CallId, _ => new CallCancelEvent(people[0]), Ct);
        var messages = await kit.MessagesAsync(conversation, Ct);
        Assert.Equal([(byte)MessageKind.Text, (byte)MessageKind.Call], messages.Select(m => m.Kind));
        Assert.NotEqual(messages[0].Key, messages[1].Key);
    }

    [RequiresSqlServerFact]
    public async Task A_card_cannot_be_edited_by_anyone_and_is_deleted_and_reacted_to_like_any_message()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        CallSnapshot ended = (await kit.Transitions.RunAsync(call.CallId, _ => new CallCancelEvent(people[0]), Ct)).Call!;
        Guid card = (await kit.Store.ReadAsync(ended.CallId, Ct))!.CardMessageId!.Value;
        var writer = fixture.Resolve<IChatMessageWriter>();

        // Edit: forbidden (the sender's code) for its sender and for anyone else, whatever the body.
        foreach (Guid editor in people)
        {
            MessageWriteResult edit = await writer.EditAsync(
                new MessageEditRequest(conversation, card, editor, "edited", null, kit.Transitions.Now(), 0, new EveryoneMentionRule(0, Core.Identity.ConversationRoleRequirement.Nobody), 4_000), Ct);
            Assert.Equal(MessageWriteStatus.NotSender, edit.Status);
        }

        // A reaction is a reaction (the protocol does not change its rule); a delete by the sender empties the card, kind stays.
        MessageWriteResult reacted = await writer.ReactAsync(new ReactionWriteRequest(conversation, card, people[1], "\U0001F44D", true, 20, 4_000, kit.Transitions.Now()), Ct);
        Assert.Equal(MessageWriteStatus.Written, reacted.Status);
        DeleteResult deleted = await writer.DeleteAsync(conversation, card, people[0], Ct);
        Assert.Equal(DeleteStatus.Deleted, deleted.Status);
        var row = Assert.Single(await kit.MessagesAsync(conversation, Ct));
        Assert.Equal(((byte)MessageKind.Call, (string?)null), (row.Kind, row.Metadata));
    }

    [RequiresSqlServerFact]
    public async Task Two_nodes_run_one_chain_a_failed_pass_does_not_break_it_and_a_dead_owners_pass_is_taken_over_within_a_ring()
    {
        await using var kit = new CallJobsKit(fixture);
        IJobQueue jobs = kit.Get<IJobQueue>();
        var probe = new ProbePass("probe-" + Guid.NewGuid().ToString("N")[..8]) { FailFirst = true };
        var metrics = kit.Get<CallJobsMetrics>();
        var a = new CallJobChain(probe, jobs, new Node("node-a"), fixture.Clock, metrics, NullLogger.Instance);
        var b = new CallJobChain(probe, jobs, new Node("node-b"), fixture.Clock, metrics, NullLogger.Instance);

        // Sixty seconds of both nodes ticking every second: one pass per interval in the whole cluster, never two at once.
        for (int second = 0; second < 60; second++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.WhenAll(a.TickAsync(Ct), b.TickAsync(Ct));
            Assert.InRange(await LiveJobsAsync(probe.JobType), 1, 1);
        }

        Assert.InRange(probe.Runs, 60 / 4, 60 / 3 + 1);
        Assert.Equal(1, probe.MaxConcurrent);
        Assert.True(probe.Failed, "the first pass failed and the chain went on");

        // node-a claims the next pass and dies in the middle of it: node-b takes it over within a ring's length.
        fixture.Clock.Advance(probe.Interval);
        Assert.Single(await jobs.ClaimAsync("node-a", [probe.JobType], 1, Ct));
        int runs = probe.Runs;
        TimeSpan waited = TimeSpan.Zero;
        while (probe.Runs == runs && waited < TimeSpan.FromSeconds(30))
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            waited += TimeSpan.FromSeconds(1);
            await b.TickAsync(Ct);
        }

        Assert.True(probe.Runs > runs, "node-b took the dead node's pass over");
        Assert.True(waited <= probe.StaleClaim + probe.HousekeepingInterval + probe.PollInterval, $"taken over after {waited}");
        Assert.True(CallRingPass.StaleClaimSeconds + 2 + 1 < CallContract.MinRingSeconds, "the ring chain is taken over within the shortest ring");
    }

    private async Task<int> LiveJobsAsync(string type) =>
        await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.jobs WHERE type = @t AND state < 2;", Ct, new Microsoft.Data.SqlClient.SqlParameter("@t", type));

    private sealed class Node(string id) : INodeInfo
    {
        public string NodeId => id;

        public NodeRole Roles => NodeRole.Api;

        public string Version => "test";

        public string HostName => "test-host";

        public DateTimeOffset StartedAt => DateTimeOffset.UnixEpoch;
    }

    /// <summary>A pass that counts its runs and how many ran at once (each run holds a moment of real time).</summary>
    private sealed class ProbePass(string type) : CallJobPass
    {
        private int _running;
        private int _runs;

        public bool FailFirst { get; init; }

        public bool Failed { get; private set; }

        public int Runs => _runs;

        public int MaxConcurrent { get; private set; }

        public override string Name => "probe";

        public override string JobType => type;

        public override TimeSpan Interval => TimeSpan.FromSeconds(3);

        public override TimeSpan PollInterval => TimeSpan.FromSeconds(1);

        public override TimeSpan HousekeepingInterval => TimeSpan.FromSeconds(2);

        public override TimeSpan StaleClaim => TimeSpan.FromSeconds(6);

        public override TimeSpan Budget => TimeSpan.FromSeconds(4);

        public override async Task<string?> RunAsync(string state, CancellationToken cancellationToken)
        {
            int now = Interlocked.Increment(ref _running);
            MaxConcurrent = Math.Max(MaxConcurrent, now);
            try
            {
                await Task.Delay(20, cancellationToken);
                if (Interlocked.Increment(ref _runs) == 1 && FailFirst)
                {
                    Failed = true;
                    throw new InvalidOperationException("The first pass fails.");
                }

                return null;
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }
}
