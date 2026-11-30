using System.Text.Json;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Text;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Protocol;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// The M3 fields of the one record→wire mapping (docs/protocol.md "Mesaj nesnesinin M3 alanları"): absent when empty,
/// <c>thread: {}</c> on a root that carries an empty summary (P8), the hints' shapes, and the fit of the largest state
/// against Core's formula (<see cref="MessageStateSize"/>), which the write batches use as their bound.
/// </summary>
public sealed class ChatFramesM3Tests
{
    private static readonly Guid Conversation = Guid.Parse("0190f0a1-0000-7000-8000-000000000001");
    private static readonly Guid Message = Guid.Parse("0190f0a1-0000-7000-8000-000000000002");
    private static readonly Guid Alice = Guid.Parse("0190f0a1-0000-7000-8000-000000000003");
    private static readonly Guid Bob = Guid.Parse("0190f0a1-0000-7000-8000-000000000004");
    private static readonly Guid Root = Guid.Parse("0190f0a1-0000-7000-8000-000000000005");
    private static readonly DateTime CreatedAt = new(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Latest = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_999);

    [Fact]
    public void A_root_with_an_empty_summary_writes_thread_braces_and_nothing_else_of_m3()
    {
        var record = new ChatMessageRecord(Message, Conversation, 3, 0, Alice, Root, "kök", null, CreatedAt, null,
            Mentions: new MessageMentions([], Everyone: false), Reactions: [], Thread: ThreadSummaryRecord.Empty);

        using JsonDocument message = WireMessage(ChatFrames.MessageAppended(record));

        Assert.Equal(JsonValueKind.Object, message.RootElement.GetProperty("thread").ValueKind);
        Assert.Empty(message.RootElement.GetProperty("thread").EnumerateObject());
        foreach (string absent in new[] { "parentId", "kind", "editedAt", "mentions", "reactions", "deletedByModerator", "rev" })
        {
            Assert.False(message.RootElement.TryGetProperty(absent, out _), absent);
        }
    }

    [Fact]
    public void Every_m3_field_is_written_when_the_record_carries_it()
    {
        var record = new ChatMessageRecord(Message, Conversation, 9, 4, Alice, Root, null, null, CreatedAt, CreatedAt.AddMinutes(2),
            ParentId: Root,
            Kind: Yanki.Core.Domain.MessageKind.System,
            EditedAt: CreatedAt.AddMinutes(1),
            Mentions: new MessageMentions([Bob], Everyone: true),
            Reactions: [new ReactionGroupRecord("👍", 2, [Alice])],
            Thread: new ThreadSummaryRecord(3, 12, CreatedAt.AddMinutes(3)),
            DeletedByModerator: true);

        using JsonDocument message = WireMessage(ChatFrames.MessageChanged(record));
        JsonElement m = message.RootElement;

        Assert.Equal(Root.ToString("D"), m.GetProperty("parentId").GetString());
        Assert.Equal("MESSAGE_KIND_SYSTEM", m.GetProperty("kind").GetString());
        Assert.Equal("2026-11-28T09:01:00Z", m.GetProperty("editedAt").GetString());
        Assert.Equal([Bob.ToString("D")], m.GetProperty("mentions").GetProperty("userIds").EnumerateArray().Select(static e => e.GetString()));
        Assert.True(m.GetProperty("mentions").GetProperty("everyone").GetBoolean());
        JsonElement reaction = Assert.Single(m.GetProperty("reactions").EnumerateArray());
        Assert.Equal("👍", reaction.GetProperty("emoji").GetString());
        Assert.Equal(2, reaction.GetProperty("count").GetInt32());
        Assert.Equal(3, m.GetProperty("thread").GetProperty("replyCount").GetInt32());
        Assert.Equal("12", m.GetProperty("thread").GetProperty("lastReplySeq").GetString());
        Assert.True(m.GetProperty("deletedByModerator").GetBoolean());
    }

    [Fact]
    public void The_hints_carry_only_their_ids_and_are_told_apart_without_decoding()
    {
        ServerFrame own = ChatFrames.FromEvent(new OwnReactionsUpdatedEvent(Conversation, Alice, Message, 5, ["👍", "🎉"]));
        ServerFrame conversation = ChatFrames.FromEvent(new ConversationUpdatedEvent(Conversation, ConversationUpdateScope.Members, 2, null));
        ServerFrame team = ChatFrames.FromEvent(new TeamUpdatedEvent(Conversation, Root, TeamUpdateScope.Users, 0, [Bob]));

        Assert.Equal(
            "{ \"conversationId\": \"0190f0a1-0000-7000-8000-000000000001\", \"messageId\": \"0190f0a1-0000-7000-8000-000000000002\", "
            + "\"rev\": \"5\", \"emojis\": [ \"\\ud83d\\udc4d\", \"\\ud83c\\udf89\" ] }",
            Google.Protobuf.JsonFormatter.Default.Format(own.OwnReactionsUpdated));
        Assert.Equal(["👍", "🎉"], FrameCodec.ParseServerFrame(FrameCodec.ToJson(own)).OwnReactionsUpdated.Emojis);
        Assert.Equal(Conversation.ToString("D"), conversation.ConversationUpdated.ConversationId);
        Assert.Equal(Root.ToString("D"), team.TeamUpdated.TeamId);

        Assert.Equal("ownReactionsUpdated", ChatFrames.HintTypeTag(EncodedFrame.Encode(own).Utf8.Span));
        Assert.Equal("conversationUpdated", ChatFrames.HintTypeTag(EncodedFrame.Encode(conversation).Utf8.Span));
        Assert.Equal("teamUpdated", ChatFrames.HintTypeTag(EncodedFrame.Encode(team).Utf8.Span));
        Assert.Equal("teamUpdated", EncodedFrame.Encode(team).TypeTag);

        // The mesh tags a published hint (sent and dropped frames) by its frame type, not as control.
        var published = new ClusterEvent(Yanki.Cluster.V1.EventKind.UserHint, Message, Conversation, 0, 0, 0, [Bob], null,
            EncodedFrame.Encode(team, ephemeral: true));
        Assert.Equal("team_updated", Yanki.Realtime.Cluster.MeshMetrics.KindTag(published));
    }

    /// <summary>
    /// The largest state the mapping can produce, with no body and no metadata, stays inside the fixed part of Core's
    /// formula; with the most body units the formula allows for a 64 KiB frame, written with the costliest escaping, it
    /// fits the frame. If the mapping ever grows past <see cref="MessageStateSize.EnvelopeBytes"/>, this fails.
    /// </summary>
    [Theory]
    [InlineData(65_536, 20, 20)]
    [InlineData(16_384, 20, 20)]
    [InlineData(65_536, 50, 30)]
    public void The_largest_state_fits_cores_formula(int maxFrameBytes, int maxMentions, int maxReactions)
    {
        long fixedBytes = MessageStateSize.EnvelopeBytes + MessageStateSize.MentionListBytes(maxMentions) + MessageStateSize.ReactionSummaryBytes(maxReactions);
        Assert.True(Encoded(Largest(string.Empty, maxMentions, maxReactions)) <= fixedBytes);

        int units = MessageStateSize.MaxTextUnits(maxFrameBytes, maxMentions, maxReactions);
        Assert.True(units > 0);
        Assert.True(Encoded(Largest(new string('\u0001', units), maxMentions, maxReactions)) <= maxFrameBytes);
    }

    private static int Encoded(ChatMessageRecord record)
    {
        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(ChatFrames.MessageChanged(record, DeliveryPath.Rebroadcast));
        return payload.Span.Length;
    }

    /// <summary>Every field at its longest: the largest numbers and times, every flag set, the lists full, the worst escaping.</summary>
    private static ChatMessageRecord Largest(string body, int maxMentions, int maxReactions)
    {
        string emoji = new('\u0001', EmojiSet.MaxLength);
        int idsLeft = ChatOptions.MaxReactionUsersPerSummary;
        var reactions = new List<ReactionGroupRecord>(maxReactions);
        for (int i = 0; i < maxReactions; i++)
        {
            int take = Math.Min(ChatOptions.MaxReactionUsersPerEmoji, idsLeft);
            idsLeft -= take;
            reactions.Add(new ReactionGroupRecord(emoji, int.MaxValue, [.. Enumerable.Repeat(Guid.AllBitsSet, take)]));
        }

        return new ChatMessageRecord(
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            long.MaxValue,
            long.MaxValue,
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            body.Length == 0 ? null : body,
            null,
            Latest,
            Latest,
            ParentId: Guid.AllBitsSet,
            Kind: Yanki.Core.Domain.MessageKind.System,
            EditedAt: Latest,
            Mentions: new MessageMentions([.. Enumerable.Repeat(Guid.AllBitsSet, maxMentions)], Everyone: true),
            Reactions: reactions,
            Thread: new ThreadSummaryRecord(int.MaxValue, long.MaxValue, Latest),
            DeletedByModerator: true);
    }

    private static JsonDocument WireMessage(ServerFrame frame)
    {
        using JsonDocument document = JsonDocument.Parse(FrameCodec.ToJson(frame));
        JsonElement body = document.RootElement.TryGetProperty("messageAppended", out JsonElement appended)
            ? appended
            : document.RootElement.GetProperty("messageChanged");
        return JsonDocument.Parse(body.GetProperty("message").GetRawText());
    }
}
