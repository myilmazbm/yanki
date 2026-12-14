using System.Text.Json;
using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>The kind of a push (docs/protocol.md "Cihazlar ve web push (T15)", "Yük").</summary>
public enum PushPayloadKind
{
    /// <summary><c>message</c>: a new message.</summary>
    Message = 0,

    /// <summary><c>missed_call</c>: the person's own participant row ended missed.</summary>
    MissedCall = 1,

    /// <summary><c>incoming_call</c>: a call rings the person.</summary>
    IncomingCall = 2,
}

/// <summary>
/// M5 (T15 a): what a push says, before it is encrypted: the kind and ids only. No name, no text, no title is
/// expressible: the payload's whole wire form is <c>{"kind", "conversationId", "messageId"?, "callId"?}</c>.
/// </summary>
/// <param name="Kind">The kind.</param>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MessageId">The new message (<see cref="PushPayloadKind.Message"/> only).</param>
/// <param name="CallId">The call (the two call kinds only).</param>
public sealed record WebPushPayload(PushPayloadKind Kind, Guid ConversationId, Guid? MessageId, Guid? CallId)
{
    /// <summary>A new message's payload.</summary>
    public static WebPushPayload ForMessage(Guid conversationId, Guid messageId) => new(PushPayloadKind.Message, conversationId, messageId, null);

    /// <summary>A missed call's payload (no message id: the card may not exist yet).</summary>
    public static WebPushPayload ForMissedCall(Guid conversationId, Guid callId) => new(PushPayloadKind.MissedCall, conversationId, null, callId);

    /// <summary>A ringing call's payload.</summary>
    public static WebPushPayload ForIncomingCall(Guid conversationId, Guid callId) => new(PushPayloadKind.IncomingCall, conversationId, null, callId);

    /// <summary>The wire name of <paramref name="kind"/> (<see cref="PushContract"/>).</summary>
    public static string KindName(PushPayloadKind kind) => kind switch
    {
        PushPayloadKind.Message => PushContract.KindMessage,
        PushPayloadKind.MissedCall => PushContract.KindMissedCall,
        PushPayloadKind.IncomingCall => PushContract.KindIncomingCall,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// What the topic (RFC 8030 §5.4) is derived from: the conversation's id for a message and a missed call, the call's
    /// id for a ringing call. Never sent as such: <see cref="PushTopic"/> makes the header, per subscription (P24).
    /// </summary>
    public Guid TopicId => Kind == PushPayloadKind.IncomingCall ? CallId!.Value : ConversationId;

    /// <summary>The UTF-8 JSON that is encrypted.</summary>
    public byte[] ToUtf8Json()
    {
        using var buffer = new MemoryStream(128);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("kind", KindName(Kind));
            writer.WriteString("conversationId", ConversationId.ToString("D"));
            if (MessageId is { } message)
            {
                writer.WriteString("messageId", message.ToString("D"));
            }

            if (CallId is { } call)
            {
                writer.WriteString("callId", call.ToString("D"));
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>The kind only.</summary>
    public override string ToString() => $"WebPushPayload {{ Kind = {Kind} }}";
}
