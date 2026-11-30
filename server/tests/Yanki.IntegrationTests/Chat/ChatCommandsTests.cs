using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Ids;
using Yanki.Core.Sessions;

namespace Yanki.IntegrationTests.Chat;

/// <summary>
/// The WebSocket use cases where the protocol's order is subtle (docs/protocol.md "Gönderim" steps 4–5,
/// "Silme"): the per-conversation budget sits after the membership check although the membership check is
/// inside the write, and a duplicate re-broadcasts only for a current member.
/// </summary>
public sealed class ChatCommandsTests
{
    private readonly InMemoryChatStore _store = new();
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task The_conversation_budget_is_spent_only_by_requests_that_pass_membership()
    {
        // 1,000 members and 1,000 deliveries per second: one send per second, burst one.
        IChatCommands commands = Build(o =>
        {
            o.LargeConversationMembers = 2;
            o.LargeConversationDeliveriesPerSecond = 1_000;
        });
        Guid[] members = Enumerable.Range(0, 1_000).Select(_ => _store.AddUser()).ToArray();
        Guid outsider = _store.AddUser();
        Guid channel = _store.AddConversation(ConversationType.Channel, "Duyurular", members);
        Guid other = _store.AddConversation(ConversationType.Group, "Ekip", members[0]);
        Guid reusedKey = UuidV7.Shared.Next();
        Assert.Equal(ChatCommandStatus.Ok, (await commands.SendAsync(Send(members[0], other, reusedKey), CancellationToken.None)).Status);

        // With a token available a non-member and a conflict take it and give it back.
        Assert.Equal(ChatCommandStatus.NotFound, (await commands.SendAsync(Send(outsider, channel), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.Conflict, (await commands.SendAsync(Send(members[0], channel, reusedKey), CancellationToken.None)).Status);
        Guid key = UuidV7.Shared.Next();
        SendOutcome first = await commands.SendAsync(Send(members[1], channel, key), CancellationToken.None);
        Assert.Equal((ChatCommandStatus.Ok, 1L), (first.Status, first.Seq));

        // Exhausted: members are rate limited (a re-broadcast too), everyone else answered as without a budget.
        SendOutcome limited = await commands.SendAsync(Send(members[2], channel), CancellationToken.None);
        Assert.Equal(ChatCommandStatus.RateLimited, limited.Status);
        Assert.InRange(limited.RetryAfter, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(1));
        Assert.Equal(ChatCommandStatus.RateLimited, (await commands.SendAsync(Send(members[1], channel, key), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.RateLimited, (await commands.DeleteAsync(new DeleteCommand(members[1], channel, first.MessageId), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.NotFound, (await commands.SendAsync(Send(outsider, channel), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.NotFound, (await commands.DeleteAsync(new DeleteCommand(outsider, channel, first.MessageId), CancellationToken.None)).Status);
        Assert.Equal(ChatCommandStatus.Conflict, (await commands.SendAsync(Send(members[0], channel, reusedKey), CancellationToken.None)).Status);
        Assert.Equal(1, (await _store.ReadSyncAsync(members[0], CancellationToken.None)).Single(c => c.Id == channel).LastSeq);

        _time.Advance(TimeSpan.FromSeconds(1));
        SendOutcome next = await commands.SendAsync(Send(members[2], channel), CancellationToken.None);
        Assert.Equal((ChatCommandStatus.Ok, 2L), (next.Status, next.Seq));
    }

    [Fact]
    public async Task A_duplicate_acks_the_original_and_re_broadcasts_only_while_the_sender_is_a_member()
    {
        IChatCommands commands = Build(static _ => { });
        Guid alice = _store.AddUser();
        Guid bob = _store.AddUser();
        Guid group = _store.AddConversation(ConversationType.Group, "Ekip", bob, alice);
        Guid key = UuidV7.Shared.Next();

        SendOutcome sent = await commands.SendAsync(Send(alice, group, key), CancellationToken.None);
        SendOutcome again = await commands.SendAsync(new SendCommand(alice, group, key, "other body", null), CancellationToken.None);

        Assert.Equal((sent.MessageId, sent.Seq, sent.CreatedAt, true), (again.MessageId, again.Seq, again.CreatedAt, again.Duplicate));
        Assert.Equal(
            [ChatEventOrigin.Live, ChatEventOrigin.Rebroadcast],
            _store.Events.OfType<MessageAppendedEvent>().Where(e => e.ConversationId == group).Select(e => e.Origin));
        Assert.Equal("hi", _store.Events.OfType<MessageAppendedEvent>().Last().Message.Body);

        await _store.RemoveMemberAsync(group, alice, alice, CancellationToken.None);
        SendOutcome afterLeaving = await commands.SendAsync(Send(alice, group, key), CancellationToken.None);

        Assert.Equal((ChatCommandStatus.Ok, sent.Seq), (afterLeaving.Status, afterLeaving.Seq));
        Assert.Equal(2, _store.Events.OfType<MessageAppendedEvent>().Count(e => e.ConversationId == group));
    }

    [Fact]
    public async Task Conversation_roles_follow_the_member_cache()
    {
        IAuthz authz = new Yanki.Identity.Authorization.Authz(new NoOrgAdmins(), _store);
        Guid owner = _store.AddUser();
        Guid member = _store.AddUser();
        Guid group = _store.AddConversation(ConversationType.Group, "Ekip", owner, member);
        Guid dm = _store.AddConversation(ConversationType.Dm, null, owner, member);

        async Task<bool> Allowed(Guid user, ConversationAction action, Guid conversation) =>
            await authz.IsAllowedAsync(new SessionPrincipal(Guid.NewGuid(), user, "corp.example", null, "User", false), action, conversation, CancellationToken.None);

        Assert.True(await Allowed(member, ConversationAction.Read, group));
        Assert.True(await Allowed(member, ConversationAction.AddMembers, group));
        Assert.True(await Allowed(member, ConversationAction.Leave, group));
        Assert.False(await Allowed(member, ConversationAction.RemoveOthers, group));
        Assert.True(await Allowed(owner, ConversationAction.RemoveOthers, group));
        Assert.True(await Allowed(member, ConversationAction.Read, dm));
        Assert.False(await Allowed(member, ConversationAction.AddMembers, dm));
        Assert.False(await Allowed(member, (ConversationAction)99, group));
    }

    private static SendCommand Send(Guid sender, Guid conversation, Guid? clientMsgId = null) =>
        new(sender, conversation, clientMsgId ?? UuidV7.Shared.Next(), "hi", null);

    private IChatCommands Build(Action<ChatOptions> configure) =>
        Services(configure).GetRequiredService<IChatCommands>();

    private ServiceProvider Services(Action<ChatOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        ChatHostFixture.UseStore(services, _store);
        services.AddSingleton<IAuthz>(new Yanki.Identity.Authorization.Authz(new NoOrgAdmins(), _store));
        services.AddYankiChat(new ConfigurationBuilder().Build());
        services.Configure(configure);
        return services.BuildServiceProvider();
    }

    private sealed class NoOrgAdmins : Yanki.Identity.Authorization.IOrgAdminLookup
    {
        public ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
