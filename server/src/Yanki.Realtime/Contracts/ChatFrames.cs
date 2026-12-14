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
/// <para>M3 (docs/protocol.md "Mesaj nesnesinin M3 alanları"): <c>parentId</c>, <c>kind</c>, <c>editedAt</c>,
/// <c>mentions</c>, <c>reactions</c>, <c>deletedByModerator</c>, (M4) <c>attachments</c> and (M5) <c>call</c> are written only when the record carries a
/// non-default value, so an M2 record keeps its M2 bytes. <c>thread</c> is the exception the protocol makes: a record
/// that carries a summary writes it even when it is empty (<c>thread: {}</c>, P8), because "no replies" and "not
/// carried" differ; a record without one (<see cref="ChatMessageRecord.Thread"/> null) writes nothing. The mapping
/// adds no allocation for an absent field. The largest state it can produce stays within
/// <see cref="MessageStateSize"/>'s formula (pinned by the unit tests with the largest record).</para>
/// <para>M3 hints (<c>OwnReactionsUpdated</c>, <c>ConversationUpdated</c>, <c>TeamUpdated</c>) are built here too, so
/// that a hint, like an event, is encoded once and shared by every recipient.</para>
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

        if (message.ParentId is { } parentId)
        {
            wire.ParentId = parentId.ToString("D");
        }

        if (message.Kind != Core.Domain.MessageKind.Text)
        {
            wire.Kind = (MessageKind)(int)message.Kind;
            if (message.Kind == Core.Domain.MessageKind.Call)
            {
                // M5 (T10): a call message's metadata column holds its card's stored form, which never goes on the wire;
                // the card goes as `call` (absent once deleted).
                wire.Metadata = string.Empty;
                if (message.Call is { } card)
                {
                    wire.Call = CallCard(card);
                }
            }
        }

        if (message.EditedAt is { } editedAt)
        {
            wire.EditedAt = ToTimestamp(editedAt);
        }

        if (message.Mentions is { IsEmpty: false } mentions)
        {
            wire.Mentions = Mentions(mentions);
        }

        if (message.Reactions is { Count: > 0 } reactions)
        {
            for (int i = 0; i < reactions.Count; i++)
            {
                wire.Reactions.Add(Reaction(reactions[i]));
            }
        }

        if (message.Thread is { } thread)
        {
            wire.Thread = Thread(thread);
        }

        if (message.DeletedByModerator)
        {
            wire.DeletedByModerator = true;
        }

        // M4 (T10): a deleted message carries no attachment.
        if (!message.IsDeleted && message.Attachments is { Count: > 0 } attachments)
        {
            for (int i = 0; i < attachments.Count; i++)
            {
                wire.Attachments.Add(Attachment(attachments[i]));
            }
        }

        return wire;
    }

    /// <summary>
    /// M4 (T10): the wire form of one attachment; the dimensions, the placeholder, the state while scanning and a false
    /// preview flag are absent. The text fields' bounds (<c>FileContract</c>) keep it inside
    /// <see cref="MessageStateSize.AttachmentBytes"/>.
    /// </summary>
    public static Attachment Attachment(AttachmentRecord attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        var wire = new Attachment
        {
            Id = attachment.Id.ToString("D"),
            Name = attachment.Name,
            MediaType = attachment.MediaType,
            Size = attachment.Size,
            Width = (uint)Math.Max(0, attachment.Width ?? 0),
            Height = (uint)Math.Max(0, attachment.Height ?? 0),
            Placeholder = attachment.Placeholder ?? string.Empty,
            State = (AttachmentState)(int)attachment.State,
            HasPreview = attachment.HasPreview,
        };
        return wire;
    }

    /// <summary>
    /// M5 (T10): the wire form of a call card. Kind and outcome are mapped by name (the wire numbers are not the stored
    /// ones); a duration of 0 stays absent. The card's bounds keep it inside <see cref="MessageStateSize.CallCardBytes"/>.
    /// </summary>
    public static CallCard CallCard(Core.Calls.CallCardRecord card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return new CallCard
        {
            CallId = card.CallId.ToString("D"),
            Kind = card.Kind switch
            {
                Core.Domain.CallKind.Direct => CallKind.Direct,
                Core.Domain.CallKind.Group => CallKind.Group,
                Core.Domain.CallKind.Meeting => CallKind.Meeting,
                _ => CallKind.Unspecified,
            },
            Outcome = card.Outcome switch
            {
                Core.Domain.CallOutcome.Completed => CallOutcome.Completed,
                Core.Domain.CallOutcome.Missed => CallOutcome.Missed,
                Core.Domain.CallOutcome.Declined => CallOutcome.Declined,
                Core.Domain.CallOutcome.Cancelled => CallOutcome.Cancelled,
                Core.Domain.CallOutcome.Failed => CallOutcome.Failed,
                _ => CallOutcome.Unspecified,
            },
            StartedAt = ToTimestamp(card.StartedAt),
            DurationSeconds = (uint)Math.Max(0, card.DurationSeconds),
        };
    }

    /// <summary>The wire form of a mention list (<c>everyone</c> absent when false).</summary>
    public static Mentions Mentions(MessageMentions mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);
        var wire = new Mentions { Everyone = mentions.Everyone };
        IReadOnlyList<Guid> userIds = mentions.UserIds;
        for (int i = 0; i < userIds.Count; i++)
        {
            wire.UserIds.Add(userIds[i].ToString("D"));
        }

        return wire;
    }

    /// <summary>The wire form of one reaction summary entry.</summary>
    public static ReactionGroup Reaction(ReactionGroupRecord reaction)
    {
        ArgumentNullException.ThrowIfNull(reaction);
        var wire = new ReactionGroup { Emoji = reaction.Emoji, Count = (uint)Math.Max(0, reaction.Count) };
        IReadOnlyList<Guid> userIds = reaction.UserIds;
        for (int i = 0; i < userIds.Count; i++)
        {
            wire.UserIds.Add(userIds[i].ToString("D"));
        }

        return wire;
    }

    /// <summary>The wire form of a thread summary; the empty summary is <c>{}</c> (P8).</summary>
    public static ThreadSummary Thread(ThreadSummaryRecord thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var wire = new ThreadSummary { ReplyCount = (uint)Math.Max(0, thread.ReplyCount), LastReplySeq = thread.LastReplySeq };
        if (thread.LastReplyAt is { } lastReplyAt)
        {
            wire.LastReplyAt = ToTimestamp(lastReplyAt);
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

    /// <summary>
    /// M3 hint <c>OwnReactionsUpdated</c> (docs/protocol.md "Reaksiyon" step 9): the user's complete emoji set on the
    /// message as of <paramref name="rev"/>; an empty set is an empty list.
    /// </summary>
    public static ServerFrame OwnReactionsUpdated(Guid conversationId, Guid messageId, long rev, IReadOnlyList<string> emojis)
    {
        ArgumentNullException.ThrowIfNull(emojis);
        var body = new OwnReactionsUpdated
        {
            ConversationId = conversationId.ToString("D"),
            MessageId = messageId.ToString("D"),
            Rev = rev,
        };
        for (int i = 0; i < emojis.Count; i++)
        {
            body.Emojis.Add(emojis[i]);
        }

        return new ServerFrame { Id = NewFrameId(), OwnReactionsUpdated = body };
    }

    /// <summary>M3 hint <c>ConversationUpdated</c> (docs/protocol.md "İpuçları (M3)").</summary>
    public static ServerFrame ConversationUpdated(Guid conversationId) =>
        new()
        {
            Id = NewFrameId(),
            ConversationUpdated = new ConversationUpdated { ConversationId = conversationId.ToString("D") },
        };

    /// <summary>M3 hint <c>TeamUpdated</c> (docs/protocol.md "İpuçları (M3)"); ephemeral on every queue it enters.</summary>
    public static ServerFrame TeamUpdated(Guid teamId) =>
        new()
        {
            Id = NewFrameId(),
            TeamUpdated = new TeamUpdated { TeamId = teamId.ToString("D") },
        };

    /// <summary>
    /// The <c>ServerFrames.TypeTag</c> of an encoded M3 hint, read from its first bytes without decoding it (a mesh
    /// receiver routes <c>USER_HINT</c> and <c>CONVERSATION_HINT</c> on the header, and one hint kind carries several
    /// frame types): <c>ownReactionsUpdated</c>, <c>conversationUpdated</c>, <c>teamUpdated</c>, (M5) <c>callHint</c>, or <c>none</c>. The
    /// body key follows the frame id (field 1 is written first), so it lies within the first bytes.
    /// </summary>
    public static string HintTypeTag(ReadOnlySpan<byte> utf8)
    {
        ReadOnlySpan<byte> head = utf8.Length > HintPeekBytes ? utf8[..HintPeekBytes] : utf8;
        if (head.IndexOf("\"ownReactionsUpdated\""u8) >= 0)
        {
            return "ownReactionsUpdated";
        }

        if (head.IndexOf("\"conversationUpdated\""u8) >= 0)
        {
            return "conversationUpdated";
        }

        if (head.IndexOf("\"teamUpdated\""u8) >= 0)
        {
            return "teamUpdated";
        }

        // M5 (m5-calls): the call hint travels as USER_HINT and CONVERSATION_HINT too.
        return head.IndexOf("\"callHint\""u8) >= 0 ? CallFrames.HintTypeTag : "none";
    }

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
    /// <see cref="ReadAdvancedEvent"/> → <c>ReadUpdated</c>; M3: <see cref="OwnReactionsUpdatedEvent"/> →
    /// <c>OwnReactionsUpdated</c>, <see cref="ConversationUpdatedEvent"/> → <c>ConversationUpdated</c>,
    /// <see cref="TeamUpdatedEvent"/> → <c>TeamUpdated</c>.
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
            OwnReactionsUpdatedEvent e => OwnReactionsUpdated(e.ConversationId, e.MessageId, e.Rev, e.Emojis),
            ConversationUpdatedEvent e => ConversationUpdated(e.ConversationId),
            TeamUpdatedEvent e => TeamUpdated(e.TeamId),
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

    // The body key of a hint follows {"id":"<36 characters>", with or without the formatter's spaces.
    private const int HintPeekBytes = 96;

    // The process's one monotonic UUIDv7 source (docs/protocol.md "Mesh (M2)"): the frame id is the event id peers
    // take their catch-up watermark from, so it must never go back.
    private static string NewFrameId() => UuidV7.Shared.Next().ToString("D");
}
