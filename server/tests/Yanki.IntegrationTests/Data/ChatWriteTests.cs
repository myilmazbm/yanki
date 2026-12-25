using System.Globalization;
using Microsoft.Data.SqlClient;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Search;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The M2 write paths against a real SQL Server: the send batch (T4), delete (K5), the read cursor, and the
/// conversation and member writes (T10, K7, K9), including the races the contracts promise to survive.
/// </summary>
/// <remarks>
/// Runs alone: the 64-way append storm fills the SQL instance of a small machine. On the CI runner it took 70 s
/// (under a second on a developer's machine) and the classes running beside it met their own time limits.
/// </remarks>
[Collection(Name)]
public sealed class ChatWriteTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    public const string Name = "chat-write-storm";

    private static readonly CancellationToken Ct = CancellationToken.None;

    private IChatMessageWriter Writer => fixture.Resolve<IChatMessageWriter>();

    private IConversationWriter Conversations => fixture.Resolve<IConversationWriter>();

    /// <summary>64 concurrent senders on one conversation: exactly 1..3200, and each sender's cursor is its last seq.</summary>
    [RequiresSqlServerFact]
    public async Task Concurrent_appends_are_gapless_and_move_each_senders_cursor()
    {
        const int workers = 64;
        const int perWorker = 50;
        Guid[] users = await fixture.CreateUsersAsync(workers, "gapless-", Ct);
        Guid conversationId = await CreateGroupAsync(users);

        long[][] seqs = await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
        {
            var mine = new long[perWorker];
            for (int i = 0; i < perWorker; i++)
            {
                AppendResult result = await Writer.AppendAsync(Request(conversationId, users[w], $"w{w} m{i}"), Ct);
                Assert.Equal(AppendStatus.Appended, result.Status);
                Assert.Equal(1, result.MembersRev);
                mine[i] = result.Message!.Seq;
            }

            return mine;
        })));

        Assert.Equal(Enumerable.Range(1, workers * perWorker).Select(i => (long)i), seqs.SelectMany(s => s).Order());
        Assert.Equal(workers * perWorker, await fixture.ScalarAsync<long>(
            "SELECT last_seq FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversationId)));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM conversation_members AS cm
            WHERE cm.conversation_id = @c
              AND cm.last_read_seq <> (SELECT MAX(m.seq) FROM messages AS m WHERE m.conversation_id = @c AND m.sender_id = cm.user_id);
            """,
            Ct,
            new SqlParameter("@c", conversationId)));
    }

    /// <summary>The protocol order: duplicate and conflict before membership; a non-member spends no seq.</summary>
    [RequiresSqlServerFact]
    public async Task Duplicates_conflicts_and_non_members_are_reported_without_spending_a_seq()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "order-", Ct);
        Guid member = users[0];
        Guid leaver = users[1];
        Guid outsider = users[2];
        Guid conversationId = await CreateGroupAsync([member, leaver]);
        Guid other = await CreateGroupAsync([leaver, member]);

        ChatAppendRequest first = Request(conversationId, leaver, "hello") with { Metadata = "{\"k\":1}" };
        AppendResult appended = await Writer.AppendAsync(first, Ct);
        Assert.Equal(AppendStatus.Appended, appended.Status);

        AppendResult duplicate = await Writer.AppendAsync(first with { Body = "ignored" }, Ct);
        Assert.Equal(AppendStatus.Duplicate, duplicate.Status);
        // The duplicate is read from SQL, so the root carries its (empty) thread summary (P8); the live append does not.
        Assert.Equal(appended.Message! with { Thread = ThreadSummaryRecord.Empty }, duplicate.Message);
        Assert.True(duplicate.SenderIsMember);

        Assert.Equal(AppendStatus.Conflict, (await Writer.AppendAsync(first with { ConversationId = other }, Ct)).Status);
        Assert.Equal(AppendStatus.NotMember, (await Writer.AppendAsync(Request(conversationId, outsider, "x"), Ct)).Status);
        Assert.Equal(AppendStatus.NotMember, (await Writer.AppendAsync(Request(Guid.NewGuid(), member, "x"), Ct)).Status);
        Assert.Equal(AppendStatus.WouldAppend, (await Writer.ClassifyAppendAsync(Request(conversationId, member, "x"), Ct)).Status);
        Assert.Equal(AppendStatus.NotMember, (await Writer.ClassifyAppendAsync(Request(conversationId, outsider, "x"), Ct)).Status);
        Assert.Equal(AppendStatus.Conflict, (await Writer.ClassifyAppendAsync(first with { ConversationId = other }, Ct)).Status);

        // The sender left: a retry is still a duplicate (ack), now without membership.
        Assert.Equal(MemberChangeStatus.Changed, (await Conversations.RemoveMemberAsync(conversationId, leaver, leaver, Ct)).Status);
        AppendResult afterLeave = await Writer.ClassifyAppendAsync(first, Ct);
        Assert.Equal(AppendStatus.Duplicate, afterLeave.Status);
        Assert.False(afterLeave.SenderIsMember);
        Assert.Equal(2, afterLeave.MembersRev);

        Assert.Equal(1, await fixture.ScalarAsync<long>(
            "SELECT last_seq FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversationId)));
    }

    /// <summary>
    /// T4: a member removed while sending. Every append before the removal's commit carries the old members_rev;
    /// none after it is written, and no seq is lost.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Removing_a_member_during_sends_cuts_them_off_at_the_row_lock()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "cut-", Ct);
        Guid owner = users[0];
        Guid sender = users[1];
        Guid conversationId = await CreateGroupAsync([owner, sender]);

        Task<List<AppendResult>> sending = Task.Run(async () =>
        {
            var results = new List<AppendResult>();
            for (int i = 0; i < 2_000; i++)
            {
                AppendResult result = await Writer.AppendAsync(Request(conversationId, sender, "x"), Ct);
                results.Add(result);
                if (result.Status == AppendStatus.NotMember)
                {
                    break;
                }
            }

            return results;
        });

        await Task.Delay(50);
        RemoveMemberResult removed = await Conversations.RemoveMemberAsync(conversationId, owner, sender, Ct);
        List<AppendResult> results = await sending;

        Assert.Equal(MemberChangeStatus.Changed, removed.Status);
        Assert.Equal(AppendStatus.NotMember, results[^1].Status);
        List<AppendResult> written = results.Where(r => r.Status == AppendStatus.Appended).ToList();
        Assert.All(written, r => Assert.True(r.MembersRev < removed.MembersRev));
        Assert.Equal(written.Count, await fixture.ScalarAsync<long>(
            "SELECT last_seq FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversationId)));
    }

    /// <summary>A cancelled send must not leave the conversation row locked on a pooled connection (XACT_ABORT).</summary>
    [RequiresSqlServerFact]
    public async Task A_cancelled_append_does_not_leave_the_conversation_row_locked()
    {
        Guid[] users = await fixture.CreateUsersAsync(1, "cancel-", Ct);
        Guid conversationId = await CreateGroupAsync(users);

        // Hold the member row so the append blocks inside its transaction (after it locked the conversation row).
        await using SqlConnection blocker = await fixture.OpenAsync(Ct);
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(Ct);
        await using (var hold = new SqlCommand(
            "UPDATE conversation_members SET muted = muted WHERE conversation_id = @c;", blocker, transaction))
        {
            hold.Parameters.AddWithValue("@c", conversationId);
            await hold.ExecuteNonQueryAsync(Ct);
        }

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Writer.AppendAsync(Request(conversationId, users[0], "blocked"), cancel.Token));
        await transaction.RollbackAsync(Ct);

        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        AppendResult next = await Writer.AppendAsync(Request(conversationId, users[0], "after"), bounded.Token);
        Assert.Equal(1, next.Message!.Seq);
    }

    /// <summary>K5 in the protocol's check order, with the rev counter and the cleared state.</summary>
    [RequiresSqlServerFact]
    public async Task Delete_checks_in_order_and_takes_the_next_rev_once()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "delete-", Ct);
        Guid author = users[0];
        Guid other = users[1];
        Guid outsider = users[2];
        Guid conversationId = await CreateGroupAsync([author, other]);
        ChatMessageRecord mine = (await Writer.AppendAsync(Request(conversationId, author, "mine") with { Metadata = "{}" }, Ct)).Message!;
        ChatMessageRecord theirs = (await Writer.AppendAsync(Request(conversationId, other, "theirs"), Ct)).Message!;

        Assert.Equal(DeleteStatus.NotMember, (await Writer.DeleteAsync(conversationId, mine.Id, outsider, Ct)).Status);
        Assert.Equal(DeleteStatus.MessageNotFound, (await Writer.DeleteAsync(conversationId, Guid.NewGuid(), author, Ct)).Status);
        Assert.Equal(DeleteStatus.NotSender, (await Writer.DeleteAsync(conversationId, theirs.Id, author, Ct)).Status);

        DeleteResult deleted = await Writer.DeleteAsync(conversationId, mine.Id, author, Ct);
        Assert.Equal(DeleteStatus.Deleted, deleted.Status);
        Assert.Equal(1, deleted.Message!.Rev);
        Assert.Null(deleted.Message.Body);
        Assert.Null(deleted.Message.Metadata);
        Assert.NotNull(deleted.Message.DeletedAt);
        Assert.Equal(mine.Seq, deleted.Message.Seq);
        Assert.Equal(1, deleted.MembersRev);

        DeleteResult again = await Writer.DeleteAsync(conversationId, mine.Id, author, Ct);
        Assert.Equal(DeleteStatus.AlreadyDeleted, again.Status);
        Assert.Equal(1, again.Message!.Rev);
        Assert.Equal(1, await fixture.ScalarAsync<long>(
            "SELECT last_rev FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversationId)));

        // A member added without history cannot see (so cannot delete) earlier messages: not found, not forbidden.
        Guid late = (await fixture.CreateUsersAsync(1, "delete-late-", Ct))[0];
        await Conversations.AddMembersAsync(conversationId, author, [late], includeHistory: false, maxMembers: 250, Ct);
        Assert.Equal(DeleteStatus.MessageNotFound, (await Writer.DeleteAsync(conversationId, theirs.Id, late, Ct)).Status);
    }

    /// <summary>The cursor never moves back, never passes last_seq, and never waits for the conversation row lock.</summary>
    [RequiresSqlServerFact]
    public async Task Mark_read_is_monotonic_clamped_and_does_not_wait_for_a_send()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "read-", Ct);
        Guid conversationId = await CreateGroupAsync(users);
        for (int i = 0; i < 5; i++)
        {
            await Writer.AppendAsync(Request(conversationId, users[0], "x"), Ct);
        }

        var cursors = fixture.Resolve<IReadCursorWriter>();
        Assert.Equal(new MarkReadResult(MarkReadStatus.Advanced, 3), await cursors.MarkReadAsync(conversationId, users[1], 3, Ct));
        Assert.Equal(new MarkReadResult(MarkReadStatus.Unchanged, 3), await cursors.MarkReadAsync(conversationId, users[1], 2, Ct));
        Assert.Equal(MarkReadStatus.NotMember, (await cursors.MarkReadAsync(conversationId, Guid.NewGuid(), 1, Ct)).Status);

        // A send in flight holds the conversation row; the cursor write still completes.
        await using SqlConnection blocker = await fixture.OpenAsync(Ct);
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(Ct);
        await using (var hold = new SqlCommand("UPDATE conversations SET updated_at = updated_at WHERE id = @c;", blocker, transaction))
        {
            hold.Parameters.AddWithValue("@c", conversationId);
            await hold.ExecuteNonQueryAsync(Ct);
        }

        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(new MarkReadResult(MarkReadStatus.Advanced, 5), await cursors.MarkReadAsync(conversationId, users[1], 99, bounded.Token));
        await transaction.RollbackAsync(Ct);
    }

    /// <summary>T10: both sides creating the same DM at once get one conversation, exactly one of them "created".</summary>
    [RequiresSqlServerFact]
    public async Task Concurrent_dm_creation_yields_one_conversation()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "dm-", Ct);
        Assert.Equal(LookupStatus.NotFound, (await Conversations.FindDmAsync(users[0], users[1], Ct)).Status);
        Assert.Equal(LookupStatus.Unavailable, (await Conversations.FindDmAsync(users[0], Guid.NewGuid(), Ct)).Status);
        Assert.Equal(CreateStatus.UnknownUser, (await Conversations.CreateDmAsync(users[0], Guid.NewGuid(), Ct)).Status);

        DmCreateResult[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(
            () => Conversations.CreateDmAsync(users[i % 2], users[(i + 1) % 2], Ct))));

        Assert.Single(results, r => r.Status == CreateStatus.Created);
        Assert.All(results, r => Assert.NotEqual(CreateStatus.UnknownUser, r.Status));
        Assert.Single(results.Select(r => r.Conversation!.Id).Distinct());
        SyncConversationRecord row = results.First(r => r.Conversation!.DmPeerId == users[1]).Conversation!;
        Assert.Equal(ConversationType.Dm, row.Type);
        Assert.Null(row.Title);
        Assert.Equal(1, row.MembersRev);

        DmLookup found = await Conversations.FindDmAsync(users[1], users[0], Ct);
        Assert.Equal(LookupStatus.Exists, found.Status);
        Assert.Equal(users[0], found.Conversation!.DmPeerId);
    }

    /// <summary>T10: one key creates one group even under a race; the key outlives the creator's membership as a 404.</summary>
    [RequiresSqlServerFact]
    public async Task Group_creation_is_idempotent_per_creator_and_request_id()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "group-", Ct);
        Guid requestId = Guid.NewGuid();
        var request = new GroupCreateRequest(users[0], requestId, [users[1], users[2]], "Proje");

        Assert.Equal(CreateStatus.UnknownUser, (await Conversations.CreateGroupAsync(
            request with { RequestId = Guid.NewGuid(), MemberUserIds = [users[1], Guid.NewGuid()] }, Ct)).Status);

        GroupCreateResult[] results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(
            () => Conversations.CreateGroupAsync(request, Ct))));
        GroupCreateResult created = Assert.Single(results, r => r.Status == CreateStatus.Created);
        Assert.Equal(users.Order(), created.MemberUserIds.Order());
        Assert.Single(results.Select(r => r.Conversation!.Id).Distinct());
        Assert.Equal(ConversationRole.Owner, created.Conversation!.Role);
        Assert.Equal("Proje", created.Conversation.Title);

        // Another creator's identical request id is another key.
        Assert.Equal(CreateStatus.Created, (await Conversations.CreateGroupAsync(request with { CreatorId = users[1] }, Ct)).Status);

        Guid groupId = created.Conversation.Id;
        Assert.Equal(MemberChangeStatus.Changed, (await Conversations.RemoveMemberAsync(groupId, users[0], users[0], Ct)).Status);
        Assert.Equal(LookupStatus.Unavailable, (await Conversations.FindGroupAsync(users[0], requestId, Ct)).Status);
        Assert.Equal(CreateStatus.CreatorNotMember, (await Conversations.CreateGroupAsync(request, Ct)).Status);
    }

    /// <summary>K7 and K9: visibility of added members, the cap, roles, and the owner hand-over order.</summary>
    [RequiresSqlServerFact]
    public async Task Member_writes_apply_visibility_the_cap_and_the_owner_hand_over()
    {
        Guid[] users = await fixture.CreateUsersAsync(6, "members-", Ct);
        Guid owner = users[0];
        Guid conversationId = await CreateGroupAsync([owner, users[1]]);
        await Writer.AppendAsync(Request(conversationId, owner, "before"), Ct);
        await Writer.AppendAsync(Request(conversationId, owner, "before"), Ct);

        AddMembersResult add = await Conversations.AddMembersAsync(conversationId, users[1], [users[2], users[1]], false, 250, Ct);
        Assert.Equal(new[] { users[2] }, add.AddedUserIds);
        Assert.Equal(2, add.MembersRev);
        AddMembersResult withHistory = await Conversations.AddMembersAsync(conversationId, owner, [users[3]], true, 250, Ct);
        Assert.Equal(3, withHistory.MembersRev);

        ConversationMembersSnapshot snapshot = (await fixture.Resolve<IConversationReader>().ReadMembersAsync(conversationId, Ct))!;
        Assert.Equal(3, snapshot.MembersRev);
        Assert.Equal(3, snapshot.Members.Single(m => m.UserId == users[2]).VisibleFromSeq);
        Assert.Equal(1, snapshot.Members.Single(m => m.UserId == users[3]).VisibleFromSeq);
        Assert.Equal(2, await fixture.ScalarAsync<long>(
            "SELECT last_read_seq FROM conversation_members WHERE conversation_id = @c AND user_id = @u;",
            Ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@u", users[3])));

        Assert.Equal(MemberChangeStatus.NoChange, (await Conversations.AddMembersAsync(conversationId, owner, [users[2]], false, 250, Ct)).Status);
        Assert.Equal(MemberChangeStatus.LimitExceeded, (await Conversations.AddMembersAsync(conversationId, owner, [users[4], users[5]], false, 5, Ct)).Status);
        Assert.Equal(MemberChangeStatus.UnknownUser, (await Conversations.AddMembersAsync(conversationId, owner, [Guid.NewGuid()], false, 250, Ct)).Status);
        Assert.Equal(MemberChangeStatus.NotMember, (await Conversations.AddMembersAsync(conversationId, users[4], [users[5]], false, 250, Ct)).Status);
        Assert.Equal(MemberChangeStatus.Forbidden, (await Conversations.RemoveMemberAsync(conversationId, users[1], users[2], Ct)).Status);
        Assert.Equal(MemberChangeStatus.NoChange, (await Conversations.RemoveMemberAsync(conversationId, owner, users[5], Ct)).Status);

        Guid dm = (await Conversations.CreateDmAsync(users[4], users[5], Ct)).Conversation!.Id;
        Assert.Equal(MemberChangeStatus.NotGroup, (await Conversations.AddMembersAsync(dm, users[4], [owner], false, 250, Ct)).Status);
        Assert.Equal(MemberChangeStatus.NotGroup, (await Conversations.RemoveMemberAsync(dm, users[4], users[4], Ct)).Status);

        // users[1] and users[2..3] joined at the same instant (the fake clock): the smallest canonical id string wins.
        await using (SqlConnection connection = await fixture.OpenAsync(Ct))
        await using (var same = new SqlCommand("UPDATE conversation_members SET joined_at = '2026-01-01' WHERE conversation_id = @c AND user_id <> @o;", connection))
        {
            same.Parameters.AddWithValue("@c", conversationId);
            same.Parameters.AddWithValue("@o", owner);
            await same.ExecuteNonQueryAsync(Ct);
        }

        Guid expectedOwner = new[] { users[1], users[2], users[3] }
            .OrderBy(id => id.ToString("D"), StringComparer.Ordinal)
            .First();
        RemoveMemberResult left = await Conversations.RemoveMemberAsync(conversationId, owner, owner, Ct);
        Assert.Equal(expectedOwner, left.NewOwnerId);
        Assert.Equal(4, left.MembersRev);
    }

    /// <summary>
    /// K7: an adder passes on at most what they can read. Added without history, a member cannot open the earlier
    /// messages to anyone, nor to themselves through someone they added; every read path holds the inherited bound.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Included_history_never_reaches_below_the_adders_own_bound()
    {
        Guid[] users = await fixture.CreateUsersAsync(6, "grant-", Ct);
        (Guid owner, Guid b, Guid c, Guid d, Guid full, Guid fullToo) = (users[0], users[1], users[2], users[3], users[4], users[5]);
        Guid conversationId = await CreateGroupAsync([owner]);
        var early = new List<ChatMessageRecord>();
        for (int i = 0; i < 3; i++)
        {
            early.Add((await Writer.AppendAsync(Request(conversationId, owner, $"early {i}"), Ct)).Message!);
        }

        await AddAsync(owner, b, includeHistory: false);
        ChatMessageRecord reply = (await Writer.AppendAsync(Request(conversationId, owner, "reply") with { ParentId = early[0].Id }, Ct)).Message!;
        await AddAsync(b, c, includeHistory: true);
        await Writer.AppendAsync(Request(conversationId, owner, "late"), Ct);
        await AddAsync(c, d, includeHistory: true);
        await Writer.DeleteAsync(conversationId, early[1].Id, owner, Ct);

        var reader = fixture.Resolve<IConversationReader>();
        Assert.Equal(new[] { 4L, 4L, 4L }, await BoundsAsync(b, c, d));
        foreach (Guid user in new[] { c, d })
        {
            HistoryPage history = (await reader.ReadHistoryAsync(conversationId, user, new HistoryQuery(HistoryDirection.Latest, 0, 50), Ct))!;
            Assert.Equal((4L, 5L), (history.RangeFrom, history.RangeTo));
            Assert.Equal([4L, 5L], history.Messages.Select(m => m.Seq));
            Assert.Empty((await reader.ReadChangesAsync(conversationId, user, 0, 50, Ct))!.Changes);
            ThreadPage thread = (await reader.ReadThreadAsync(conversationId, user, early[0].Id, new HistoryQuery(HistoryDirection.Latest, 0, 50), Ct))!;
            Assert.Null(thread.Root);
            Assert.Equal([reply.Seq], thread.Replies.Select(m => m.Seq));
            ReplayReadResult replay = Assert.Single(await fixture.Resolve<IDeliveryReader>().ReadReplayAsync(
                user, [new ReplayRead(conversationId, 0, null, 0, null, 50)], Ct));
            Assert.Equal([4L, 5L], replay.Appended.Select(m => m.Seq));
            Assert.Empty(replay.Changed);
            SearchScopeRead scopes = await fixture.Resolve<ISearchScopeReader>().ReadScopesAsync(user, conversationId, SearchOptions.MaxScopes, Ct);
            Assert.Equal([new SearchScope(conversationId, 4, 5)], scopes.Scopes);
        }

        // The way back in: B leaves and is added again, with history, by the one B added.
        Assert.Equal(MemberChangeStatus.Changed, (await Conversations.RemoveMemberAsync(conversationId, b, b, Ct)).Status);
        await AddAsync(c, b, includeHistory: true);
        Assert.Equal(new[] { 4L }, await BoundsAsync(b));

        // Whoever reads everything still passes on everything, along a chain too.
        await AddAsync(owner, full, includeHistory: true);
        await AddAsync(full, fullToo, includeHistory: true);
        Assert.Equal(new[] { 1L, 1L }, await BoundsAsync(full, fullToo));

        async Task AddAsync(Guid actor, Guid added, bool includeHistory) =>
            Assert.Equal(
                MemberChangeStatus.Changed,
                (await Conversations.AddMembersAsync(conversationId, actor, [added], includeHistory, 250, Ct)).Status);

        async Task<long[]> BoundsAsync(params Guid[] of)
        {
            ConversationMembersSnapshot snapshot = (await reader.ReadMembersAsync(conversationId, Ct))!;
            return [.. of.Select(id => snapshot.Members.Single(m => m.UserId == id).VisibleFromSeq)];
        }
    }

    private async Task<Guid> CreateGroupAsync(Guid[] users)
    {
        GroupCreateResult created = await Conversations.CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), users.Skip(1).ToArray(), "test"),
            Ct);
        Assert.Equal(CreateStatus.Created, created.Status);
        return created.Conversation!.Id;
    }

    private static ChatAppendRequest Request(Guid conversationId, Guid senderId, string body) =>
        new(conversationId, senderId, Guid.NewGuid(), string.Create(CultureInfo.InvariantCulture, $"{body}"), null);
}

/// <summary>Runs <see cref="ChatWriteTests"/> alone: its append storm takes the whole SQL instance of a small machine.</summary>
[CollectionDefinition(ChatWriteTests.Name, DisableParallelization = true)]
public sealed class ChatWriteRunsAlone
{
}
