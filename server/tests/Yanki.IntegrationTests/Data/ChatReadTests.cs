using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The M2 read paths against a real SQL Server, on one conversation with a member added without history (K7) and
/// two deletions (one visible to that member, one not): the authoritative ranges of history and changes, the sync
/// row, and the delivery reads (gap fill, catch-up window, replay).
/// </summary>
public sealed class ChatReadTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly List<ChatMessageRecord> _messages = [];
    private Guid _conversationId;
    private Guid _owner;
    private Guid _member;
    private Guid _late;
    private Guid _outsider;
    private DateTime _startedUtc;

    private IConversationReader Reader => fixture.Resolve<IConversationReader>();

    private IDeliveryReader Delivery => fixture.Resolve<IDeliveryReader>();

    /// <summary>
    /// Seq 1..10, then <c>_late</c> joins without history (V = 11), then 11..15; seq 12 is deleted (rev 1), then
    /// seq 3 (rev 2, outside <c>_late</c>'s visibility).
    /// </summary>
    public async Task InitializeAsync()
    {
        if (YankiDatabaseFixture.SkipDatabaseTests)
        {
            return;
        }

        _startedUtc = DateTime.UtcNow.AddSeconds(-1);
        Guid[] users = await fixture.CreateUsersAsync(4, $"reads-{Guid.NewGuid():N}-", Ct);
        (_owner, _member, _late, _outsider) = (users[0], users[1], users[2], users[3]);
        var conversations = fixture.Resolve<IConversationWriter>();
        var writer = fixture.Resolve<IChatMessageWriter>();

        _conversationId = (await conversations.CreateGroupAsync(new GroupCreateRequest(_owner, Guid.NewGuid(), [_member], "reads"), Ct)).Conversation!.Id;
        for (int i = 1; i <= 15; i++)
        {
            if (i == 11)
            {
                await conversations.AddMembersAsync(_conversationId, _owner, [_late], includeHistory: false, maxMembers: 250, Ct);
            }

            AppendResult result = await writer.AppendAsync(new ChatAppendRequest(_conversationId, _owner, Guid.NewGuid(), $"m{i}", null), Ct);
            _messages.Add(result.Message!);
        }

        await writer.DeleteAsync(_conversationId, _messages[11].Id, _owner, Ct);
        await writer.DeleteAsync(_conversationId, _messages[2].Id, _owner, Ct);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [RequiresSqlServerFact]
    public async Task History_pages_report_their_authoritative_range_within_the_visibility_frontier()
    {
        HistoryPage latest = (await Reader.ReadHistoryAsync(_conversationId, _member, new HistoryQuery(HistoryDirection.Latest, 0, 4), Ct))!;
        Assert.Equal([12L, 13, 14, 15], latest.Messages.Select(m => m.Seq));
        Assert.Equal((12L, 15L, true), (latest.RangeFrom, latest.RangeTo, latest.HasMore));
        Assert.Null(latest.Messages[0].Body);
        Assert.Equal(1, latest.Messages[0].Rev);

        HistoryPage lateLatest = (await Reader.ReadHistoryAsync(_conversationId, _late, new HistoryQuery(HistoryDirection.Latest, 0, 10), Ct))!;
        Assert.Equal([11L, 12, 13, 14, 15], lateLatest.Messages.Select(m => m.Seq));
        Assert.Equal((11L, 15L, false), (lateLatest.RangeFrom, lateLatest.RangeTo, lateLatest.HasMore));

        HistoryPage before = (await Reader.ReadHistoryAsync(_conversationId, _late, new HistoryQuery(HistoryDirection.Before, 12, 10), Ct))!;
        Assert.Equal([11L], before.Messages.Select(m => m.Seq));
        Assert.Equal((11L, 11L, false), (before.RangeFrom, before.RangeTo, before.HasMore));

        HistoryPage after = (await Reader.ReadHistoryAsync(_conversationId, _member, new HistoryQuery(HistoryDirection.After, 13, 1), Ct))!;
        Assert.Equal([14L], after.Messages.Select(m => m.Seq));
        Assert.Equal((14L, 14L, true), (after.RangeFrom, after.RangeTo, after.HasMore));

        HistoryPage lateAfter = (await Reader.ReadHistoryAsync(_conversationId, _late, new HistoryQuery(HistoryDirection.After, 0, 50), Ct))!;
        Assert.Equal((11L, 15L, false), (lateAfter.RangeFrom, lateAfter.RangeTo, lateAfter.HasMore));
        Assert.Equal(5, lateAfter.Messages.Count);

        HistoryPage empty = (await Reader.ReadHistoryAsync(_conversationId, _member, new HistoryQuery(HistoryDirection.After, 15, 10), Ct))!;
        Assert.Empty(empty.Messages);
        Assert.True(empty.RangeFrom > empty.RangeTo);

        Assert.Null(await Reader.ReadHistoryAsync(_conversationId, _outsider, new HistoryQuery(HistoryDirection.Latest, 0, 10), Ct));
        Assert.Null(await Reader.ReadHistoryAsync(Guid.NewGuid(), _member, new HistoryQuery(HistoryDirection.Latest, 0, 10), Ct));
    }

    [RequiresSqlServerFact]
    public async Task Changes_and_sync_rows_apply_membership_and_visibility()
    {
        ChangesPage all = (await Reader.ReadChangesAsync(_conversationId, _member, 0, 100, Ct))!;
        Assert.Equal([(12L, 1L), (3L, 2L)], all.Changes.Select(m => (m.Seq, m.Rev)));
        Assert.Equal((1L, 2L, false), (all.RangeFromRev, all.RangeToRev, all.HasMore));

        ChangesPage first = (await Reader.ReadChangesAsync(_conversationId, _member, 0, 1, Ct))!;
        Assert.Equal((1L, 1L, true), (first.RangeFromRev, first.RangeToRev, first.HasMore));

        // Rev 2 changed seq 3, below the late member's frontier: not returned, but inside the range.
        ChangesPage late = (await Reader.ReadChangesAsync(_conversationId, _late, 0, 100, Ct))!;
        Assert.Equal([12L], late.Changes.Select(m => m.Seq));
        Assert.Equal((1L, 2L, false), (late.RangeFromRev, late.RangeToRev, late.HasMore));
        Assert.Null(await Reader.ReadChangesAsync(_conversationId, _outsider, 0, 100, Ct));

        SyncConversationRecord row = Assert.Single(await Reader.ReadSyncAsync(_late, Ct));
        Assert.Equal(
            new SyncConversationRecord(_conversationId, ConversationType.Group, "reads", null, 15, 2, 10, 11, 2, ConversationRole.Member, row.LastMessageAt, JoinedAt: row.JoinedAt),
            row);
        Assert.NotNull(row.LastMessageAt);
        Assert.NotNull(row.JoinedAt);
        Assert.Empty(await Reader.ReadSyncAsync(_outsider, Ct));
        Assert.True(await Reader.IsMemberAsync(_conversationId, _late, Ct));
        Assert.False(await Reader.IsMemberAsync(_conversationId, _outsider, Ct));
    }

    [RequiresSqlServerFact]
    public async Task Delivery_reads_return_rows_with_the_members_rev_of_the_same_statement()
    {
        ForwardPage forward = (await Delivery.ReadForwardAsync(_conversationId, 13, null, 10, Ct))!;
        Assert.Equal([14L, 15], forward.Messages.Select(m => m.Seq));
        Assert.Equal((15L, 2L), (forward.LastSeq, forward.MembersRev));
        Assert.Equal([14L], (await Delivery.ReadForwardAsync(_conversationId, 13, 14, 10, Ct))!.Messages.Select(m => m.Seq));
        Assert.Null(await Delivery.ReadForwardAsync(Guid.NewGuid(), 0, null, 10, Ct));

        // Catch-up: every message of the window, in id (time) order, across pages.
        var recent = new List<RecentMessage>();
        Guid? afterId = null;
        do
        {
            RecentPage page = await Delivery.ReadRecentAsync(_startedUtc, afterId, 4, Ct);
            recent.AddRange(page.Messages.Where(r => r.Message.ConversationId == _conversationId));
            afterId = page.NextAfterId;
        }
        while (afterId is not null);

        Assert.Equal(_messages.Select(m => m.Id), recent.Select(r => r.Message.Id));
        Assert.All(recent, r => Assert.Equal(2, r.MembersRev));
        Assert.Null(recent[2].Message.Body);
        Assert.Empty((await Delivery.ReadRecentAsync(DateTime.UtcNow.AddHours(1), null, 4, Ct)).Messages);
    }

    [RequiresSqlServerFact]
    public async Task Replay_reads_skip_non_members_and_page_both_streams_from_one_snapshot()
    {
        IReadOnlyList<ReplayReadResult> results = await Delivery.ReadReplayAsync(
            _late,
            [
                new ReplayRead(Guid.NewGuid(), 0, null, null, null, 10),
                new ReplayRead(_conversationId, 0, null, 0, null, 3),
            ],
            Ct);
        ReplayReadResult page = Assert.Single(results);
        Assert.Equal([11L, 12, 13], page.Appended.Select(m => m.Seq));
        Assert.False(page.AppendedComplete);
        Assert.Equal([12L], page.Changed.Select(m => m.Seq));
        Assert.True(page.ChangedComplete);
        Assert.Equal((15L, 2L, 15L, 2L, 11L, 2L), (page.ThroughSeq, page.ThroughRev, page.LastSeq, page.LastRev, page.VisibleFromSeq, page.MembersRev));

        ReplayReadResult next = Assert.Single(await Delivery.ReadReplayAsync(
            _late, [new ReplayRead(_conversationId, 13, page.ThroughSeq, null, null, 3)], Ct));
        Assert.Equal([14L, 15], next.Appended.Select(m => m.Seq));
        Assert.True(next.AppendedComplete);
        Assert.Empty(next.Changed);

        ReplayReadResult plan = Assert.Single(await Delivery.ReadReplayAsync(
            _member, [new ReplayRead(_conversationId, 15, null, 0, null, 0)], Ct));
        Assert.Empty(plan.Appended);
        Assert.True(plan.AppendedComplete);
        Assert.False(plan.ChangedComplete);
        Assert.Equal(1, plan.VisibleFromSeq);

        Assert.Empty(await Delivery.ReadReplayAsync(_outsider, [new ReplayRead(_conversationId, 0, null, 0, null, 10)], Ct));
    }
}
