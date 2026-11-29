using Google.Protobuf.WellKnownTypes;
using Yanki.Core.Conversations;
using Yanki.Core.Ids;
using Yanki.Protocol.V1;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// The one mapping from the chat records and events of <c>Yanki.Core.Conversations</c> to the wire objects
/// of <c>yanki.v1</c> (frozen by m2-contracts-seams). Live delivery (m2-hub-delivery: local fan-out, the
/// sequencer's gap fill, catch-up) and the replay (m2-hub-inbound) both build their frames here, so a
/// message reaches the client as the same object on every path; only <c>path</c> and the frame id differ.
/// The HTTP pages carry the same object (<c>ChatMessageDto</c>, docs/protocol.md "HTTP API (M2)").
/// </summary>
/// <remarks>
/// Rules of the mapping: ids are canonical lower-case UUIDs; times are <c>google.protobuf.Timestamp</c>
/// (a record time of kind <see cref="DateTimeKind.Unspecified"/>, as EF reads <c>datetime2</c>, is taken
/// as UTC); empty fields stay unset so proto3 JSON omits them (<c>rev</c> 0, no body, no metadata, not
/// deleted, <c>DELIVERY_PATH_UNSPECIFIED</c>). Every frame gets a fresh UUIDv7 <c>id</c> from
/// <see cref="UuidV7.Shared"/>, which is also the event id the frame is published under. Pure functions,
/// thread-safe.
/// </remarks>
public static class ChatFrames
{
    /// <summary>The wire form of a message in its current state.</summary>
    public static ChatMessage Message(ChatMessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var wire = new ChatMessage
        {
            Id = message.Id.ToString("D"),
            ConversationId = message.ConversationId.ToString("D"),
            Seq = message.Seq,
            Rev = message.Rev,
            SenderId = message.SenderId.ToString("D"),
            ClientMsgId = message.ClientMsgId.ToString("D"),
            Body = message.Body ?? string.Empty,
            Metadata = message.Metadata ?? string.Empty,
            CreatedAt = ToTimestamp(message.CreatedAt),
        };

        if (message.DeletedAt is { } deletedAt)
        {
            wire.DeletedAt = ToTimestamp(deletedAt);
        }

        return wire;
    }

    /// <summary><c>MessageAppended</c>; <paramref name="path"/> is unset for the live path.</summary>
    public static ServerFrame MessageAppended(ChatMessageRecord message, DeliveryPath path = DeliveryPath.Unspecified) =>
        new()
        {
            Id = NewFrameId(),
            MessageAppended = new MessageAppended { Message = Message(message), Path = path },
        };

    /// <summary><c>MessageChanged</c> with the current state; <paramref name="path"/> is unset for the live path.</summary>
    public static ServerFrame MessageChanged(ChatMessageRecord message, DeliveryPath path = DeliveryPath.Unspecified) =>
        new()
        {
            Id = NewFrameId(),
            MessageChanged = new MessageChanged { Message = Message(message), Path = path },
        };

    /// <summary><c>MembershipChanged</c>; the lists keep the given order.</summary>
    public static ServerFrame MembershipChanged(
        Guid conversationId,
        long membersRev,
        IEnumerable<Guid> addedUserIds,
        IEnumerable<Guid> removedUserIds)
    {
        ArgumentNullException.ThrowIfNull(addedUserIds);
        ArgumentNullException.ThrowIfNull(removedUserIds);

        var body = new MembershipChanged { ConversationId = conversationId.ToString("D"), MembersRev = membersRev };
        body.AddedUserIds.AddRange(addedUserIds.Select(static id => id.ToString("D")));
        body.RemovedUserIds.AddRange(removedUserIds.Select(static id => id.ToString("D")));
        return new ServerFrame { Id = NewFrameId(), MembershipChanged = body };
    }

    /// <summary><c>ReadUpdated</c>.</summary>
    public static ServerFrame ReadUpdated(Guid conversationId, long lastReadSeq) =>
        new()
        {
            Id = NewFrameId(),
            ReadUpdated = new ReadUpdated { ConversationId = conversationId.ToString("D"), LastReadSeq = lastReadSeq },
        };

    /// <summary>The <c>path</c> of a message event's live frame.</summary>
    public static DeliveryPath PathOf(ChatEventOrigin origin) => origin switch
    {
        ChatEventOrigin.Live => DeliveryPath.Unspecified,
        ChatEventOrigin.Rebroadcast => DeliveryPath.Rebroadcast,
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Unknown event origin."),
    };

    /// <summary>
    /// The frame a committed event becomes on the live path (the names in <c>ChatEvents.cs</c>):
    /// <see cref="MessageAppendedEvent"/> → <c>MessageAppended</c> (path from its origin),
    /// <see cref="MessageChangedEvent"/> → <c>MessageChanged</c>, <see cref="MembershipChangedEvent"/> →
    /// <c>MembershipChanged</c>, <see cref="ConversationCreatedEvent"/> →
    /// <c>MembershipChanged{membersRev, addedUserIds: every initial member}</c>,
    /// <see cref="ReadAdvancedEvent"/> → <c>ReadUpdated</c>.
    /// </summary>
    public static ServerFrame FromEvent(ChatEvent chatEvent)
    {
        ArgumentNullException.ThrowIfNull(chatEvent);
        return chatEvent switch
        {
            MessageAppendedEvent e => MessageAppended(e.Message, PathOf(e.Origin)),
            MessageChangedEvent e => MessageChanged(e.Message),
            MembershipChangedEvent e => MembershipChanged(e.ConversationId, e.MembersRev, e.AddedUserIds, e.RemovedUserIds),
            ConversationCreatedEvent e => MembershipChanged(e.ConversationId, e.MembersRev, e.MemberUserIds, []),
            ReadAdvancedEvent e => ReadUpdated(e.ConversationId, e.LastReadSeq),
            _ => throw new ArgumentException($"Unknown chat event type {chatEvent.GetType().Name}.", nameof(chatEvent)),
        };
    }

    /// <summary>A record time as a Timestamp (Unspecified kind is UTC by the records' contract).</summary>
    public static Timestamp ToTimestamp(DateTime utc) => Timestamp.FromDateTime(utc.Kind switch
    {
        DateTimeKind.Utc => utc,
        DateTimeKind.Local => utc.ToUniversalTime(),
        _ => DateTime.SpecifyKind(utc, DateTimeKind.Utc),
    });

    // The process's one monotonic UUIDv7 source (docs/protocol.md "Mesh (M2)"): the frame id is the event id peers
    // take their catch-up watermark from, so it must never go back.
    private static string NewFrameId() => UuidV7.Shared.Next().ToString("D");
}
