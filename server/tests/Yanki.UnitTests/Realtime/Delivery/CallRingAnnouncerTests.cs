using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Calls;
using Yanki.Core.Ids;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Hub.Delivery;
using DomainKind = Yanki.Core.Domain.CallKind;
using DomainOutcome = Yanki.Core.Domain.CallOutcome;
using DomainRole = Yanki.Core.Domain.CallParticipantRole;
using DomainSeatState = Yanki.Core.Domain.CallParticipantState;
using DomainState = Yanki.Core.Domain.CallState;

namespace Yanki.UnitTests.Realtime.Delivery;

/// <summary>
/// m5-ring-own-node (P70; docs/protocol.md "Arama ipucu (T1)", the server's rule (i)): the node's own re-announce over a
/// fake store, a fake delivery and the fake clock: whom it rings, the ring's stop, and what keeps the loop going.
/// </summary>
[Collection(DeliveryInstruments.Collection)]
public sealed class CallRingAnnouncerTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeStore _store = new();
    private readonly FakeLocal _local = new();

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task Rings_only_its_own_connections_and_never_an_unplaced_call_or_a_ring_past_its_deadline()
    {
        (Guid alice, Guid bob, Guid carol, Guid dave, Guid erin) = (Id(), Id(), Id(), Id(), Id());
        _local.Connect(alice, bob, dave, erin);
        CallSnapshot rung = Call(Now.AddSeconds(30), placed: true, (alice, DomainSeatState.Joined), (bob, DomainSeatState.Ringing), (carol, DomainSeatState.Ringing));
        _store.Put(rung);
        _store.Put(Call(Now.AddSeconds(30), placed: false, (alice, DomainSeatState.Joined), (dave, DomainSeatState.Ringing)));
        _store.Put(Call(Now.AddSeconds(-1), placed: true, (alice, DomainSeatState.Joined), (erin, DomainSeatState.Ringing)));

        AnnouncePass pass = await Announcer().PassAsync(CancellationToken.None);

        // bob only: carol has no connection here, alice is seated, dave's call is not placed, erin's ring is over.
        Assert.Equal((true, 3, 1), (pass.Complete, pass.Calls, pass.Announced));
        Told told = Assert.Single(_local.Told);
        Assert.Equal((rung.CallId, bob, DomainSeatState.Ringing), (told.CallId, told.UserId, told.State));
    }

    [Fact]
    public async Task A_stop_is_told_once_to_the_people_this_node_rang_and_then_forgotten()
    {
        (Guid alice, Guid bob, Guid carol, Guid dave) = (Id(), Id(), Id(), Id());
        _local.Connect(alice, bob, dave);
        CallRingAnnouncer announcer = Announcer();

        // A direct call ringing bob (carol rings elsewhere), and a group call ringing bob's colleague dave and carol.
        CallSnapshot direct = Call(Now.AddSeconds(30), placed: true, (alice, DomainSeatState.Joined), (bob, DomainSeatState.Ringing), (carol, DomainSeatState.Ringing));
        CallSnapshot group = Call(Now.AddSeconds(31), placed: true, (alice, DomainSeatState.Joined), (dave, DomainSeatState.Ringing), (carol, DomainSeatState.Ringing));
        _store.Put(direct);
        _store.Put(group);
        await announcer.PassAsync(CancellationToken.None);
        Assert.Equal(2, announcer.Remembered);

        // The direct call is cancelled (it leaves the ringing index); dave accepts elsewhere while carol still rings (the
        // group call stays in the index without dave's row).
        _store.Put(direct with
        {
            Version = 2, State = DomainState.Ended, Outcome = DomainOutcome.Cancelled, RingDeadline = null,
            Participants = [.. direct.Participants.Select(p => p.State == DomainSeatState.Ringing ? p with { State = DomainSeatState.Missed } : p with { State = DomainSeatState.Left })],
        });
        _store.Put(group with
        {
            Version = 2, State = DomainState.Active,
            Participants = [.. group.Participants.Select(p => p.UserId == dave ? p with { State = DomainSeatState.Joined, SeatRequestId = Guid.NewGuid() } : p)],
        });
        _local.Told.Clear();
        AnnouncePass second = await announcer.PassAsync(CancellationToken.None);

        // Each person's present state, once, to this node's connections; carol (never rung here) is told nothing.
        Assert.Equal(2, second.Stops);
        Assert.Equal(
            [(group.CallId, dave, DomainSeatState.Joined, 2L), (direct.CallId, bob, DomainSeatState.Missed, 2L)],
            _local.Told.Select(t => (t.CallId, t.UserId, t.State, t.Version)).OrderBy(t => t.Item3));
        Assert.Equal(0, announcer.Remembered);

        _local.Told.Clear();
        await announcer.PassAsync(CancellationToken.None);
        Assert.Empty(_local.Told);
    }

    [Fact]
    public async Task Without_a_connection_or_while_draining_it_reads_nothing_and_forgets()
    {
        Guid bob = Id();
        bool draining = false;
        CallRingAnnouncer announcer = Announcer(() => draining);
        _store.Put(Call(Now.AddSeconds(30), placed: true, (Id(), DomainSeatState.Joined), (bob, DomainSeatState.Ringing)));

        Assert.False((await announcer.PassAsync(CancellationToken.None)).Read);
        Assert.Equal(0, _store.Pages);

        _local.Connect(bob);
        await announcer.PassAsync(CancellationToken.None);
        Assert.Equal((1, 1), (_store.Pages, announcer.Remembered));

        draining = true;
        Assert.False((await announcer.PassAsync(CancellationToken.None)).Read);
        Assert.Equal((1, 0), (_store.Pages, announcer.Remembered));
    }

    [Fact]
    public async Task A_failing_read_does_not_end_the_loop()
    {
        Guid bob = Id();
        _local.Connect(bob);
        _store.Put(Call(Now.AddSeconds(30), placed: true, (Id(), DomainSeatState.Joined), (bob, DomainSeatState.Ringing)));
        _store.FailNext = 2;
        using var stop = new CancellationTokenSource();
        Task loop = Announcer().RunAsync(stop.Token);

        // Two passes fail; the third rings bob. The loop waits on the fake clock between passes.
        for (int i = 0; i < 200 && _local.Told.IsEmpty; i++)
        {
            _time.Advance(CallRingAnnouncer.MinRest);
            await Task.Delay(10);
        }

        Assert.Equal(DomainSeatState.Ringing, Assert.Single(_local.Told).State);
        Assert.Equal(3, _store.Pages);
        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_dropped_link_runs_a_pass_at_once_and_its_rows_get_their_stop()
    {
        Guid bob = Id();
        _local.Connect(bob);
        using var stop = new CancellationTokenSource();
        CallRingAnnouncer announcer = Announcer();
        Task loop = announcer.RunAsync(stop.Token);
        await WaitAsync(() => _store.Pages == 1, "the first pass");

        // A ring reached bob through the mesh link after that pass; the link drops: a pass runs at once (the clock stands).
        CallSnapshot call = Call(Now.AddSeconds(30), placed: true, (Id(), DomainSeatState.Joined), (bob, DomainSeatState.Ringing));
        _store.Put(call);
        announcer.RequestPass();
        await WaitAsync(() => _store.Pages == 2 && !_local.Told.IsEmpty, "the pass the dropped link asked for");

        // The call is cancelled while the link is down: the next pass tells bob's device.
        _store.Put(call with { Version = 2, State = DomainState.Ended, Outcome = DomainOutcome.Cancelled, RingDeadline = null, Participants = [.. call.Participants.Select(p => p with { State = DomainSeatState.Missed })] });
        for (int i = 0; i < 200 && !_local.Told.Any(t => t.State == DomainSeatState.Missed); i++)
        {
            _time.Advance(CallRingAnnouncer.MinRest);
            await Task.Delay(10);
        }

        Assert.Contains(_local.Told, t => t.CallId == call.CallId && t.State == DomainSeatState.Missed && t.Version == 2);
        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(ClusterLinkEventKind.LostUncontrolled)]
    [InlineData(ClusterLinkEventKind.Gap)]
    public async Task A_link_lost_or_ended_by_a_gap_runs_the_nodes_pass_at_once_through_the_link_repair(ClusterLinkEventKind kind)
    {
        Guid bob = Id();
        _local.Connect(bob);
        CallRingAnnouncer announcer = Announcer();
        await using var kit = new DeliveryTestKit(timeProvider: _time);
        await using ServiceProvider services = new ServiceCollection().AddSingleton(announcer).BuildServiceProvider();
        var repair = new CallLinkRepair(
            kit.Delivery,
            new CallHintPublisher(kit.Delivery, _time, NullLogger<CallHintPublisher>.Instance),
            services,
            _time,
            NullLogger<CallLinkRepair>.Instance);
        using var stop = new CancellationTokenSource();
        Task loop = announcer.RunAsync(stop.Token);
        await WaitAsync(() => _store.Pages == 1, "the first pass");

        // The mesh reports the link's loss; the clock stands, so only the request can run the next pass.
        _store.Put(Call(Now.AddSeconds(30), placed: true, (Id(), DomainSeatState.Joined), (bob, DomainSeatState.Ringing)));
        repair.OnLinkEvent(new ClusterLinkEvent("node-b", "incarnation-1", kind, null));
        await WaitAsync(() => _store.Pages == 2 && announcer.Remembered == 1, "the pass the link's loss asked for");

        await stop.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_call_whose_hint_fails_every_time_never_stops_the_others_or_their_stops()
    {
        (Guid bob, Guid carol, Guid dave) = (Id(), Id(), Id());
        _local.Connect(bob, carol, dave);
        CallRingAnnouncer announcer = Announcer();
        CallSnapshot before = Call(Now.AddSeconds(29), placed: true, (Id(), DomainSeatState.Joined), (dave, DomainSeatState.Ringing));
        CallSnapshot broken = Call(Now.AddSeconds(30), placed: true, (Id(), DomainSeatState.Joined), (bob, DomainSeatState.Ringing));
        CallSnapshot after = Call(Now.AddSeconds(31), placed: true, (Id(), DomainSeatState.Joined), (carol, DomainSeatState.Ringing));
        _store.Put(before);
        _store.Put(broken);
        _store.Put(after);
        await announcer.PassAsync(CancellationToken.None);

        // From now on every hint of the middle call throws; the first call is cancelled.
        _local.Failing.Add(broken.CallId);
        _store.Put(before with { Version = 2, State = DomainState.Ended, Outcome = DomainOutcome.Cancelled, RingDeadline = null, Participants = [.. before.Participants.Select(p => p with { State = DomainSeatState.Missed })] });
        _local.Told.Clear();
        AnnouncePass pass = await announcer.PassAsync(CancellationToken.None);

        // The pass completes: the call after the broken one rings on, and the cancelled one's stop is told.
        Assert.Equal((true, 2, 1, 1), (pass.Complete, pass.Calls, pass.Announced, pass.Stops));
        Assert.Equal(
            [(after.CallId, DomainSeatState.Ringing), (before.CallId, DomainSeatState.Missed)],
            _local.Told.Select(t => (t.CallId, t.State)).OrderBy(t => t.State));
    }

    [Fact]
    public async Task A_pass_past_its_budget_ends_and_the_next_starts_with_the_calls_it_missed()
    {
        _local.Everyone = true;
        var calls = new List<CallSnapshot>();
        for (int i = 0; i < 1_200; i++)
        {
            CallSnapshot call = Call(Now.AddSeconds(10).AddMilliseconds(i * 10), placed: true, (Id(), DomainSeatState.Joined), (Id(), DomainSeatState.Ringing));
            calls.Add(call);
            _store.Put(call);
        }

        CallRingAnnouncer announcer = Announcer();

        // The first page takes the whole budget: the pass ends after it, unfinished.
        _store.OnPage = () => _time.Advance(CallRingAnnouncer.Budget);
        AnnouncePass first = await announcer.PassAsync(CancellationToken.None);
        Assert.Equal((false, CallRingAnnouncer.PageSize), (first.Complete, first.Calls));

        // The next pass starts after the last call read, reads to the end, then the start up to there: every call once.
        _store.OnPage = null;
        _local.Told.Clear();
        AnnouncePass second = await announcer.PassAsync(CancellationToken.None);
        Assert.Equal((true, 1_200, 1_200), (second.Complete, second.Calls, second.Announced));
        Assert.Equal(calls[CallRingAnnouncer.PageSize].CallId, _local.Told.First().CallId);
        Assert.Equal(1_200, _local.Told.Select(t => t.CallId).Distinct().Count());
    }

    private CallRingAnnouncer Announcer(Func<bool>? draining = null) =>
        new(_local, () => _store, draining ?? (() => false), _time, null, NullLogger.Instance);

    private static Guid Id() => UuidV7.Shared.Next();

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), what);
    }

    private CallSnapshot Call(DateTime deadline, bool placed, params (Guid User, DomainSeatState State)[] seats) =>
        new(
            UuidV7.Shared.Next(), Guid.NewGuid(), DomainKind.Group, DomainState.Ringing, DomainOutcome.None, 1, seats[0].User, Now, null, null,
            deadline, false, null, null, placed ? "media-1" : null, placed ? "RM_test" : null, null,
            [.. seats.Select(s => new CallSeat(s.User, s.State, DomainRole.Participant, s.State == DomainSeatState.Joined ? Guid.NewGuid() : null, null, null, null, null))]);

    private sealed record Told(Guid CallId, Guid UserId, DomainSeatState State, long Version);

    /// <summary>The delivery: who is connected here, and every local hint (as the publisher decides it).</summary>
    private sealed class FakeLocal : ICallLocalHints
    {
        private readonly HashSet<Guid> _connected = [];

        public bool Everyone { get; set; }

        public ConcurrentQueue<Told> Told { get; } = new();

        public int ConnectedUsers => Everyone ? int.MaxValue : _connected.Count;

        public void Connect(params Guid[] users) => _connected.UnionWith(users);

        public bool IsConnected(Guid userId) => Everyone || _connected.Contains(userId);

        public HashSet<Guid> Failing { get; } = [];

        public int TellLocal(CallSnapshot snapshot, CallSeat seat, DateTime now)
        {
            if (Failing.Contains(snapshot.CallId))
            {
                throw new InvalidOperationException("The hint could not be encoded (test).");
            }

            if (!IsConnected(seat.UserId) || !CallHintPublisher.Announced(snapshot) || CallHintPublisher.RingOver(snapshot, seat, now))
            {
                return 0;
            }

            Told.Enqueue(new Told(snapshot.CallId, seat.UserId, seat.State, snapshot.Version));
            return 1;
        }
    }

    /// <summary>The two reads the announcer makes, over calls kept in memory in the ringing index's order.</summary>
    private sealed class FakeStore : ICallStore
    {
        private readonly Dictionary<Guid, CallSnapshot> _calls = [];

        public int Pages { get; private set; }

        public int FailNext { get; set; }

        public Action? OnPage { get; set; }

        public void Put(CallSnapshot call) => _calls[call.CallId] = call;

        public Task<IReadOnlyList<RingingRead>> ReadRingingPageAsync(RingingCursor? after, int max, CancellationToken cancellationToken)
        {
            Pages++;
            if (FailNext > 0)
            {
                FailNext--;
                throw new InvalidOperationException("The read failed (test).");
            }

            OnPage?.Invoke();
            IReadOnlyList<RingingRead> page =
            [
                .. _calls.Values
                    .Where(c => c.IsLive && c.RingDeadline is not null)
                    .Where(c => after is null || RingingCursor.Compare(c.RingDeadline!.Value, c.CallId, after) > 0)
                    .OrderBy(c => c.RingDeadline)
                    .ThenBy(c => new System.Data.SqlTypes.SqlGuid(c.CallId))
                    .Take(max)
                    .Select(c => new RingingRead(
                        c with { Participants = [.. c.Participants.Where(p => p.State == DomainSeatState.Ringing)] },
                        new RingingCursor(c.RingDeadline!.Value, c.CallId))),
            ];
            return Task.FromResult(page);
        }

        public Task<CallSnapshot?> ReadAsync(Guid callId, CancellationToken cancellationToken) => Task.FromResult(_calls.GetValueOrDefault(callId));

        public Task<CallCreateResult> CreateAsync(NewCall request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CallApplyResult> ApplyAsync(CallSnapshot basis, CallDecision decision, DateTime now, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CallPlacement?> SetPlacementAsync(Guid callId, string? expectedNode, CallPlacement placement, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<LiveCallSummary>> ReadLiveCallsForUserAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RingingCall>> ReadRingingAsync(DateTime dueBy, int max, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<LiveCallOnNode>> ReadLiveCallsOnNodeAsync(string nodeName, DateTime now, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<LiveCallRead>> ReadLiveCallsAsync(LiveCallCursor? after, int max, DateTime now, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, int>> ReadNodeLoadsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> ReadUncardedAsync(DateTime endedBefore, int max, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SetCardMessageAsync(Guid callId, Guid messageId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
