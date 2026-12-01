using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Ids;

namespace Yanki.IntegrationTests.Chat;

/// <summary>
/// The M3 use cases (docs/protocol.md "Gönderim (M3)", "Düzenleme", "Reaksiyon", "Silme (M3)") against a scripted
/// writer: the batch's own order is SQL's (m3-message-data); what is pinned here is the part that lives in Core. Where
/// the per-conversation budget sits (after membership, kept by every later refusal, given back only by a non-member),
/// which answer and fixed text each batch outcome becomes, which events follow, and which rules go into the batch as
/// parameters (T5: the rule table's entries; the limits; the one fit formula).
/// </summary>
public sealed class ChatCommandsM3Tests
{
    private const int MaxFrameBytes = 64 * 1024;

    private readonly InMemoryChatStore _store = new();
    private readonly ScriptedWriter _writer = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    public static TheoryData<MessageWriteStatus, ChatCommandStatus, ChatRefusal, bool> EditOutcomes => new()
    {
        { MessageWriteStatus.NotMember, ChatCommandStatus.NotFound, ChatRefusal.None, false },
        { MessageWriteStatus.MessageNotFound, ChatCommandStatus.NotFound, ChatRefusal.None, true },
        { MessageWriteStatus.NotSender, ChatCommandStatus.Forbidden, ChatRefusal.None, true },
        { MessageWriteStatus.NoChange, ChatCommandStatus.Ok, ChatRefusal.None, true },
        { MessageWriteStatus.Archived, ChatCommandStatus.Forbidden, ChatRefusal.Archived, true },
        { MessageWriteStatus.EditWindowPassed, ChatCommandStatus.Forbidden, ChatRefusal.EditWindowPassed, true },
        { MessageWriteStatus.EveryoneNotAllowed, ChatCommandStatus.Forbidden, ChatRefusal.EveryoneNotAllowed, true },
        { MessageWriteStatus.TooLarge, ChatCommandStatus.LimitExceeded, ChatRefusal.None, true },
        { MessageWriteStatus.Written, ChatCommandStatus.Ok, ChatRefusal.None, true },
    };

    public static TheoryData<MessageWriteStatus, ChatCommandStatus, ChatRefusal, bool> ReactionOutcomes => new()
    {
        { MessageWriteStatus.NotMember, ChatCommandStatus.NotFound, ChatRefusal.None, false },
        { MessageWriteStatus.MessageNotFound, ChatCommandStatus.NotFound, ChatRefusal.None, true },
        { MessageWriteStatus.NoChange, ChatCommandStatus.Ok, ChatRefusal.None, true },
        { MessageWriteStatus.Archived, ChatCommandStatus.Forbidden, ChatRefusal.Archived, true },
        { MessageWriteStatus.TooManyReactions, ChatCommandStatus.LimitExceeded, ChatRefusal.None, true },
        { MessageWriteStatus.TooLarge, ChatCommandStatus.LimitExceeded, ChatRefusal.None, true },
        { MessageWriteStatus.Written, ChatCommandStatus.Ok, ChatRefusal.None, true },
    };

    public static TheoryData<DeleteStatus, ChatCommandStatus, ChatRefusal, bool> DeleteOutcomes => new()
    {
        { DeleteStatus.NotMember, ChatCommandStatus.NotFound, ChatRefusal.None, false },
        { DeleteStatus.MessageNotFound, ChatCommandStatus.NotFound, ChatRefusal.None, true },
        { DeleteStatus.NotSender, ChatCommandStatus.Forbidden, ChatRefusal.None, true },
        { DeleteStatus.OwnDeletionDisabled, ChatCommandStatus.Forbidden, ChatRefusal.DeletionDisabled, true },
        { DeleteStatus.AlreadyDeleted, ChatCommandStatus.Ok, ChatRefusal.None, true },
        { DeleteStatus.Archived, ChatCommandStatus.Forbidden, ChatRefusal.Archived, true },
        { DeleteStatus.Deleted, ChatCommandStatus.Ok, ChatRefusal.None, true },
    };

    public static TheoryData<AppendStatus, ChatCommandStatus, ChatRefusal, bool> SendOutcomes => new()
    {
        { AppendStatus.NotMember, ChatCommandStatus.NotFound, ChatRefusal.None, false },
        { AppendStatus.Conflict, ChatCommandStatus.Conflict, ChatRefusal.None, false },
        { AppendStatus.RootNotFound, ChatCommandStatus.NotFound, ChatRefusal.None, true },
        { AppendStatus.EveryoneNotAllowed, ChatCommandStatus.Forbidden, ChatRefusal.EveryoneNotAllowed, true },
        { AppendStatus.Archived, ChatCommandStatus.Forbidden, ChatRefusal.Archived, true },
        { AppendStatus.Appended, ChatCommandStatus.Ok, ChatRefusal.None, true },
    };

    [Theory]
    [MemberData(nameof(EditOutcomes))]
    public async Task An_edit_answers_each_batch_outcome_and_keeps_the_budget_after_membership(
        MessageWriteStatus outcome, ChatCommandStatus status, ChatRefusal refusal, bool keepsToken)
    {
        (IChatCommands commands, Guid user, Guid channel) = BuildWithBudget();
        _writer.Edit = _ => Result(outcome, channel, user, rev: 7);

        EditOutcome answer = await commands.EditAsync(new EditCommand(user, channel, UuidV7.Shared.Next(), "yeni", null, MaxFrameBytes), CancellationToken.None);

        Assert.Equal((status, refusal), (answer.Status, answer.Refusal));
        Assert.Equal(outcome is MessageWriteStatus.Written or MessageWriteStatus.NoChange ? 7 : 0, answer.Rev);
        Assert.Equal(outcome == MessageWriteStatus.Written ? 1 : 0, _store.Events.OfType<MessageChangedEvent>().Count());
        await AssertTokenAsync(commands, user, channel, keepsToken);
    }

    [Theory]
    [MemberData(nameof(ReactionOutcomes))]
    public async Task A_reaction_answers_each_batch_outcome_and_only_a_write_sends_the_event_and_the_hint(
        MessageWriteStatus outcome, ChatCommandStatus status, ChatRefusal refusal, bool keepsToken)
    {
        (IChatCommands commands, Guid user, Guid channel) = BuildWithBudget();
        _writer.React = _ => Result(outcome, channel, user, rev: 4) with { OwnEmojis = outcome is MessageWriteStatus.Written or MessageWriteStatus.NoChange ? ["👍"] : null };

        ReactionOutcome answer = await commands.ReactAsync(new ReactionCommand(user, channel, UuidV7.Shared.Next(), "👍", Add: true, MaxFrameBytes), CancellationToken.None);

        Assert.Equal((status, refusal), (answer.Status, answer.Refusal));
        if (outcome == MessageWriteStatus.Written)
        {
            // MessageChanged to every member, then OwnReactionsUpdated with the reactor's complete set at the new rev.
            ChatEvent[] published = [.. _store.Events];
            Assert.Equal(2, published.Length);
            Assert.IsType<MessageChangedEvent>(published[0]);
            OwnReactionsUpdatedEvent hint = Assert.IsType<OwnReactionsUpdatedEvent>(published[1]);
            Assert.Equal((user, 4L, "👍"), (hint.UserId, hint.Rev, Assert.Single(hint.Emojis)));
        }
        else
        {
            Assert.Empty(_store.Events); // step 5: a no-change repeat has no event and no hint
        }

        await AssertTokenAsync(commands, user, channel, keepsToken);
    }

    [Theory]
    [MemberData(nameof(DeleteOutcomes))]
    public async Task A_delete_answers_each_batch_outcome_with_its_fixed_text(
        DeleteStatus outcome, ChatCommandStatus status, ChatRefusal refusal, bool keepsToken)
    {
        (IChatCommands commands, Guid user, Guid channel) = BuildWithBudget();
        Guid sender = _store.AddUser();
        _writer.Delete = _ => new DeleteResult(
            outcome,
            outcome is DeleteStatus.Deleted or DeleteStatus.AlreadyDeleted ? Message(channel, sender, rev: 3, deleted: true) : null,
            MembersRev: 1);

        DeleteOutcome answer = await commands.DeleteAsync(new DeleteCommand(user, channel, UuidV7.Shared.Next()), CancellationToken.None);

        Assert.Equal((status, refusal, outcome == DeleteStatus.OwnDeletionDisabled), (answer.Status, answer.Refusal, answer.DeletionDisabled));
        Assert.Equal(outcome is DeleteStatus.Deleted or DeleteStatus.AlreadyDeleted, answer.DeletedByModerator);
        Assert.Equal(outcome == DeleteStatus.Deleted ? 1 : 0, _store.Events.Count);
        await AssertTokenAsync(commands, user, channel, keepsToken);
    }

    [Theory]
    [MemberData(nameof(SendOutcomes))]
    public async Task An_m3_send_refused_after_membership_spends_the_budget_but_no_seq(
        AppendStatus outcome, ChatCommandStatus status, ChatRefusal refusal, bool keepsToken)
    {
        (IChatCommands commands, Guid user, Guid channel) = BuildWithBudget();
        _writer.Append = r => new AppendResult(outcome, outcome == AppendStatus.Appended ? Message(channel, user, rev: 0) : null, 1, outcome == AppendStatus.Appended);

        SendOutcome answer = await commands.SendAsync(
            new SendCommand(user, channel, UuidV7.Shared.Next(), "hi", null, ParentId: UuidV7.Shared.Next(), Mentions: new MessageMentions([], Everyone: true)),
            CancellationToken.None);

        Assert.Equal((status, refusal), (answer.Status, answer.Refusal));

        // The budget step comes before root, everyone and archive: once it is spent the next send is RATE_LIMITED
        // (classified without writing), and a request that did not pass membership gave its token back.
        _writer.Classify = _ => new AppendResult(AppendStatus.WouldAppend, null, 0, true);
        SendOutcome next = await commands.SendAsync(new SendCommand(user, channel, UuidV7.Shared.Next(), "hi", null), CancellationToken.None);
        Assert.Equal(keepsToken, next.Status == ChatCommandStatus.RateLimited);
    }

    [Fact]
    public async Task The_batches_receive_the_rule_table_the_limits_and_the_one_fit_formula()
    {
        IChatCommands commands = Build(static o =>
        {
            o.EditWindowSeconds = 900;
            o.EveryoneMaxMembers = 50;
            o.MaxMentionsPerMessage = 10;
            o.MaxReactionsPerMessage = 8;
            o.AllowDeleteOwnMessage = false;
        });
        Guid user = _store.AddUser();
        Guid peer = _store.AddUser();
        Guid group = _store.AddConversation(ConversationType.Group, "Ekip", user, peer);
        Guid message = UuidV7.Shared.Next();
        int units = MessageStateSize.MaxTextUnits(MaxFrameBytes, 10, 8);
        var moderator = new ConversationRoleRequirement(null, null, ConversationRole.Admin);
        var everyone = new EveryoneMentionRule(50, new ConversationRoleRequirement(ConversationRole.Admin, ConversationRole.Admin, ConversationRole.Admin));

        // A plain send is the M2 request (an empty list is no list); a mention of everyone carries the rule.
        await commands.SendAsync(new SendCommand(user, group, UuidV7.Shared.Next(), "hi", null, Mentions: new MessageMentions([], false)), CancellationToken.None);
        await commands.SendAsync(new SendCommand(user, group, UuidV7.Shared.Next(), "hi", null, Mentions: new MessageMentions([peer], true)), CancellationToken.None);
        await commands.SendAsync(new SendCommand(user, group, UuidV7.Shared.Next(), "hi", null, Mentions: new MessageMentions([peer], false)), CancellationToken.None);
        Assert.Collection(
            _writer.Appends,
            r => Assert.Equal((null, null, null), (r.ParentId, r.Mentions, r.Everyone)),
            r => Assert.Equal((peer, everyone), (r.Mentions!.UserIds.Single(), r.Everyone)),
            r => Assert.Null(r.Everyone));

        await commands.EditAsync(new EditCommand(user, group, message, "yeni", new MessageMentions([], false), MaxFrameBytes), CancellationToken.None);
        MessageEditRequest edit = Assert.Single(_writer.Edits);
        Assert.Equal((null, 900, everyone, units, _time.GetUtcNow().UtcDateTime), (edit.Mentions, edit.EditWindowSeconds, edit.Everyone, edit.MaxTextUnits, edit.Now));

        await commands.ReactAsync(new ReactionCommand(user, group, message, "👍", Add: false, MaxFrameBytes), CancellationToken.None);
        ReactionWriteRequest reaction = Assert.Single(_writer.Reactions);
        Assert.Equal((false, 8, units), (reaction.Add, reaction.MaxReactionsPerMessage, reaction.MaxTextUnits));

        // K5: the option no longer refuses up front (a moderator is not bound by it); the batch gets it with the moderator
        // entry. The admin removal skips membership and every budget.
        await commands.DeleteAsync(new DeleteCommand(user, group, message), CancellationToken.None);
        await commands.RemoveAsOrgAdminAsync(new ModerationActor(peer, "192.0.2.7"), group, message, CancellationToken.None);
        Assert.Collection(
            _writer.Deletes,
            d => Assert.Equal((user, false, moderator, false, (string?)null), (d.ActorId, d.AllowOwn, d.Moderator, d.ByOrgAdmin, d.ActorAddress)),
            d => Assert.Equal((peer, false, moderator, true, "192.0.2.7"), (d.ActorId, d.AllowOwn, d.Moderator, d.ByOrgAdmin, d.ActorAddress)));
    }

    [Fact]
    public async Task With_the_budget_spent_a_member_is_rate_limited_and_a_non_member_learns_nothing()
    {
        (IChatCommands commands, Guid user, Guid channel) = BuildWithBudget();
        Guid outsider = _store.AddUser();
        Guid message = UuidV7.Shared.Next();
        _writer.Edit = _ => Result(MessageWriteStatus.NoChange, channel, user, rev: 2);
        Assert.Equal(ChatCommandStatus.Ok, (await commands.EditAsync(new EditCommand(user, channel, message, "x", null, MaxFrameBytes), CancellationToken.None)).Status);
        _writer.Edits.Clear();

        Assert.Equal(ChatCommandStatus.RateLimited, (await commands.EditAsync(new EditCommand(user, channel, message, "x", null, MaxFrameBytes), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.NotFound, (await commands.EditAsync(new EditCommand(outsider, channel, message, "x", null, MaxFrameBytes), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.RateLimited, (await commands.ReactAsync(new ReactionCommand(user, channel, message, "👍", true, MaxFrameBytes), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.NotFound, (await commands.ReactAsync(new ReactionCommand(outsider, channel, message, "👍", true, MaxFrameBytes), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.RateLimited, (await commands.DeleteAsync(new DeleteCommand(user, channel, message), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.NotFound, (await commands.DeleteAsync(new DeleteCommand(outsider, channel, message), CancellationToken.None)).Status);
        Assert.Empty(_writer.Edits);
        Assert.Empty(_writer.Reactions);
        Assert.Empty(_writer.Deletes);

        // The admin removal is not a member request: no budget.
        _writer.Delete = _ => new DeleteResult(DeleteStatus.MessageNotFound, null, 0);
        Assert.Equal(ChatCommandStatus.NotFound, (await commands.RemoveAsOrgAdminAsync(new ModerationActor(outsider, null), channel, message, CancellationToken.None)).Status);
        Assert.Single(_writer.Deletes);
    }

    /// <summary>After the request under test: is the one token of the conversation's budget still spent?</summary>
    private async Task AssertTokenAsync(IChatCommands commands, Guid user, Guid channel, bool spent)
    {
        _writer.Edit = _ => Result(MessageWriteStatus.NoChange, channel, user, rev: 1);
        EditOutcome next = await commands.EditAsync(new EditCommand(user, channel, UuidV7.Shared.Next(), "x", null, MaxFrameBytes), CancellationToken.None);
        Assert.Equal(spent ? ChatCommandStatus.RateLimited : ChatCommandStatus.Ok, next.Status);
    }

    /// <summary>A channel of two members with a budget of one request per second and a burst of one.</summary>
    private (IChatCommands Commands, Guid User, Guid Channel) BuildWithBudget()
    {
        IChatCommands commands = Build(static o =>
        {
            o.LargeConversationMembers = 2;
            o.LargeConversationDeliveriesPerSecond = 2_000;
        });
        Guid user = _store.AddUser();
        Guid channel = _store.AddConversation(ConversationType.Channel, "Duyurular", [user, .. Enumerable.Range(0, 1_999).Select(_ => _store.AddUser())]);
        return (commands, user, channel);
    }

    private static MessageWriteResult Result(MessageWriteStatus status, Guid conversation, Guid sender, long rev) =>
        new(status, status is MessageWriteStatus.Written or MessageWriteStatus.NoChange ? Message(conversation, sender, rev) : null, status == MessageWriteStatus.Written ? 1 : 0);

    private static ChatMessageRecord Message(Guid conversation, Guid sender, long rev, bool deleted = false) =>
        new(UuidV7.Shared.Next(), conversation, 1, rev, sender, UuidV7.Shared.Next(), deleted ? null : "hi", null, DateTime.UtcNow, deleted ? DateTime.UtcNow : null);

    private IChatCommands Build(Action<ChatOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        ChatHostFixture.UseStore(services, _store);
        services.RemoveAll<IChatMessageWriter>();
        services.AddSingleton<IChatMessageWriter>(_writer);
        services.AddSingleton<IAuthz>(new Yanki.Identity.Authorization.Authz(new NoOrgAdmins(), _store));
        services.AddYankiChat(new ConfigurationBuilder().Build());
        services.Configure(configure);
        return services.BuildServiceProvider().GetRequiredService<IChatCommands>();
    }

    private sealed class NoOrgAdmins : Yanki.Identity.Authorization.IOrgAdminLookup
    {
        public ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }

    /// <summary>A writer whose answers the test sets; it records every request it gets.</summary>
    private sealed class ScriptedWriter : IChatMessageWriter
    {
        public Func<ChatAppendRequest, AppendResult> Append { get; set; } = r => new AppendResult(AppendStatus.NotMember, null, 0, false);

        public Func<ChatAppendRequest, AppendResult> Classify { get; set; } = r => new AppendResult(AppendStatus.NotMember, null, 0, false);

        public Func<MessageEditRequest, MessageWriteResult> Edit { get; set; } = _ => new MessageWriteResult(MessageWriteStatus.NotMember, null, 0);

        public Func<ReactionWriteRequest, MessageWriteResult> React { get; set; } = _ => new MessageWriteResult(MessageWriteStatus.NotMember, null, 0);

        public Func<MessageDeleteRequest, DeleteResult> Delete { get; set; } = _ => new DeleteResult(DeleteStatus.NotMember, null, 0);

        public List<ChatAppendRequest> Appends { get; } = [];

        public List<MessageEditRequest> Edits { get; } = [];

        public List<ReactionWriteRequest> Reactions { get; } = [];

        public List<MessageDeleteRequest> Deletes { get; } = [];

        public Task<AppendResult> AppendAsync(ChatAppendRequest request, CancellationToken cancellationToken)
        {
            Appends.Add(request);
            return Task.FromResult(Append(request));
        }

        public Task<AppendResult> ClassifyAppendAsync(ChatAppendRequest request, CancellationToken cancellationToken) => Task.FromResult(Classify(request));

        public Task<DeleteResult> DeleteAsync(Guid conversationId, Guid messageId, Guid actorId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("M3 deletes go through the request overload.");

        public Task<DeleteResult> DeleteAsync(MessageDeleteRequest request, CancellationToken cancellationToken)
        {
            Deletes.Add(request);
            return Task.FromResult(Delete(request));
        }

        public Task<MessageWriteResult> EditAsync(MessageEditRequest request, CancellationToken cancellationToken)
        {
            Edits.Add(request);
            return Task.FromResult(Edit(request));
        }

        public Task<MessageWriteResult> ReactAsync(ReactionWriteRequest request, CancellationToken cancellationToken)
        {
            Reactions.Add(request);
            return Task.FromResult(React(request));
        }
    }
}
