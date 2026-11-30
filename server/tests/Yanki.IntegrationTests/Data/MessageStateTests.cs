using System.Globalization;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The M3 message state against a real SQL Server (m3-message-data): sending with a root or mentions, edit, reaction,
/// moderator delete, the mention counter's reset (P2), and the reads that carry the new state (thread page, reaction
/// detail, loss-audit rows, <c>/sync</c>), each with the visibility frontier (K7).
/// </summary>
public sealed class MessageStateTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    // Everyone may mention everyone up to 3 members; above, a group owner or a channel admin.
    private static readonly EveryoneMentionRule Everyone = new(3, new ConversationRoleRequirement(null, ConversationRole.Owner, ConversationRole.Admin));

    // Channel owners and admins delete others' messages; nobody in a group or DM.
    private static readonly ConversationRoleRequirement Moderators = new(null, null, ConversationRole.Admin);

    private IChatMessageWriter Writer => fixture.Resolve<IChatMessageWriter>();

    private IConversationReader Reader => fixture.Resolve<IConversationReader>();

    /// <summary>T1: a reply checks its root under the lock, updates the root's summary, and moves neither cursor nor counter.</summary>
    [RequiresSqlServerFact]
    public async Task Replies_check_the_root_update_its_summary_and_leave_the_cursor()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "thread-", Ct);
        (Guid owner, Guid member, Guid late) = (users[0], users[1], users[2]);
        Guid conversationId = await CreateGroupAsync([owner, member]);
        Guid other = await CreateGroupAsync([owner, member]);
        ChatMessageRecord root = await SendAsync(conversationId, owner, "root");
        ChatMessageRecord elsewhere = await SendAsync(other, owner, "elsewhere");
        await fixture.Resolve<IConversationWriter>().AddMembersAsync(conversationId, owner, [late], includeHistory: false, maxMembers: 250, Ct);

        ChatMessageRecord first = (await Writer.AppendAsync(Request(conversationId, member, "r1") with { ParentId = root.Id }, Ct)).Message!;
        Assert.Equal(AppendStatus.Appended, (await Writer.AppendAsync(Request(conversationId, owner, "r2") with { ParentId = root.Id }, Ct)).Status);
        Assert.Equal(root.Id, first.ParentId);
        Assert.Equal(0, await MemberValueAsync(conversationId, member, "last_read_seq"));

        // Not a root of this conversation, a reply, or below the sender's frontier: NOT_FOUND, no seq spent.
        Assert.Equal(AppendStatus.RootNotFound, (await Writer.AppendAsync(Request(conversationId, member, "x") with { ParentId = elsewhere.Id }, Ct)).Status);
        Assert.Equal(AppendStatus.RootNotFound, (await Writer.AppendAsync(Request(conversationId, member, "x") with { ParentId = first.Id }, Ct)).Status);
        Assert.Equal(AppendStatus.RootNotFound, (await Writer.AppendAsync(Request(conversationId, late, "x") with { ParentId = root.Id }, Ct)).Status);
        Assert.Equal(3, await LastSeqAsync(conversationId));

        // A deleted root still takes replies and keeps its summary; a deleted reply still counts.
        await Writer.DeleteAsync(conversationId, first.Id, member, Ct);
        Assert.Equal(DeleteStatus.Deleted, (await Writer.DeleteAsync(conversationId, root.Id, owner, Ct)).Status);
        ChatMessageRecord third = (await Writer.AppendAsync(Request(conversationId, member, "r3") with { ParentId = root.Id }, Ct)).Message!;

        HistoryPage page = (await Reader.ReadHistoryAsync(conversationId, member, new HistoryQuery(HistoryDirection.Latest, 0, 10), Ct))!;
        ChatMessageRecord readRoot = page.Messages.Single(m => m.Id == root.Id);
        Assert.Equal(new ThreadSummaryRecord(3, third.Seq, third.CreatedAt), readRoot.Thread);
        Assert.All(page.Messages.Where(m => m.ParentId is not null), m => Assert.Null(m.Thread));
        Assert.Empty(page.MyReactions!);
    }

    /// <summary>T4, K6, P9: counters only for mentioned members (not the sender), the everyone seq, the rule under the lock.</summary>
    [RequiresSqlServerFact]
    public async Task Mentions_raise_member_counters_and_mark_everyone_under_the_rule()
    {
        Guid[] users = await fixture.CreateUsersAsync(5, "mention-", Ct);
        (Guid owner, Guid a, Guid b, Guid c) = (users[0], users[1], users[2], users[3]);
        Guid conversationId = await CreateGroupAsync([owner, a, b]);

        var mentions = new MessageMentions([a, owner, users[4]], Everyone: false);
        AppendResult sent = await Writer.AppendAsync(Request(conversationId, owner, "hi") with { Mentions = mentions }, Ct);
        Assert.Equal(mentions, sent.Message!.Mentions);
        Assert.Equal(1, await MemberValueAsync(conversationId, a, "mention_count"));
        Assert.Equal(0, await MemberValueAsync(conversationId, b, "mention_count"));
        Assert.Equal(0, await MemberValueAsync(conversationId, owner, "mention_count"));

        // Three members: anyone may mention everyone; the counted member_count is stored (P9).
        var all = new MessageMentions([], Everyone: true);
        AppendResult everyone = await Writer.AppendAsync(Request(conversationId, a, "all") with { Mentions = all, Everyone = Everyone }, Ct);
        Assert.Equal(AppendStatus.Appended, everyone.Status);
        Assert.Equal(everyone.Message!.Seq, await ConversationValueAsync(conversationId, "last_everyone_mention_seq"));
        Assert.Equal(3, await ConversationValueAsync(conversationId, "member_count"));
        Assert.Equal(0, await MemberValueAsync(conversationId, a, "mention_count"));

        // A fourth member puts it above the threshold: only the group owner may now.
        await Exec("UPDATE conversations SET member_count = NULL WHERE id = @c;", conversationId);
        await fixture.Resolve<IConversationWriter>().AddMembersAsync(conversationId, owner, [c], includeHistory: true, maxMembers: 250, Ct);
        Assert.Equal(AppendStatus.EveryoneNotAllowed, (await Writer.AppendAsync(Request(conversationId, a, "all") with { Mentions = all, Everyone = Everyone }, Ct)).Status);
        Assert.Equal(everyone.Message.Seq, await LastSeqAsync(conversationId));
        Assert.Equal(AppendStatus.Appended, (await Writer.AppendAsync(Request(conversationId, owner, "all") with { Mentions = all, Everyone = Everyone }, Ct)).Status);

        // The read returns the list as written (the server does not filter it), and /sync the counters.
        HistoryPage page = (await Reader.ReadHistoryAsync(conversationId, a, new HistoryQuery(HistoryDirection.Latest, 0, 10), Ct))!;
        Assert.Equal(mentions.UserIds, page.Messages[0].Mentions!.UserIds);
        SyncConversationRecord row = (await Reader.ReadSyncAsync(b, Ct)).Single(r => r.Id == conversationId);
        Assert.Equal(0, row.MentionCount);
        Assert.Equal(await LastSeqAsync(conversationId), row.LastEveryoneSeq);
    }

    /// <summary>T6: an archived conversation takes no send, edit, reaction or delete, and spends nothing.</summary>
    [RequiresSqlServerFact]
    public async Task An_archived_conversation_refuses_writes_after_membership()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "archive-", Ct);
        Guid conversationId = await CreateGroupAsync(users);
        ChatMessageRecord message = await SendAsync(conversationId, users[0], "before");
        await Exec("UPDATE conversations SET archived = 1 WHERE id = @c;", conversationId);

        Assert.Equal(AppendStatus.Archived, (await Writer.AppendAsync(Request(conversationId, users[0], "x"), Ct)).Status);
        Assert.Equal(AppendStatus.NotMember, (await Writer.AppendAsync(Request(conversationId, Guid.NewGuid(), "x"), Ct)).Status);
        Assert.Equal(AppendStatus.RootNotFound, (await Writer.AppendAsync(Request(conversationId, users[0], "x") with { ParentId = Guid.NewGuid() }, Ct)).Status);
        Assert.Equal(MessageWriteStatus.Archived, (await Writer.EditAsync(Edit(conversationId, message.Id, users[0], "after"), Ct)).Status);
        Assert.Equal(MessageWriteStatus.NoChange, (await Writer.EditAsync(Edit(conversationId, message.Id, users[0], "before"), Ct)).Status);
        Assert.Equal(MessageWriteStatus.Archived, (await Writer.ReactAsync(React(conversationId, message.Id, users[1], "👍", add: true), Ct)).Status);
        Assert.Equal(DeleteStatus.Archived, (await Writer.DeleteAsync(Delete(conversationId, message.Id, users[0]), Ct)).Status);
        Assert.Equal(1, await LastSeqAsync(conversationId));
        Assert.Equal(0, await ConversationValueAsync(conversationId, "last_rev"));
    }

    /// <summary>T2: the check order, one rev per change, a retry that changes nothing, the change row in the transaction.</summary>
    [RequiresSqlServerFact]
    public async Task Edits_take_one_rev_per_change_and_write_the_change_row()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "edit-", Ct);
        (Guid author, Guid other, Guid outsider) = (users[0], users[1], users[2]);
        Guid conversationId = await CreateGroupAsync([author, other]);
        ChatMessageRecord message = await SendAsync(conversationId, author, "first");

        Assert.Equal(MessageWriteStatus.NotMember, (await Writer.EditAsync(Edit(conversationId, message.Id, outsider, "x"), Ct)).Status);
        Assert.Equal(MessageWriteStatus.MessageNotFound, (await Writer.EditAsync(Edit(conversationId, Guid.NewGuid(), author, "x"), Ct)).Status);
        Assert.Equal(MessageWriteStatus.NotSender, (await Writer.EditAsync(Edit(conversationId, message.Id, other, "x"), Ct)).Status);
        Assert.Equal(MessageWriteStatus.TooLarge, (await Writer.EditAsync(Edit(conversationId, message.Id, author, "toolong") with { MaxTextUnits = 6 }, Ct)).Status);
        Assert.Equal(MessageWriteStatus.EditWindowPassed, (await Writer.EditAsync(
            Edit(conversationId, message.Id, author, "late") with { Now = message.CreatedAt.AddSeconds(61), EditWindowSeconds = 60 }, Ct)).Status);

        var mentions = new MessageMentions([other, outsider], Everyone: false);
        MessageWriteResult edited = await Writer.EditAsync(Edit(conversationId, message.Id, author, "second") with { Mentions = mentions }, Ct);
        Assert.Equal(MessageWriteStatus.Written, edited.Status);
        Assert.Equal(1, edited.Message!.Rev);
        Assert.Equal("second", edited.Message.Body);
        Assert.NotNull(edited.Message.EditedAt);
        Assert.Equal(0, await MemberValueAsync(conversationId, other, "mention_count"));

        // The same body and the same mention set in another order: nothing written, the current rev answers.
        MessageWriteResult retry = await Writer.EditAsync(
            Edit(conversationId, message.Id, author, "second") with { Mentions = new MessageMentions([outsider, other], false) }, Ct);
        Assert.Equal(MessageWriteStatus.NoChange, retry.Status);
        Assert.Equal(1, retry.Message!.Rev);
        Assert.Equal(MessageWriteStatus.Written, (await Writer.EditAsync(Edit(conversationId, message.Id, author, "second "), Ct)).Status);

        Assert.Equal(2, await ConversationValueAsync(conversationId, "last_rev"));
        Assert.Equal(2, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM message_changes WHERE conversation_id = @c AND seq = @s AND kind = 0;",
            Ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@s", message.Seq)));

        Assert.Equal(DeleteStatus.Deleted, (await Writer.DeleteAsync(Delete(conversationId, message.Id, author), Ct)).Status);
        Assert.Equal(MessageWriteStatus.MessageNotFound, (await Writer.EditAsync(Edit(conversationId, message.Id, author, "x"), Ct)).Status);
    }

    /// <summary>
    /// T3, P7: the summary's bounds and order; a retried change spends no rev; and under concurrent reactions every rev
    /// is taken once and the summary agrees with the reactions table.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Reactions_keep_a_bounded_summary_equal_to_the_reactions_table()
    {
        const int reactors = 24;
        Guid[] users = await fixture.CreateUsersAsync(reactors, "react-", Ct);
        Guid conversationId = await CreateGroupAsync(users);
        ChatMessageRecord message = await SendAsync(conversationId, users[0], "react to me");
        string[] emojis = ["👍", "🎉", "😀", "👍🏽"];

        // Every user adds two emojis at once; each takes one rev, and each answer carries the rev it took.
        var answeredRevs = new System.Collections.Concurrent.ConcurrentBag<long>();
        await Task.WhenAll(users.Select((user, i) => Task.Run(async () =>
        {
            foreach (string emoji in new[] { emojis[i % 4], emojis[(i + 1) % 4] })
            {
                MessageWriteResult written = await Writer.ReactAsync(React(conversationId, message.Id, user, emoji, add: true), Ct);
                Assert.Equal(MessageWriteStatus.Written, written.Status);
                answeredRevs.Add(written.Message!.Rev);
            }
        })));
        Assert.Equal(Enumerable.Range(1, reactors * 2).Select(r => (long)r), answeredRevs.Order());

        MessageWriteResult again = await Writer.ReactAsync(React(conversationId, message.Id, users[0], emojis[0], add: true), Ct);
        Assert.Equal(MessageWriteStatus.NoChange, again.Status);
        Assert.Equal(reactors * 2, again.Message!.Rev);
        Assert.Equal(new[] { emojis[0], emojis[1] }.Order(StringComparer.Ordinal), again.OwnEmojis!.Order(StringComparer.Ordinal));
        Assert.Equal(MessageWriteStatus.NoChange, (await Writer.ReactAsync(React(conversationId, message.Id, users[0], "🚀", add: false), Ct)).Status);

        // Half of them take one back.
        await Task.WhenAll(users.Where((_, i) => i % 2 == 0).Select((user, i) => Task.Run(async () =>
            Assert.Equal(MessageWriteStatus.Written, (await Writer.ReactAsync(React(conversationId, message.Id, user, emojis[(i * 2) % 4], add: false), Ct)).Status))));

        Assert.Equal(reactors * 5 / 2, await ConversationValueAsync(conversationId, "last_rev"));
        ChatMessageRecord state = (await Reader.ReadHistoryAsync(conversationId, users[1], new HistoryQuery(HistoryDirection.Latest, 0, 1), Ct))!.Messages[0];
        await AssertSummaryMatchesReactionsAsync(state);
        Assert.Equal(reactors * 5 / 2, state.Rev);

        // A fifth new emoji is refused at a limit of 4; the user's own set comes back with each write.
        Assert.Equal(MessageWriteStatus.TooManyReactions, (await Writer.ReactAsync(
            React(conversationId, message.Id, users[1], "🚀", add: true) with { MaxReactionsPerMessage = 4 }, Ct)).Status);
        Assert.Equal(MessageWriteStatus.TooLarge, (await Writer.ReactAsync(
            React(conversationId, message.Id, users[1], "🚀", add: true) with { MaxTextUnits = 3 }, Ct)).Status);

        // The deleted message's summary is empty and its reactions are gone.
        Assert.Equal(DeleteStatus.Deleted, (await Writer.DeleteAsync(Delete(conversationId, message.Id, users[0]), Ct)).Status);
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM reactions WHERE message_id = (SELECT id FROM messages WHERE conversation_id = @c AND seq = 1);",
            Ct,
            new SqlParameter("@c", conversationId)));
        Assert.Equal(MessageWriteStatus.MessageNotFound, (await Writer.ReactAsync(React(conversationId, message.Id, users[1], "👍", add: false), Ct)).Status);
    }

    /// <summary>
    /// P7 and docs/data-model.md "Reaksiyon özeti": the worst summary (20 entries of the longest standard sequence, the
    /// largest count, 20 ids) written through the reaction batch stays under 2,000 bytes, unescaped and without loss.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task The_worst_summary_fits_its_column_without_loss()
    {
        Guid[] users = await fixture.CreateUsersAsync(21, "worst-", Ct);
        Guid conversationId = await CreateGroupAsync(users);
        ChatMessageRecord message = await SendAsync(conversationId, users[0], "worst");

        // 20 variants of the longest sequence (👩‍❤️‍💋‍👨 with two skin tones: 15 UTF-16 units, 35 UTF-8 bytes).
        string[] tones = ["\U0001F3FB", "\U0001F3FC", "\U0001F3FD", "\U0001F3FE", "\U0001F3FF"];
        string[] longest = tones.SelectMany(w => tones.Select(m => $"\U0001F469{w}‍❤️‍\U0001F48B‍\U0001F468{m}")).Take(20).ToArray();
        Assert.All(longest, e => Assert.True(Yanki.Core.Text.EmojiSet.Contains(e)));
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(MessageWriteStatus.Written, (await Writer.ReactAsync(React(conversationId, message.Id, users[i], longest[i], add: true), Ct)).Status);
        }

        // The counts at their largest: one more add through the batch must still fit.
        await Exec(
            "UPDATE messages SET reaction_summary = REPLACE(reaction_summary, ',1,', ',2147483646,') WHERE conversation_id = @c AND seq = 1;",
            conversationId);
        Assert.Equal(MessageWriteStatus.Written, (await Writer.ReactAsync(React(conversationId, message.Id, users[20], longest[0], add: true), Ct)).Status);

        int bytes = await fixture.ScalarAsync<int>(
            "SELECT DATALENGTH(reaction_summary) FROM messages WHERE conversation_id = @c AND seq = 1;", Ct, new SqlParameter("@c", conversationId));
        Assert.InRange(bytes, 1_700, 1_999);
        ChatMessageRecord state = (await Reader.ReadHistoryAsync(conversationId, users[0], new HistoryQuery(HistoryDirection.Latest, 0, 1), Ct))!.Messages[0];
        Assert.Equal(longest, state.Reactions!.Select(r => r.Emoji));
        Assert.Equal(int.MaxValue, state.Reactions![0].Count);
        Assert.Equal(20, state.Reactions.Sum(r => r.UserIds.Count));
    }

    /// <summary>K5: the moderator rule with the effective role, the org admin's removal, and their audit rows.</summary>
    [RequiresSqlServerFact]
    public async Task Moderators_delete_with_an_audit_row_in_the_same_transaction()
    {
        Guid[] users = await fixture.CreateUsersAsync(5, "moderate-", Ct);
        (Guid owner, Guid admin, Guid member, Guid teamOwner, Guid orgAdmin) = (users[0], users[1], users[2], users[3], users[4]);
        Guid group = await CreateGroupAsync([owner, member]);
        Guid channel = await CreateChannelAsync([owner, admin, member, teamOwner], teamOwner);
        await Exec("UPDATE conversation_members SET role = 1 WHERE conversation_id = @c AND user_id = @u;", channel, admin);

        ChatMessageRecord inGroup = await SendAsync(group, member, "group");
        ChatMessageRecord[] inChannel = [await SendAsync(channel, member, "a"), await SendAsync(channel, member, "b"), await SendAsync(channel, admin, "c")];

        // In a group nobody moderates; in a channel a member does not, an admin and the team owner do.
        Assert.Equal(DeleteStatus.NotSender, (await Writer.DeleteAsync(Delete(group, inGroup.Id, owner) with { Moderator = Moderators }, Ct)).Status);
        Assert.Equal(DeleteStatus.NotSender, (await Writer.DeleteAsync(Delete(channel, inChannel[2].Id, member) with { Moderator = Moderators }, Ct)).Status);
        DeleteResult byAdmin = await Writer.DeleteAsync(Delete(channel, inChannel[0].Id, admin) with { Moderator = Moderators }, Ct);
        Assert.Equal(DeleteStatus.Deleted, byAdmin.Status);
        Assert.True(byAdmin.Message!.DeletedByModerator);
        Assert.Equal(DeleteStatus.Deleted, (await Writer.DeleteAsync(Delete(channel, inChannel[1].Id, teamOwner) with { Moderator = Moderators }, Ct)).Status);

        // Own deletion switched off: the sender is refused unless a moderator.
        Assert.Equal(DeleteStatus.OwnDeletionDisabled, (await Writer.DeleteAsync(Delete(group, inGroup.Id, member) with { AllowOwn = false }, Ct)).Status);
        DeleteResult own = await Writer.DeleteAsync(Delete(channel, inChannel[2].Id, admin) with { AllowOwn = false, Moderator = Moderators }, Ct);
        Assert.False(own.Message!.DeletedByModerator);

        // The org admin needs no membership.
        DeleteResult removed = await Writer.DeleteAsync(Delete(group, inGroup.Id, orgAdmin) with { ByOrgAdmin = true }, Ct);
        Assert.Equal(DeleteStatus.Deleted, removed.Status);
        Assert.True(removed.Message!.DeletedByModerator);

        Assert.Equal(3, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = 'message.moderator_delete' AND actor_id IN (@a, @t, @o) AND actor_name IS NOT NULL;",
            Ct,
            new SqlParameter("@a", admin),
            new SqlParameter("@t", teamOwner),
            new SqlParameter("@o", orgAdmin)));
        Assert.Equal(4, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM message_changes WHERE conversation_id IN (@g, @c) AND kind = 1;",
            Ct,
            new SqlParameter("@g", group),
            new SqlParameter("@c", channel)));
    }

    /// <summary>
    /// P2: the reset never erases a mention above the cursor. Mentioning sends and read cursors race; afterwards the
    /// counter holds at least every mention above the member's cursor, and a full read clears it.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Mark_read_never_erases_a_mention_above_the_cursor()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "p2-", Ct);
        (Guid sender, Guid reader) = (users[0], users[1]);
        Guid conversationId = await CreateGroupAsync([sender, reader]);
        var cursors = fixture.Resolve<IReadCursorWriter>();
        var mention = new MessageMentions([reader], false);

        for (int round = 0; round < 20; round++)
        {
            Task sends = Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    await Writer.AppendAsync(Request(conversationId, sender, "@") with { Mentions = mention }, Ct);
                }
            });
            Task reads = Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    await cursors.MarkReadAsync(conversationId, reader, long.MaxValue, Ct);
                }
            });
            await Task.WhenAll(sends, reads);

            long cursor = await MemberValueAsync(conversationId, reader, "last_read_seq");
            long above = await LastSeqAsync(conversationId) - cursor;
            Assert.True(await MemberValueAsync(conversationId, reader, "mention_count") >= above, $"round {round.ToString(CultureInfo.InvariantCulture)}");
        }

        // A partial read keeps the counter; reaching last_seq clears it.
        long last = await LastSeqAsync(conversationId);
        await Writer.AppendAsync(Request(conversationId, sender, "@") with { Mentions = mention }, Ct);
        await cursors.MarkReadAsync(conversationId, reader, last, Ct);
        Assert.True(await MemberValueAsync(conversationId, reader, "mention_count") >= 1);
        Assert.Equal(MarkReadStatus.Advanced, (await cursors.MarkReadAsync(conversationId, reader, last + 1, Ct)).Status);
        Assert.Equal(0, await MemberValueAsync(conversationId, reader, "mention_count"));
    }

    /// <summary>T1, K7: the thread page's 404s, the invisible root, the range, and the envelope of incomplete summaries.</summary>
    [RequiresSqlServerFact]
    public async Task The_thread_page_applies_visibility_to_root_and_replies_apart()
    {
        Guid[] users = await fixture.CreateUsersAsync(9, "page-", Ct);
        (Guid owner, Guid late, Guid outsider) = (users[0], users[1], users[2]);
        Guid conversationId = await CreateGroupAsync([owner, users[3], users[4], users[5], users[6], users[7], users[8]]);
        ChatMessageRecord root = await SendAsync(conversationId, owner, "root");
        ChatMessageRecord lonely = await SendAsync(conversationId, owner, "lonely");
        ChatMessageRecord early = (await Writer.AppendAsync(Request(conversationId, owner, "early") with { ParentId = root.Id }, Ct)).Message!;
        await fixture.Resolve<IConversationWriter>().AddMembersAsync(conversationId, owner, [late], includeHistory: false, maxMembers: 250, Ct);
        var replies = new List<ChatMessageRecord>();
        for (int i = 0; i < 5; i++)
        {
            replies.Add((await Writer.AppendAsync(Request(conversationId, owner, $"r{i}") with { ParentId = root.Id }, Ct)).Message!);
        }

        // Six users react with one emoji: the entry lists five, so it is incomplete and the envelope answers.
        for (int i = 3; i < 9; i++)
        {
            await Writer.ReactAsync(React(conversationId, replies[0].Id, users[i], "👍", add: true), Ct);
        }

        await Writer.ReactAsync(React(conversationId, replies[1].Id, users[3], "👍", add: true), Ct);

        Assert.Null(await Reader.ReadThreadAsync(conversationId, outsider, root.Id, Latest(10), Ct));
        Assert.Null(await Reader.ReadThreadAsync(conversationId, owner, early.Id, Latest(10), Ct));
        Assert.Null(await Reader.ReadThreadAsync(conversationId, late, lonely.Id, Latest(10), Ct));

        ThreadPage forOwner = (await Reader.ReadThreadAsync(conversationId, owner, root.Id, Latest(3), Ct))!;
        Assert.Equal(new ThreadSummaryRecord(6, replies[^1].Seq, replies[^1].CreatedAt), forOwner.Root!.Thread);
        Assert.Equal(replies.Skip(2).Select(r => r.Seq), forOwner.Replies.Select(r => r.Seq));
        Assert.True(forOwner.HasMore);
        Assert.Equal((replies[2].Seq, await LastSeqAsync(conversationId)), (forOwner.RangeFrom, forOwner.RangeTo));

        ThreadPage forLate = (await Reader.ReadThreadAsync(conversationId, late, root.Id, Latest(10), Ct))!;
        Assert.Null(forLate.Root);
        Assert.Equal(replies.Select(r => r.Seq), forLate.Replies.Select(r => r.Seq));
        Assert.False(forLate.HasMore);
        Assert.Equal(early.Seq + 1, forLate.RangeFrom);
        Assert.Equal(new[] { replies[0].Id }, forLate.MyReactions!.Keys.ToArray());
        Assert.Empty(forLate.MyReactions[replies[0].Id]);

        ThreadPage after = (await Reader.ReadThreadAsync(conversationId, owner, root.Id, new HistoryQuery(HistoryDirection.After, replies[1].Seq, 2), Ct))!;
        Assert.Equal(new[] { replies[2].Seq, replies[3].Seq }, after.Replies.Select(r => r.Seq));
        Assert.Equal((replies[1].Seq + 1, replies[3].Seq), (after.RangeFrom, after.RangeTo));
        Assert.Equal(new[] { "👍" }, (await Reader.ReadThreadAsync(conversationId, users[3], root.Id, Latest(10), Ct))!.MyReactions![replies[0].Id]);
    }

    /// <summary>T3, T12: the reaction detail's pages and the loss-audit rows, membership and visibility in the statement.</summary>
    [RequiresSqlServerFact]
    public async Task Reaction_detail_and_audit_rows_answer_only_members_within_visibility()
    {
        Guid[] users = await fixture.CreateUsersAsync(6, "detail-", Ct);
        (Guid owner, Guid late, Guid outsider) = (users[0], users[1], users[2]);
        Guid conversationId = await CreateGroupAsync([owner, users[3], users[4], users[5]]);
        ChatMessageRecord hidden = await SendAsync(conversationId, owner, "hidden");
        await fixture.Resolve<IConversationWriter>().AddMembersAsync(conversationId, owner, [late], includeHistory: false, maxMembers: 250, Ct);
        ChatMessageRecord seen = await SendAsync(conversationId, owner, "seen");
        Guid[] reactors = [users[3], users[4], users[5], late];
        foreach (Guid user in reactors)
        {
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(5));
            await Writer.ReactAsync(React(conversationId, seen.Id, user, "🎉", add: true), Ct);
        }

        Assert.Null(await Reader.ReadReactionUsersAsync(conversationId, outsider, seen.Id, "🎉", null, 10, Ct));
        Assert.Null(await Reader.ReadReactionUsersAsync(conversationId, late, hidden.Id, "🎉", null, 10, Ct));
        ReactionUsersPage first = (await Reader.ReadReactionUsersAsync(conversationId, late, seen.Id, "🎉", null, 3, Ct))!;
        Assert.Equal(reactors.Take(3), first.UserIds);
        ReactionUsersPage rest = (await Reader.ReadReactionUsersAsync(conversationId, late, seen.Id, "🎉", first.Next, 3, Ct))!;
        Assert.Equal([late], rest.UserIds);
        Assert.Null(rest.Next);
        Assert.Empty((await Reader.ReadReactionUsersAsync(conversationId, late, seen.Id, "👍", null, 3, Ct))!.UserIds);

        Assert.Null(await Reader.ReadAuditRangeAsync(conversationId, outsider, 1, 10, Ct));
        AuditRange forLate = (await Reader.ReadAuditRangeAsync(conversationId, late, 1, 1_000, Ct))!;
        Assert.Equal((1L, 2L, 4L), (forLate.FromSeq, forLate.ToSeq, forLate.LastRev));
        Assert.Equal([new AuditRow(2, seen.Id, 4)], forLate.Rows);
        AuditRange forOwner = (await Reader.ReadAuditRangeAsync(conversationId, owner, 1, 1_000, Ct))!;
        Assert.Equal([new AuditRow(1, hidden.Id, 0), new AuditRow(2, seen.Id, 4)], forOwner.Rows);
        AuditRange empty = (await Reader.ReadAuditRangeAsync(conversationId, owner, 3, 5, Ct))!;
        Assert.True(empty.ToSeq < empty.FromSeq);
        Assert.Empty(empty.Rows);
    }

    /// <summary>T6: the sync row's channel fields, the General flag and the member's settings.</summary>
    [RequiresSqlServerFact]
    public async Task The_sync_row_carries_the_channel_and_member_fields()
    {
        Guid[] users = await fixture.CreateUsersAsync(2, "sync-", Ct);
        Guid channel = await CreateChannelAsync(users, users[0], general: true);
        await Exec(
            "UPDATE conversation_members SET muted = 1, notify_level = 1 WHERE conversation_id = @c AND user_id = @u;",
            channel,
            users[1]);
        await Exec("UPDATE conversations SET topic = N'konu', visibility = 1 WHERE id = @c;", channel);

        SyncConversationRecord row = (await Reader.ReadSyncAsync(users[1], Ct)).Single(r => r.Id == channel);
        Assert.NotNull(row.TeamId);
        Assert.Equal(ChannelVisibility.Private, row.Visibility);
        Assert.True(row.General);
        Assert.Equal("konu", row.Topic);
        Assert.True(row.Muted);
        Assert.Equal(NotifyLevel.Mentions, row.NotifyLevel);
        Assert.False(row.Archived);
    }

    private static HistoryQuery Latest(int limit) => new(HistoryDirection.Latest, 0, limit);

    private static ChatAppendRequest Request(Guid conversationId, Guid senderId, string body) =>
        new(conversationId, senderId, Guid.NewGuid(), body, null);

    private static MessageDeleteRequest Delete(Guid conversationId, Guid messageId, Guid actorId) =>
        new(conversationId, messageId, actorId, AllowOwn: true, ConversationRoleRequirement.Nobody);

    private MessageEditRequest Edit(Guid conversationId, Guid messageId, Guid editorId, string body) =>
        new(conversationId, messageId, editorId, body, null, fixture.Clock.GetUtcNow().UtcDateTime, 0, Everyone, 3_000);

    private ReactionWriteRequest React(Guid conversationId, Guid messageId, Guid userId, string emoji, bool add) =>
        new(conversationId, messageId, userId, emoji, add, 20, 3_000, fixture.Clock.GetUtcNow().UtcDateTime);

    private async Task<ChatMessageRecord> SendAsync(Guid conversationId, Guid senderId, string body)
    {
        AppendResult result = await Writer.AppendAsync(Request(conversationId, senderId, body), Ct);
        Assert.Equal(AppendStatus.Appended, result.Status);
        return result.Message!;
    }

    private async Task<Guid> CreateGroupAsync(Guid[] users)
    {
        GroupCreateResult created = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(users[0], Guid.NewGuid(), users.Skip(1).ToArray(), "test"),
            Ct);
        Assert.Equal(CreateStatus.Created, created.Status);
        return created.Conversation!.Id;
    }

    /// <summary>A channel of a fresh team owned by <paramref name="teamOwner"/>: a group turned into a team's channel.</summary>
    private async Task<Guid> CreateChannelAsync(Guid[] members, Guid teamOwner, bool general = false)
    {
        Guid channel = await CreateGroupAsync(members);
        Guid team = Guid.NewGuid();
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            INSERT INTO teams (id, home_domain, slug, name, description, is_private, archived, general_conversation_id, created_by, created_at, updated_at)
            VALUES (@t, N'yanki.test', @slug, N'team', NULL, 0, 0, NULL, @o, SYSUTCDATETIME(), SYSUTCDATETIME());
            INSERT INTO team_members (team_id, user_id, role, joined_at) VALUES (@t, @o, 1, SYSUTCDATETIME());
            UPDATE conversations SET type = 2, team_id = @t, visibility = 0 WHERE id = @c;
            IF @general = 1 UPDATE teams SET general_conversation_id = @c WHERE id = @t;
            """,
            connection);
        command.Parameters.AddWithValue("@t", team);
        command.Parameters.AddWithValue("@slug", team.ToString("N"));
        command.Parameters.AddWithValue("@o", teamOwner);
        command.Parameters.AddWithValue("@c", channel);
        command.Parameters.AddWithValue("@general", general);
        await command.ExecuteNonQueryAsync(Ct);
        return channel;
    }

    private async Task AssertSummaryMatchesReactionsAsync(ChatMessageRecord message)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT r.emoji, r.user_id FROM reactions AS r
            WHERE r.message_id = (SELECT id FROM messages WHERE conversation_id = @c AND seq = @s)
            ORDER BY r.created_at;
            """,
            connection);
        command.Parameters.AddWithValue("@c", message.ConversationId);
        command.Parameters.AddWithValue("@s", message.Seq);
        var stored = new List<(string Emoji, Guid User)>();
        await using (SqlDataReader reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                stored.Add((reader.GetString(0), reader.GetGuid(1)));
            }
        }

        IReadOnlyList<ReactionGroupRecord> summary = message.Reactions!;
        Assert.Equal(stored.Select(s => s.Emoji).Distinct().Order(StringComparer.Ordinal), summary.Select(g => g.Emoji).Order(StringComparer.Ordinal));
        Assert.True(summary.Sum(g => g.UserIds.Count) <= 20);
        foreach (ReactionGroupRecord group in summary)
        {
            Guid[] reacted = stored.Where(s => s.Emoji == group.Emoji).Select(s => s.User).ToArray();
            Assert.Equal(reacted.Length, group.Count);
            Assert.InRange(group.UserIds.Count, 0, 5);
            Assert.All(group.UserIds, u => Assert.Contains(u, reacted));
            Assert.Equal(group.UserIds.Count, group.UserIds.Distinct().Count());
        }
    }

    private Task<long> LastSeqAsync(Guid conversationId) => ConversationValueAsync(conversationId, "last_seq");

    private async Task<long> ConversationValueAsync(Guid conversationId, string column) =>
        await fixture.ScalarAsync<long>($"SELECT {column} FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversationId));

    private async Task<long> MemberValueAsync(Guid conversationId, Guid userId, string column) =>
        await fixture.ScalarAsync<long>(
            $"SELECT {column} FROM conversation_members WHERE conversation_id = @c AND user_id = @u;",
            Ct,
            new SqlParameter("@c", conversationId),
            new SqlParameter("@u", userId));

    private async Task Exec(string sql, Guid conversationId, Guid? userId = null)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@c", conversationId);
        if (userId.HasValue)
        {
            command.Parameters.AddWithValue("@u", userId.Value);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }
}
