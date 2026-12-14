using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Push;
using Yanki.Push;
using Yanki.Push.Rule;
using Yanki.Push.Sender;

namespace Yanki.UnitTests.Push;

/// <summary>
/// M5 (T15 a): the rule's table (docs/protocol.md "Push kuralı") row by row, and the per-device part that needs a clock:
/// the ten seconds a push waits while another device of the person is connected, and what a read or a sign-out in that
/// time does. The rows that need real connections, SQL and the two roles on separate nodes are in the integration suite
/// (<c>PushHostTests</c>).
/// </summary>
public sealed class PushRuleTests
{
    [Theory]
    // DM and group: every message at "all"; at "mentions" only a mention or everyone; never muted or at "none".
    [InlineData(ConversationType.Dm, NotifyLevel.All, false, false, false, true)]
    [InlineData(ConversationType.Group, NotifyLevel.All, false, false, false, true)]
    [InlineData(ConversationType.Group, NotifyLevel.Mentions, false, false, false, false)]
    [InlineData(ConversationType.Group, NotifyLevel.Mentions, false, true, false, true)]
    [InlineData(ConversationType.Group, NotifyLevel.Mentions, false, false, true, true)]
    [InlineData(ConversationType.Group, NotifyLevel.All, true, true, true, false)]
    [InlineData(ConversationType.Dm, NotifyLevel.None, false, true, false, false)]
    // Channel: a mention; everyone only at "all"; never muted or at "none".
    [InlineData(ConversationType.Channel, NotifyLevel.All, false, false, false, false)]
    [InlineData(ConversationType.Channel, NotifyLevel.Mentions, false, true, false, true)]
    [InlineData(ConversationType.Channel, NotifyLevel.All, false, false, true, true)]
    [InlineData(ConversationType.Channel, NotifyLevel.Mentions, false, false, true, false)]
    [InlineData(ConversationType.Channel, NotifyLevel.All, true, true, false, false)]
    [InlineData(ConversationType.Channel, NotifyLevel.None, false, true, true, false)]
    public void A_message_reaches_a_member_as_the_table_says(ConversationType type, NotifyLevel level, bool muted, bool mentioned, bool everyone, bool reaches) =>
        Assert.Equal(reaches, PushRule.MessageReaches(type, level, muted, mentioned, everyone));

    [Fact]
    public void A_missed_call_honours_mute_and_level()
    {
        Assert.True(PushRule.MissedCallReaches(NotifyLevel.Mentions, muted: false));
        Assert.False(PushRule.MissedCallReaches(NotifyLevel.All, muted: true));
        Assert.False(PushRule.MissedCallReaches(NotifyLevel.None, muted: false));
    }

    [Fact]
    public void The_stored_mention_list_is_read_as_the_data_model_writes_it()
    {
        Guid alice = Guid.NewGuid();
        Guid bob = Guid.NewGuid();
        byte[] stored = [1, .. alice.ToByteArray()];

        Assert.True(PushRule.Mentions(stored, alice, out bool everyone));
        Assert.True(everyone);
        Assert.False(PushRule.Mentions(stored, bob, out _));
        Assert.False(PushRule.Mentions(null, bob, out bool none));
        Assert.False(none);
    }

    [Fact]
    public async Task While_another_device_is_connected_a_push_waits_ten_seconds_and_a_read_or_a_sign_out_cancels_it()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        Guid conversation = Guid.NewGuid();
        Guid bob = Guid.NewGuid();
        var phone = new PushTarget(bob, Guid.NewGuid(), Guid.NewGuid(), "https://notify.example.net/1", new byte[65], new byte[16]);
        var laptop = new PushTarget(bob, Guid.NewGuid(), Guid.NewGuid(), "https://notify.example.net/2", new byte[65], new byte[16]);
        var source = new ScriptedSource();
        var subscriptions = new ListSubscriptions([phone, laptop]);
        var presence = new SetPresence { Online = { bob } };
        var queue = new ListQueue();
        var engine = new PushRuleEngine(source, subscriptions, presence, queue, new PushMetrics(), time, NullLogger<PushRuleEngine>.Instance);
        engine.Reset(Guid.Empty);

        // Two messages while bob's desktop is connected elsewhere: nothing goes at once.
        Guid read = Guid.CreateVersion7();
        Guid unread = Guid.CreateVersion7();
        source.Next = new MessagePage(
            [Row(read, conversation, 1, bob), Row(unread, conversation, 2, bob)], unread, 2);
        await engine.RunPassAsync(CancellationToken.None);
        Assert.Empty(queue.Work);
        Assert.Equal(4, engine.DelayedCount);

        // Bob reads the first; the laptop signs out (its subscription is gone from the live read).
        source.LastRead[(conversation, bob)] = 1;
        subscriptions.Targets = [phone];
        time.Advance(TimeSpan.FromSeconds(9));
        await engine.RunPassAsync(CancellationToken.None);
        Assert.Empty(queue.Work);
        time.Advance(PushContract.OtherDeviceDelay - TimeSpan.FromSeconds(9));
        await engine.RunPassAsync(CancellationToken.None);

        PushWork work = Assert.Single(queue.Work);
        Assert.Equal(phone.SessionId, work.Target.SessionId);
        Assert.Equal(unread, work.Payload.MessageId);
        Assert.Equal(0, engine.DelayedCount);
    }

    [Fact]
    public async Task Nobody_online_goes_at_once_a_connected_session_never()
    {
        var time = new FakeTimeProvider();
        Guid bob = Guid.NewGuid();
        var tab = new PushTarget(bob, Guid.NewGuid(), null, "https://notify.example.net/1", new byte[65], new byte[16]);
        var phone = new PushTarget(bob, Guid.NewGuid(), null, "https://notify.example.net/2", new byte[65], new byte[16]);
        var queue = new ListQueue();
        var presence = new SetPresence();
        presence.Here.Add(tab.SessionId);
        var source = new ScriptedSource();
        var engine = new PushRuleEngine(source, new ListSubscriptions([tab, phone]), presence, queue, new PushMetrics(), time, NullLogger<PushRuleEngine>.Instance);
        engine.Reset(Guid.Empty);
        Guid message = Guid.CreateVersion7();
        source.Next = new MessagePage([Row(message, Guid.NewGuid(), 5, bob)], message, 1);

        await engine.RunPassAsync(CancellationToken.None);

        Assert.Equal([phone.SessionId], queue.Work.Select(w => w.Target.SessionId));
        Assert.Equal(message, engine.Cursor);
    }

    [Fact]
    public async Task A_message_that_commits_after_a_later_one_was_read_is_pushed_by_the_late_read_once()
    {
        var time = new FakeTimeProvider();
        Guid bob = Guid.NewGuid();
        var phone = new PushTarget(bob, Guid.NewGuid(), null, "https://notify.example.net/1", new byte[65], new byte[16]);
        var queue = new ListQueue();
        var source = new ScriptedSource();
        var engine = new PushRuleEngine(source, new ListSubscriptions([phone]), new SetPresence(), queue, new PushMetrics(), time, NullLogger<PushRuleEngine>.Instance);
        engine.Reset(Guid.Empty);

        // The older id (made on a node whose clock is behind) commits after the newer one was read.
        Guid older = Guid.CreateVersion7(time.GetUtcNow());
        Guid newer = Guid.CreateVersion7(time.GetUtcNow().AddMilliseconds(5));
        Guid conversation = Guid.NewGuid();
        source.Next = new MessagePage([Row(newer, conversation, 2, bob)], newer, 1);
        source.LateIds.AddRange([older, newer]);
        source.ById[older] = Row(older, conversation, 1, bob);

        await engine.RunPassAsync(CancellationToken.None);
        await engine.RunPassAsync(CancellationToken.None);

        Assert.Equal([newer, older], queue.Work.Select(w => w.Payload.MessageId!.Value));
        Assert.Equal(1, engine.LateFound);
    }

    [Fact]
    public async Task A_ring_handed_over_with_the_job_is_not_rung_again_and_its_miss_is_told()
    {
        var time = new FakeTimeProvider();
        Guid bob = Guid.NewGuid();
        Guid call = Guid.NewGuid();
        Guid conversation = Guid.NewGuid();
        var phone = new PushTarget(bob, Guid.NewGuid(), null, "https://notify.example.net/1", new byte[65], new byte[16]);
        var queue = new ListQueue();
        var source = new ScriptedSource();
        source.Ringing.Add(new RingingRow(call, conversation, bob, time.GetUtcNow().UtcDateTime.AddSeconds(20), time.GetUtcNow().UtcDateTime));
        var engine = new PushRuleEngine(source, new ListSubscriptions([phone]), new SetPresence(), queue, new PushMetrics(), time, NullLogger<PushRuleEngine>.Instance);

        // The previous owner told the ring and handed the row over with its cursor.
        PushRuleWorker.RuleState handed = PushRuleWorker.ReadState(PushRuleWorker.WriteState(Guid.Empty, [(call, bob)], time.GetUtcNow(), TimeSpan.FromSeconds(-3)));
        Assert.Equal(TimeSpan.FromSeconds(-3), handed.Offset);
        engine.Reset(handed.After, handed.Ringing);
        await engine.RunPassAsync(CancellationToken.None);
        Assert.Empty(queue.Work);

        source.Ringing.Clear();
        source.Participants.Add(new ParticipantNow(call, bob, CallParticipantState.Missed, conversation, true, false, NotifyLevel.All));
        await engine.RunPassAsync(CancellationToken.None);

        PushWork work = Assert.Single(queue.Work);
        Assert.Equal(PushPayloadKind.MissedCall, work.Payload.Kind);
    }

    [Fact]
    public async Task A_job_without_an_owner_for_more_than_a_minute_starts_from_now_and_a_change_of_owner_continues()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        DateTimeOffset sqlNow = time.GetUtcNow();
        Guid bob = Guid.NewGuid();
        Guid call = Guid.NewGuid();
        Guid conversation = Guid.NewGuid();
        var phone = new PushTarget(bob, Guid.NewGuid(), null, "https://notify.example.net/1", new byte[65], new byte[16]);
        var source = new ScriptedSource { Start = Guid.CreateVersion7(sqlNow - PushRuleEngine.SettleMargin) };
        source.Participants.Add(new ParticipantNow(call, bob, CallParticipantState.Missed, conversation, true, false, NotifyLevel.All));
        var queue = new ListQueue();
        var engine = new PushRuleEngine(source, new ListSubscriptions([phone]), new SetPresence(), queue, new PushMetrics(), time, NullLogger<PushRuleEngine>.Instance);
        Guid stored = Guid.CreateVersion7(sqlNow.AddMinutes(-5));
        static ClaimedJob Claim(string payload, TimeSpan? idle) => new(Guid.NewGuid(), PushRuleWorker.JobType, payload, 2, 1_000) { Idle = idle };

        // A change of owner: the previous owner, its clock 30 s behind SQL Server's, last renewed 25 s ago; its stamp reads
        // as 55 s old and its offset brings it back to 25 s. The rule continues where it stopped, and the ring the
        // previous owner handed over is followed to its miss. (The payload's write time, two minutes old, is not read.)
        PushRuleWorker.RuleStart start = PushRuleWorker.StartOf(Claim(
            PushRuleWorker.WriteState(stored, [(call, bob)], sqlNow.AddMinutes(-2), TimeSpan.FromSeconds(-30)), TimeSpan.FromSeconds(55)));
        Assert.Equal(TimeSpan.FromSeconds(25), start.Unowned);
        Assert.False(start.StartedFromNow);
        engine.Reset(start.After, start.Ringing);
        await engine.RunPassAsync(CancellationToken.None);
        Assert.Equal(stored, source.ReadFrom[^1]);
        Assert.Equal(PushPayloadKind.MissedCall, Assert.Single(queue.Work).Payload.Kind);

        // Push was off, or nobody owned the job: 61 s. Nothing is replayed, from the cursor or from the rings.
        queue.Work.Clear();
        start = PushRuleWorker.StartOf(Claim(PushRuleWorker.WriteState(stored, [(call, bob)], sqlNow, TimeSpan.Zero), TimeSpan.FromSeconds(61)));
        Assert.True(start.StartedFromNow);
        engine.Reset(start.After, start.Ringing);
        await engine.RunPassAsync(CancellationToken.None);
        Assert.Equal(source.Start, source.ReadFrom[^1]);
        Assert.Empty(queue.Work);

        // A payload of an earlier build (a write time and no offset, or neither) is read on SQL Server's clock; a claim that
        // says nothing continues, as before P33.
        const string Earlier = "{\"After\":\"0193c3f0-0000-7000-8000-000000000000\",\"At\":\"2026-12-14T11:00:00+00:00\"}";
        Assert.False(PushRuleWorker.StartOf(Claim(Earlier, TimeSpan.FromSeconds(40))).StartedFromNow);
        Assert.True(PushRuleWorker.StartOf(Claim(Earlier, TimeSpan.FromSeconds(70))).StartedFromNow);
        Assert.False(PushRuleWorker.StartOf(Claim(Earlier, null)).StartedFromNow);
    }

    private static MessageCandidate Row(Guid message, Guid conversation, long seq, Guid recipient) =>
        new(message, conversation, seq, Guid.NewGuid(), ConversationType.Group, null, recipient, NotifyLevel.All);

    private sealed class ScriptedSource : IPushRuleSource
    {
        public MessagePage? Next { get; set; }

        public Dictionary<(Guid, Guid), long> LastRead { get; } = [];

        /// <summary>SQL Server's clock less the margin, as the start bound (P33 b compares the stored cursor with it).</summary>
        public Guid Start { get; set; } = Guid.Empty;

        /// <summary>Where each message read started.</summary>
        public List<Guid?> ReadFrom { get; } = [];

        public Task<Guid> ReadStartCursorAsync(TimeSpan margin, CancellationToken cancellationToken) => Task.FromResult(Start);

        public List<Guid> LateIds { get; } = [];

        public Dictionary<Guid, MessageCandidate> ById { get; } = [];

        public List<RingingRow> Ringing { get; } = [];

        public List<ParticipantNow> Participants { get; } = [];

        public Task<MessagePage> ReadMessagesAsync(Guid? after, Guid? upTo, TimeSpan margin, TimeSpan maxAge, int limit, CancellationToken cancellationToken)
        {
            ReadFrom.Add(after);
            MessagePage page = Next ?? new MessagePage([], null, 0);
            Next = null;
            return Task.FromResult(page);
        }

        public Task<IReadOnlyList<Guid>> ReadMessageIdsAsync(Guid after, Guid upTo, TimeSpan margin, TimeSpan maxAge, int limit, CancellationToken cancellationToken)
        {
            IReadOnlyList<Guid> ids = [.. LateIds.Where(id => PushRuleEngine.CompareIds(id, after) > 0 && PushRuleEngine.CompareIds(id, upTo) <= 0)];
            return Task.FromResult(ids);
        }

        public Task<MessagePage> ReadMessagesByIdAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
        {
            List<MessageCandidate> rows = [.. messageIds.Select(id => ById[id])];
            return Task.FromResult(new MessagePage(rows, rows.LastOrDefault()?.MessageId, rows.Count));
        }

        public Task<bool> IsRingingAsync(Guid callId, Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RingingRow>> ReadRingingAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RingingRow>>([.. Ringing]);

        public Task<IReadOnlyList<ParticipantNow>> ReadParticipantsAsync(IReadOnlyCollection<(Guid CallId, Guid UserId)> rows, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ParticipantNow>>([.. Participants.Where(p => rows.Contains((p.CallId, p.UserId)))]);

        public Task<IReadOnlyDictionary<(Guid ConversationId, Guid UserId), long>> ReadLastReadAsync(
            IReadOnlyCollection<(Guid ConversationId, Guid UserId)> memberships, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<(Guid ConversationId, Guid UserId), long>>(
                memberships.ToDictionary(m => m, m => LastRead.GetValueOrDefault((m.ConversationId, m.UserId))));
    }

    private sealed class ListSubscriptions(PushTarget[] targets) : IPushSubscriptionStore
    {
        public PushTarget[] Targets { get; set; } = targets;

        public Task<IReadOnlyList<PushTarget>> ReadForUsersAsync(IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PushTarget>>([.. Targets.Where(t => userIds.Contains(t.UserId))]);

        public Task<PushSubscriptionPut> PutAsync(PushSubscriptionRegistration registration, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RemoveAsync(Guid userId, string endpoint, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RemoveGoneAsync(string endpoint, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RemoveForSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RemoveForUserAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class SetPresence : IPushPresence
    {
        public HashSet<Guid> Online { get; } = [];

        public HashSet<Guid> Here { get; } = [];

        public bool IsUserOnline(Guid userId) => Online.Contains(userId);

        public bool IsSessionConnected(Guid sessionId) => Here.Contains(sessionId);
    }

    private sealed class ListQueue : IPushQueue
    {
        public List<PushWork> Work { get; } = [];

        public bool Queue(PushWork work)
        {
            Work.Add(work);
            return true;
        }
    }
}
