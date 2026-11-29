using Google.Protobuf;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Protocol;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// The one record→wire mapping that live delivery and the replay share: the exact text pins the shapes
/// the chat fixtures expect (send_duplicate_rebroadcast, delete_own_message, group_lifecycle): int64 as
/// strings, empty fields absent, Timestamp JSON with "Z", path only off the live path.
/// </summary>
public sealed class ChatFramesTests
{
    private static readonly Guid Conversation = Guid.Parse("0190f0a1-0000-7000-8000-000000000001");
    private static readonly Guid Message = Guid.Parse("0190f0a1-0000-7000-8000-000000000002");
    private static readonly Guid Alice = Guid.Parse("0190f0a1-0000-7000-8000-000000000003");
    private static readonly Guid Bob = Guid.Parse("0190f0a1-0000-7000-8000-000000000004");
    private static readonly Guid ClientMsg = Guid.Parse("0190f0a1-0000-7000-8000-200000000203");

    // Unspecified kind, as EF reads datetime2: taken as UTC.
    private static readonly DateTime CreatedAt = new(2026, 11, 28, 9, 0, 0, 123, DateTimeKind.Unspecified);

    [Fact]
    public void A_live_append_omits_rev_deletion_and_path()
    {
        var record = new ChatMessageRecord(Message, Conversation, 1, 0, Alice, ClientMsg, "ilk", null, CreatedAt, null);

        ServerFrame frame = ChatFrames.FromEvent(new MessageAppendedEvent(record, 1, ChatEventOrigin.Live));

        Assert.Equal(
            "{ \"message\": { \"id\": \"0190f0a1-0000-7000-8000-000000000002\", \"conversationId\": \"0190f0a1-0000-7000-8000-000000000001\", "
            + "\"seq\": \"1\", \"senderId\": \"0190f0a1-0000-7000-8000-000000000003\", \"clientMsgId\": \"0190f0a1-0000-7000-8000-200000000203\", "
            + "\"body\": \"ilk\", \"createdAt\": \"2026-11-28T09:00:00.123Z\" } }",
            JsonFormatter.Default.Format(frame.MessageAppended));
        AssertRoundTrips(frame);
    }

    [Fact]
    public void A_rebroadcast_carries_its_path()
    {
        var record = new ChatMessageRecord(Message, Conversation, 1, 0, Alice, ClientMsg, "ilk", null, CreatedAt, null);

        ServerFrame frame = ChatFrames.FromEvent(new MessageAppendedEvent(record, 1, ChatEventOrigin.Rebroadcast));

        Assert.Equal(DeliveryPath.Rebroadcast, frame.MessageAppended.Path);
        Assert.Contains("\"path\": \"DELIVERY_PATH_REBROADCAST\"", FrameCodec.ToJson(frame), StringComparison.Ordinal);
    }

    [Fact]
    public void A_deleted_message_has_no_body_or_metadata_and_carries_rev_and_deletedAt()
    {
        var record = new ChatMessageRecord(
            Message, Conversation, 1, 1, Alice, ClientMsg, null, null, CreatedAt, new DateTime(2026, 11, 28, 9, 0, 1, DateTimeKind.Utc));

        ServerFrame frame = ChatFrames.MessageChanged(record, DeliveryPath.Replay);

        Assert.Equal(
            "{ \"message\": { \"id\": \"0190f0a1-0000-7000-8000-000000000002\", \"conversationId\": \"0190f0a1-0000-7000-8000-000000000001\", "
            + "\"seq\": \"1\", \"rev\": \"1\", \"senderId\": \"0190f0a1-0000-7000-8000-000000000003\", \"clientMsgId\": \"0190f0a1-0000-7000-8000-200000000203\", "
            + "\"createdAt\": \"2026-11-28T09:00:00.123Z\", \"deletedAt\": \"2026-11-28T09:00:01Z\" }, \"path\": \"DELIVERY_PATH_REPLAY\" }",
            JsonFormatter.Default.Format(frame.MessageChanged));
        AssertRoundTrips(frame);
    }

    [Fact]
    public void Creation_becomes_membership_changed_with_every_initial_member()
    {
        ServerFrame frame = ChatFrames.FromEvent(new ConversationCreatedEvent(Conversation, ConversationType.Group, 1, [Alice, Bob]));

        Assert.Equal(
            "{ \"conversationId\": \"0190f0a1-0000-7000-8000-000000000001\", \"membersRev\": \"1\", "
            + "\"addedUserIds\": [ \"0190f0a1-0000-7000-8000-000000000003\", \"0190f0a1-0000-7000-8000-000000000004\" ] }",
            JsonFormatter.Default.Format(frame.MembershipChanged));
        AssertRoundTrips(frame);
    }

    [Fact]
    public void Read_advanced_becomes_read_updated()
    {
        ServerFrame frame = ChatFrames.FromEvent(new ReadAdvancedEvent(Conversation, Alice, 7));

        Assert.Equal(
            "{ \"conversationId\": \"0190f0a1-0000-7000-8000-000000000001\", \"lastReadSeq\": \"7\" }",
            JsonFormatter.Default.Format(frame.ReadUpdated));
        Assert.True(Guid.TryParse(frame.Id, out Guid id) && id.Version == 7);
    }

    private static void AssertRoundTrips(ServerFrame frame) =>
        Assert.Equal(frame, FrameCodec.ParseServerFrame(FrameCodec.ToJson(frame)));
}
