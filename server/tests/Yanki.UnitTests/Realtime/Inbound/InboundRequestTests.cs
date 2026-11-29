using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Protocol.V1;

namespace Yanki.UnitTests.Realtime.Inbound;

/// <summary>Frame → command → reply through the per-connection queue, against fake command and delivery layers.</summary>
public sealed class InboundRequestTests
{
    private static readonly Guid Alice = Guid.CreateVersion7();

    [Fact]
    public async Task TheReadLoopNeverWaitsAndAFullQueueRefusesOnlyTheRequest()
    {
        using var harness = new InboundHarness(o => o.RequestQueueCapacity = 2);
        harness.Commands.HoldSends = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync(); // Welcome
        Guid c = Guid.CreateVersion7();

        // The first send is taken by the worker and held in the "SQL" call; the read loop returns at once.
        Assert.True(harness.SendAsync(connection, Send("r1", c)).AsTask().IsCompletedSuccessfully);
        await WaitUntilAsync(() => harness.Commands.Calls.Count == 1);

        // Two more fill the queue; the fourth is refused from the read loop, ahead of the earlier replies.
        Assert.True(harness.SendAsync(connection, Send("r2", c)).AsTask().IsCompletedSuccessfully);
        Assert.True(harness.SendAsync(connection, Send("r3", c)).AsTask().IsCompletedSuccessfully);
        Assert.True(harness.SendAsync(connection, Send("r4", c)).AsTask().IsCompletedSuccessfully);
        ServerFrame refused = await connection.NextAsync();
        Assert.Equal(ErrorCode.RateLimited, refused.Error.Code);
        Assert.Equal("r4", refused.Error.Rid);
        Assert.True(refused.Error.RetryAfterMs > 0);

        harness.Commands.HoldSends.SetResult();
        Assert.Equal(["r1", "r2", "r3"], [(await connection.NextAsync()).Ack.Rid, (await connection.NextAsync()).Ack.Rid, (await connection.NextAsync()).Ack.Rid]);
    }

    [Fact]
    public async Task ThePerUserBudgetAnswersTheRequestNotTheConnection()
    {
        using var harness = new InboundHarness(o => { o.UserSendBurst = 2; o.UserSendPerSecond = 0.01; });
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();
        Guid c = Guid.CreateVersion7();

        foreach (string rid in new[] { "r1", "r2", "r3" })
        {
            await harness.SendAsync(connection, Send(rid, c));
        }

        Assert.Equal(ServerFrame.BodyOneofCase.Ack, (await connection.NextAsync()).BodyCase);
        Assert.Equal(ServerFrame.BodyOneofCase.Ack, (await connection.NextAsync()).BodyCase);
        ServerFrame third = await connection.NextAsync();
        Assert.Equal(ErrorCode.RateLimited, third.Error.Code);
        Assert.InRange(third.Error.RetryAfterMs, 1u, 100_000u);
        Assert.Equal(2, harness.Commands.Calls.Count);

        // The connection keeps answering everything else.
        await harness.SendAsync(connection, new ClientFrame { Rid = "r4", MarkRead = new MarkRead { ConversationId = c.ToString(), Seq = 1 } });
        Assert.Equal("r4", (await connection.NextAsync()).Ack.Rid);
    }

    public static TheoryData<string, ErrorCode> Rejections => new()
    {
        { "bad-conversation", ErrorCode.InvalidFrame },
        { "zero-client-msg-id", ErrorCode.InvalidFrame },
        { "empty-body", ErrorCode.InvalidFrame },
        { "metadata-array", ErrorCode.InvalidFrame },
        { "body-too-long", ErrorCode.LimitExceeded },
        { "metadata-too-large", ErrorCode.LimitExceeded },
        { "not-member", ErrorCode.NotFound },
        { "conflict", ErrorCode.Conflict },
        { "conversation-budget", ErrorCode.RateLimited },
        { "unavailable", ErrorCode.Unavailable },
        { "bug", ErrorCode.Internal },
        { "delete-disabled", ErrorCode.Forbidden },
        { "negative-read", ErrorCode.InvalidFrame },
    };

    [Theory]
    [MemberData(nameof(Rejections))]
    public async Task RequestsMapOntoTheProtocolsErrors(string scenario, ErrorCode expected)
    {
        using var harness = new InboundHarness(configureChat: o => { o.MaxBodyLength = 10; o.MaxMetadataBytes = 16; });
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();
        string c = Guid.CreateVersion7().ToString();
        string id = Guid.CreateVersion7().ToString();
        harness.Commands.OnSend = scenario switch
        {
            "not-member" => _ => new SendOutcome(ChatCommandStatus.NotFound),
            "conflict" => _ => new SendOutcome(ChatCommandStatus.Conflict),
            "conversation-budget" => _ => new SendOutcome(ChatCommandStatus.RateLimited, RetryAfter: TimeSpan.FromMilliseconds(40)),
            "unavailable" => _ => throw new DataUnavailableException(),
            "bug" => _ => throw new InvalidOperationException("boom"),
            _ => null,
        };
        harness.Commands.OnDelete = _ => new DeleteOutcome(ChatCommandStatus.Forbidden, DeletionDisabled: true);

        ClientFrame frame = scenario switch
        {
            "bad-conversation" => Send("r", "not-a-uuid"),
            "zero-client-msg-id" => new ClientFrame { Rid = "r", SendMessage = new SendMessage { ConversationId = c, ClientMsgId = Guid.Empty.ToString(), Body = "x" } },
            "empty-body" => Send("r", c, body: string.Empty),
            "metadata-array" => Send("r", c, metadata: "[1]"),
            "body-too-long" => Send("r", c, body: "01234567890"),
            "metadata-too-large" => Send("r", c, metadata: "{\"k\":\"0123456789abc\"}"),
            "delete-disabled" => new ClientFrame { Rid = "r", DeleteMessage = new DeleteMessage { ConversationId = c, MessageId = id } },
            "negative-read" => new ClientFrame { Rid = "r", MarkRead = new MarkRead { ConversationId = c, Seq = -1 } },
            _ => Send("r", c),
        };

        await harness.SendAsync(connection, frame);
        ServerFrame reply = await connection.NextAsync();

        Assert.Equal(expected, reply.Error.Code);
        Assert.Equal("r", reply.Error.Rid);
        Assert.Equal(expected == ErrorCode.RateLimited, reply.Error.RetryAfterMs > 0);
        if (scenario == "delete-disabled")
        {
            Assert.Equal("Deleting messages is not enabled.", reply.Error.Message);
        }
    }

    [Fact]
    public async Task ARequestWithoutRidIsInvalidWithoutRid()
    {
        using var harness = new InboundHarness();
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();

        await harness.SendAsync(connection, Send(string.Empty, Guid.CreateVersion7().ToString()));

        ServerFrame reply = await connection.NextAsync();
        Assert.Equal(ErrorCode.InvalidFrame, reply.Error.Code);
        Assert.Empty(reply.Error.Rid);
        Assert.Empty(harness.Commands.Calls);
    }

    [Fact]
    public async Task TypingNeedsTheAuthorisedFocusAndAtMostOnePerInterval()
    {
        using var harness = new InboundHarness();
        FakeConnection connection = await harness.ConnectAsync(Alice);
        await connection.NextAsync();
        Guid member = Guid.CreateVersion7();
        Guid other = Guid.CreateVersion7();
        harness.Authz.Readable.Add(member);

        await harness.SendAsync(connection, Typing(member));
        await harness.SendAsync(connection, new ClientFrame { Rid = "f1", Focus = new Focus { ConversationIds = { member.ToString(), other.ToString() } } });
        Assert.Equal(ErrorCode.NotFound, (await connection.NextAsync()).Error.Code);
        await harness.SendAsync(connection, new ClientFrame { Rid = "f2", Focus = new Focus { ConversationIds = { member.ToString() } } });
        Assert.Equal("f2", (await connection.NextAsync()).Ack.Rid);

        await harness.SendAsync(connection, Typing(other));
        await harness.SendAsync(connection, Typing(member));
        await harness.SendAsync(connection, Typing(member));
        harness.Time.Advance(TimeSpan.FromMilliseconds(harness.Options.TypingMinIntervalMs));
        await harness.SendAsync(connection, Typing(member));

        Assert.Equal([member, member], harness.Delivery.Typings.Select(t => t.Conversation));
    }

    private static ClientFrame Typing(Guid c) => new() { Typing = new Typing { ConversationId = c.ToString() } };

    private static ClientFrame Send(string rid, Guid c) => Send(rid, c.ToString());

    private static ClientFrame Send(string rid, string c, string body = "hello", string metadata = "") => new()
    {
        Rid = rid,
        SendMessage = new SendMessage { ConversationId = c, ClientMsgId = Guid.CreateVersion7().ToString(), Body = body, Metadata = metadata },
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }
}
