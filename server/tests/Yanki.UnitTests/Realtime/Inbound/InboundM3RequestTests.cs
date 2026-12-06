using Yanki.Core.Conversations;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Protocol.V1;
using Yanki.Realtime.Diagnostics;
using Yanki.UnitTests.Realtime.Delivery;

namespace Yanki.UnitTests.Realtime.Inbound;

/// <summary>
/// M3 requests on the WebSocket (docs/protocol.md "Gönderim (M3)", "Düzenleme", "Reaksiyon"): the hub's part of the
/// evaluation order (frame, size, budget; the first failing step answers and the use case is never called), the
/// meaning of the edit and reaction acks, the fixed refusal texts, the Welcome announcement, and the resync counter of
/// an inbound path (P14 a). In the delivery collection because one test reads the process's instrument dump.
/// </summary>
[Collection(DeliveryInstruments.Collection)]
public sealed class InboundM3RequestTests
{
    private static readonly Guid Alice = Guid.CreateVersion7();
    private static readonly string C = Guid.CreateVersion7().ToString();
    private static readonly string M = Guid.CreateVersion7().ToString();
    private static readonly string Bob = Guid.CreateVersion7().ToString();

    public static TheoryData<string, int, ErrorCode> EditOrder => new()
    {
        // Step 1 before step 2: a list that is both too long and repeats an id is a frame error.
        { "repeated-mention-over-limit", NodeFeatureLevel.Current, ErrorCode.InvalidFrame },
        { "invalid-message-id", NodeFeatureLevel.Current, ErrorCode.InvalidFrame },
        // An empty body is a frame error at step 1 on a level-3 node only; a level-4 node lets it through to the budget
        // (and refuses it for a message that is no file at step 5b, after the message step: "Düzenleme (M4)").
        { "empty-body", NodeFeatureLevel.M3, ErrorCode.InvalidFrame },
        { "empty-body", NodeFeatureLevel.M4, ErrorCode.RateLimited },
        // Step 2 before step 3: the budget is empty in every case below, yet size answers first.
        { "body-too-long", NodeFeatureLevel.Current, ErrorCode.LimitExceeded },
        { "mentions-over-limit", NodeFeatureLevel.Current, ErrorCode.LimitExceeded },
        { "budget", NodeFeatureLevel.Current, ErrorCode.RateLimited },
    };

    [Theory]
    [MemberData(nameof(EditOrder))]
    public async Task An_edit_is_answered_by_its_first_failing_step_without_reaching_the_use_case(string scenario, int level, ErrorCode expected)
    {
        using var harness = new InboundHarness(
            o => { o.UserSendBurst = 1; o.UserSendPerSecond = 0.001; },
            c => { c.MaxBodyLength = 10; c.MaxMentionsPerMessage = 2; },
            featureLevel: level);
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();

        // Spend the one send token so that only a check before the budget can answer.
        await harness.SendAsync(connection, new ClientFrame { Rid = "s", SendMessage = new SendMessage { ConversationId = C, ClientMsgId = M, Body = "x" } });
        Assert.Equal("s", (await connection.NextAsync()).Ack.Rid);
        int calls = harness.Commands.Calls.Count;

        string upper = Bob.ToUpperInvariant();
        var edit = new EditMessage { ConversationId = C, MessageId = M, Body = "edited" };
        switch (scenario)
        {
            case "repeated-mention-over-limit":
                edit.Mentions = new Mentions { UserIds = { Bob, Guid.CreateVersion7().ToString(), upper } };
                break;
            case "invalid-message-id":
                edit.MessageId = "nope";
                break;
            case "empty-body":
                edit.Body = string.Empty;
                break;
            case "body-too-long":
                edit.Body = "01234567890";
                break;
            case "mentions-over-limit":
                edit.Mentions = new Mentions { UserIds = { Bob, Guid.CreateVersion7().ToString(), Guid.CreateVersion7().ToString() } };
                break;
        }

        await harness.SendAsync(connection, new ClientFrame { Rid = "e", EditMessage = edit });
        ServerFrame reply = await connection.NextAsync();

        Assert.Equal(expected, reply.Error.Code);
        Assert.Equal("e", reply.Error.Rid);
        Assert.Equal(calls, harness.Commands.Calls.Count);
    }

    [Fact]
    public async Task Edit_and_reaction_acks_carry_the_message_id_and_the_use_cases_rev()
    {
        using var harness = new InboundHarness();
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();
        harness.Commands.OnEdit = _ => new EditOutcome(ChatCommandStatus.Ok, Guid.Parse(M), 0);
        harness.Commands.OnReact = r => new ReactionOutcome(ChatCommandStatus.Ok, r.MessageId, r.Add ? 11 : 12);

        await harness.SendAsync(connection, new ClientFrame
        {
            Rid = "e",
            EditMessage = new EditMessage { ConversationId = C, MessageId = M.ToUpperInvariant(), Body = "b", Mentions = new Mentions { Everyone = true } },
        });
        await harness.SendAsync(connection, new ClientFrame { Rid = "a", AddReaction = new AddReaction { ConversationId = C, MessageId = M, Emoji = "👍" } });
        await harness.SendAsync(connection, new ClientFrame { Rid = "r", RemoveReaction = new RemoveReaction { ConversationId = C, MessageId = M, Emoji = "👍" } });

        Ack edit = (await connection.NextAsync()).Ack;
        Ack add = (await connection.NextAsync()).Ack;
        Ack remove = (await connection.NextAsync()).Ack;
        Assert.Equal(("e", M, 0L), (edit.Rid, edit.Id, edit.Rev));
        Assert.Equal(("a", M, 11L), (add.Rid, add.Id, add.Rev));
        Assert.Equal(("r", M, 12L), (remove.Rid, remove.Id, remove.Rev));
        Assert.Equal(0, edit.Seq);

        EditCommand editCommand = harness.Commands.Calls.OfType<EditCommand>().Single();
        Assert.Equal(harness.Options.MaxFrameBytes, editCommand.MaxFrameBytes);
        Assert.True(editCommand.Mentions is { Everyone: true, UserIds.Count: 0 });
        ReactionCommand[] reactions = [.. harness.Commands.Calls.OfType<ReactionCommand>()];
        Assert.Equal([true, false], reactions.Select(static r => r.Add));
        Assert.All(reactions, r => Assert.Equal(harness.Options.MaxFrameBytes, r.MaxFrameBytes));
    }

    [Fact]
    public async Task A_reaction_checks_the_emoji_first_and_spends_its_own_budget_not_the_send_budget()
    {
        using var harness = new InboundHarness(o => { o.UserReactionBurst = 1; o.UserReactionPerSecond = 0.001; });
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();

        await harness.SendAsync(connection, React("r1", "👍"));
        await harness.SendAsync(connection, React("r2", "👍"));
        await harness.SendAsync(connection, React("r3", "❤")); // not fully qualified: a frame error even with the budget empty
        await harness.SendAsync(connection, new ClientFrame { Rid = "s", SendMessage = new SendMessage { ConversationId = C, ClientMsgId = M, Body = "x" } });

        Assert.Equal("r1", (await connection.NextAsync()).Ack.Rid);
        Assert.Equal(ErrorCode.RateLimited, (await connection.NextAsync()).Error.Code);
        Assert.Equal(ErrorCode.InvalidFrame, (await connection.NextAsync()).Error.Code);
        Assert.Equal("s", (await connection.NextAsync()).Ack.Rid);
        Assert.Single(harness.Commands.Calls.OfType<ReactionCommand>());
    }

    [Fact]
    public async Task A_send_passes_its_m3_fields_and_checks_them_before_the_budget()
    {
        using var harness = new InboundHarness(configureChat: c => c.MaxMentionsPerMessage = 1);
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();
        string root = Guid.CreateVersion7().ToString();

        await harness.SendAsync(connection, Send("bad-parent", parentId: "0"));
        await harness.SendAsync(connection, Send("two", mentions: new Mentions { UserIds = { Bob, Guid.CreateVersion7().ToString() } }));
        await harness.SendAsync(connection, Send("reply", parentId: root, mentions: new Mentions { UserIds = { Bob }, Everyone = true }));
        await harness.SendAsync(connection, Send("plain", mentions: new Mentions()));

        Assert.Equal(ErrorCode.InvalidFrame, (await connection.NextAsync()).Error.Code);
        Assert.Equal(ErrorCode.LimitExceeded, (await connection.NextAsync()).Error.Code);
        Assert.Equal("reply", (await connection.NextAsync()).Ack.Rid);
        Assert.Equal("plain", (await connection.NextAsync()).Ack.Rid);

        SendCommand[] sends = [.. harness.Commands.Calls.OfType<SendCommand>()];
        Assert.Equal(2, sends.Length);
        Assert.Equal(Guid.Parse(root), sends[0].ParentId);
        Assert.True(sends[0].Mentions is { Everyone: true } list && list.UserIds.SequenceEqual([Guid.Parse(Bob)]));
        Assert.Null(sends[1].ParentId);
        Assert.Null(sends[1].Mentions); // an empty list is no list: an M2 send
    }

    public static TheoryData<string, ChatRefusal, string> Refusals => new()
    {
        { "send", ChatRefusal.Archived, "The conversation is archived." },
        { "send", ChatRefusal.EveryoneNotAllowed, "Mentioning everyone is not allowed here." },
        { "edit", ChatRefusal.EditWindowPassed, "The edit window has passed." },
        { "edit", ChatRefusal.None, "Only the sender may edit a message." },
        { "delete", ChatRefusal.Archived, "The conversation is archived." },
        { "react", ChatRefusal.Archived, "The conversation is archived." },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_refusal_is_forbidden_with_the_protocols_fixed_text(string request, ChatRefusal refusal, string text)
    {
        using var harness = new InboundHarness();
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();
        harness.Commands.OnSend = _ => new SendOutcome(ChatCommandStatus.Forbidden, Refusal: refusal);
        harness.Commands.OnEdit = _ => new EditOutcome(ChatCommandStatus.Forbidden, Refusal: refusal);
        harness.Commands.OnDelete = _ => new DeleteOutcome(ChatCommandStatus.Forbidden, Refusal: refusal);
        harness.Commands.OnReact = _ => new ReactionOutcome(ChatCommandStatus.Forbidden, Refusal: refusal);

        await harness.SendAsync(connection, request switch
        {
            "send" => Send("x"),
            "edit" => new ClientFrame { Rid = "x", EditMessage = new EditMessage { ConversationId = C, MessageId = M, Body = "b" } },
            "delete" => new ClientFrame { Rid = "x", DeleteMessage = new DeleteMessage { ConversationId = C, MessageId = M } },
            _ => React("x", "👍"),
        });

        Error error = (await connection.NextAsync()).Error;
        Assert.Equal(ErrorCode.Forbidden, error.Code);
        Assert.Equal(text, error.Message);
    }

    [Fact]
    public async Task Welcome_announces_m3_and_its_limits_only_at_level_three_and_requests_are_processed_at_any_level()
    {
        using (var m2 = new InboundHarness(featureLevel: 0, lossAudit: true))
        {
            FakeConnection connection = await m2.ConnectAsync(Alice);
            Welcome welcome = (await connection.NextAsync()).Welcome;
            Assert.Equal(0u, welcome.FeatureLevel);
            Assert.Equal(0u, welcome.Limits.MaxMentionsPerMessage);
            Assert.Equal(0u, welcome.Limits.ReactionsPerSecond);
            Assert.False(welcome.Limits.LossAuditEnabled);

            // P19 b: the level gates the announcement only.
            await m2.SendAsync(connection, React("r", "👍"));
            Assert.Equal("r", (await connection.NextAsync()).Ack.Rid);
        }

        using var m3 = new InboundHarness(o => o.UserReactionPerSecond = 2.5, c => c.EditWindowSeconds = 900, featureLevel: NodeFeatureLevel.M3);
        Welcome announced = (await (await m3.ConnectAsync(Alice)).NextAsync()).Welcome;
        Assert.Equal(3u, announced.FeatureLevel);
        Assert.Equal(
            (20u, 20u, 900u, 100u, 3u, 20u),
            (announced.Limits.MaxMentionsPerMessage, announced.Limits.MaxReactionsPerMessage, announced.Limits.EditWindowSeconds,
                announced.Limits.EveryoneMaxMembers, announced.Limits.ReactionsPerSecond, announced.Limits.ReactionBurst));

        // T12: the loss audit is announced from the node's option, absent (false) while it is off (the default).
        Assert.False(announced.Limits.LossAuditEnabled);
        using var audited = new InboundHarness(lossAudit: true, featureLevel: NodeFeatureLevel.M3);
        Assert.True((await (await audited.ConnectAsync(Alice)).NextAsync()).Welcome.Limits.LossAuditEnabled);
    }

    [Fact]
    public async Task A_resume_map_over_the_limit_counts_its_resync_under_replay_plan()
    {
        using var dump = new YankiInstrumentDump();
        using var harness = new InboundHarness(o => o.MaxResumeConversations = 1);
        var hello = new Hello { ProtoVersion = 1 };
        hello.Since[Guid.CreateVersion7().ToString()] = 1;
        hello.Since[Guid.CreateVersion7().ToString()] = 1;

        FakeConnection connection = await harness.ConnectAsync(Alice, hello);
        await connection.NextAsync();

        Assert.True((await connection.NextAsync()).ResyncRequired.Full);
        Assert.Equal(1, dump.Total(YankiInstruments.Delivery.ResyncRequired, new(YankiInstruments.Tags.Reason, DeliveryMetrics.Values.ReplayPlan)));
    }

    private static ClientFrame React(string rid, string emoji) =>
        new() { Rid = rid, AddReaction = new AddReaction { ConversationId = C, MessageId = M, Emoji = emoji } };

    private static ClientFrame Send(string rid, string parentId = "", Mentions? mentions = null) => new()
    {
        Rid = rid,
        SendMessage = new SendMessage
        {
            ConversationId = C,
            ClientMsgId = Guid.CreateVersion7().ToString(),
            Body = "hello",
            ParentId = parentId,
            Mentions = mentions,
        },
    };
}
