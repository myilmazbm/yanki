using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>The server frame kinds the generator acts on; everything else is <see cref="Other"/>.</summary>
internal enum FrameKind
{
    Other,
    Welcome,
    Pong,
    Ack,
    Error,
    ResyncRequired,
    Reconnect,
    MessageAppended,
    MessageChanged,
    ReplayComplete,

    /// <summary>M5: <c>ServerFrame.callHint</c> (docs/protocol.md "Arama ipucu (T1)").</summary>
    CallHint,
}

/// <summary>Delivery paths in ledger order (<c>docs/load-tools.md</c>, "Teslim yolu").</summary>
internal static class DeliveryPaths
{
    public const int Live = 0;
    public const int LiveDuringReplay = 1;
    public const int GapFill = 2;
    public const int CatchUp = 3;
    public const int Replay = 4;
    public const int Rebroadcast = 5;
    public const int Http = 6;

    /// <summary>A path value the tool does not know: never live, and a failed check.</summary>
    public const int Unknown = 7;
    public const int Count = 8;

    public static readonly string[] Names = ["live", "liveDuringReplay", "gapFill", "catchUp", "replay", "rebroadcast", "http", "unknown"];

    /// <summary>The ledger path of a wire <c>DeliveryPath</c> name (absent on the live path).</summary>
    public static int FromWire(string? name) => name switch
    {
        null or "" or "DELIVERY_PATH_UNSPECIFIED" => Live,
        "DELIVERY_PATH_GAP_FILL" => GapFill,
        "DELIVERY_PATH_CATCH_UP" => CatchUp,
        "DELIVERY_PATH_REPLAY" => Replay,
        "DELIVERY_PATH_REBROADCAST" => Rebroadcast,
        _ => Unknown,
    };
}

/// <summary>A decoded server frame: only the fields the generator reads.</summary>
internal sealed class ServerFrameView
{
    public FrameKind Kind { get; set; }

    public string? Rid { get; set; }

    public Guid UserId { get; set; }

    public int HeartbeatMs { get; set; }

    public Guid AckId { get; set; }

    public long AckSeq { get; set; }

    /// <summary>The rev an Ack names (delete, edit, reaction); 0 when absent.</summary>
    public long AckRev { get; set; }

    /// <summary>The rev of a MessageChanged frame's message; 0 when absent.</summary>
    public long Rev { get; set; }

    public string? ErrorCode { get; set; }

    public int RetryAfterMs { get; set; }

    public bool ResyncFull { get; set; }

    public List<Guid> ConversationIds { get; } = [];

    public int ReconnectDelayMs { get; set; }

    public string? ReconnectReason { get; set; }

    public string? Path { get; set; }

    public Guid MessageId { get; set; }

    public Guid ConversationId { get; set; }

    public long Seq { get; set; }

    public string? Metadata { get; set; }

    public List<(Guid Conversation, long? ThroughSeq)> Cursors { get; } = [];

    /// <summary>M5: the appended message is a call card (<c>MESSAGE_KIND_CALL</c>).</summary>
    public bool CallCard { get; set; }

    /// <summary>M5 (<see cref="FrameKind.CallHint"/>): the call (<see cref="Guid.Empty"/> when absent).</summary>
    public Guid CallId { get; set; }

    /// <summary>M5: the call's state, as its wire number (0 when absent).</summary>
    public int CallState { get; set; }

    /// <summary>M5: the recipient's own state in the call, as its wire number (0 when absent: a conversation hint).</summary>
    public int CallOwnState { get; set; }

    /// <summary>M5: the call's outcome, as its wire number (0 while it lives).</summary>
    public int CallOutcome { get; set; }

    /// <summary>M5 (the drill): <c>ringRemainingMs</c>, the ring's time left when the frame was built; -1 when absent.</summary>
    public long CallRingRemainingMs { get; set; } = -1;

    /// <summary>M5 (the drill): <c>seatRequestId</c>, the request that holds the recipient's seat; empty when absent.</summary>
    public Guid CallSeatRequestId { get; set; }
}

/// <summary>
/// Proto3 JSON of the frames the generator sends and receives (<c>api/proto/yanki/v1/frames.proto</c>), written and
/// read with <see cref="Utf8JsonWriter"/>/<see cref="Utf8JsonReader"/>: a 1k-member fan-out at 200 msg/s is 200k
/// frames per second to decode, so the general protobuf JSON parser is not used on the hot path. Unknown fields are
/// skipped (forward compatibility); int64 values are read from strings or numbers.
/// </summary>
internal static class FrameCodec
{
    private static readonly JsonWriterOptions WriterOptions = new() { SkipValidation = true };

    public static byte[] Hello(string token, string deviceId, IReadOnlyList<(Guid Conversation, long Seq, long Rev)> resume)
    {
        return Write(json =>
        {
            json.WriteString("rid", Yanki.Core.Ids.UuidV7.Shared.Next().ToString("D"));
            json.WriteStartObject("hello");
            json.WriteNumber("protoVersion", 1);
            json.WriteString("token", token);
            json.WriteString("deviceId", deviceId);
            json.WriteStartObject("client");
            json.WriteString("platform", "loadtest");
            json.WriteString("appVersion", "1.0.0");
            json.WriteString("os", "loadtest");
            json.WriteString("locale", "en-US");
            json.WriteEndObject();
            if (resume.Count > 0)
            {
                json.WriteStartObject("since");
                foreach ((Guid conversation, long seq, _) in resume)
                {
                    json.WriteString(conversation.ToString("D"), seq.ToString(CultureInfo.InvariantCulture));
                }

                json.WriteEndObject();
                json.WriteStartObject("sinceRev");
                foreach ((Guid conversation, _, long rev) in resume)
                {
                    json.WriteString(conversation.ToString("D"), rev.ToString(CultureInfo.InvariantCulture));
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
        });
    }

    public static byte[] SendMessage(Guid rid, Guid conversation, Guid clientMsgId, string body, string metadata) =>
        Write(json =>
        {
            json.WriteString("rid", rid.ToString("D"));
            json.WriteStartObject("sendMessage");
            json.WriteString("conversationId", conversation.ToString("D"));
            json.WriteString("clientMsgId", clientMsgId.ToString("D"));
            json.WriteString("body", body);
            json.WriteString("metadata", metadata);
            json.WriteEndObject();
        });

    /// <summary>M4 <c>SendMessage</c> with <c>attachmentIds</c> (a file message; docs/protocol.md "Gönderim (M4)").</summary>
    public static byte[] SendFileMessage(Guid rid, Guid conversation, Guid clientMsgId, string body, string metadata, IReadOnlyList<Guid> attachments) =>
        Write(json =>
        {
            json.WriteString("rid", rid.ToString("D"));
            json.WriteStartObject("sendMessage");
            json.WriteString("conversationId", conversation.ToString("D"));
            json.WriteString("clientMsgId", clientMsgId.ToString("D"));
            json.WriteString("body", body);
            json.WriteString("metadata", metadata);
            json.WriteStartArray("attachmentIds");
            foreach (Guid attachment in attachments)
            {
                json.WriteStringValue(attachment.ToString("D"));
            }

            json.WriteEndArray();
            json.WriteEndObject();
        });

    /// <summary>M3 <c>EditMessage</c>: the sender replaces its message's body (no mentions).</summary>
    public static byte[] EditMessage(Guid rid, Guid conversation, Guid message, string body) =>
        Write(json =>
        {
            json.WriteString("rid", rid.ToString("D"));
            json.WriteStartObject("editMessage");
            json.WriteString("conversationId", conversation.ToString("D"));
            json.WriteString("messageId", message.ToString("D"));
            json.WriteString("body", body);
            json.WriteEndObject();
        });

    /// <summary><c>DeleteMessage</c>: the sender deletes its message (the search probe).</summary>
    public static byte[] DeleteMessage(Guid rid, Guid conversation, Guid message) =>
        Write(json =>
        {
            json.WriteString("rid", rid.ToString("D"));
            json.WriteStartObject("deleteMessage");
            json.WriteString("conversationId", conversation.ToString("D"));
            json.WriteString("messageId", message.ToString("D"));
            json.WriteEndObject();
        });

    /// <summary>M3 <c>AddReaction</c> (<paramref name="add"/>) or <c>RemoveReaction</c>.</summary>
    public static byte[] Reaction(Guid rid, Guid conversation, Guid message, string emoji, bool add) =>
        Write(json =>
        {
            json.WriteString("rid", rid.ToString("D"));
            json.WriteStartObject(add ? "addReaction" : "removeReaction");
            json.WriteString("conversationId", conversation.ToString("D"));
            json.WriteString("messageId", message.ToString("D"));
            json.WriteString("emoji", emoji);
            json.WriteEndObject();
        });

    public static byte[] Ping(long ts) =>
        Write(json =>
        {
            json.WriteStartObject("ping");
            json.WriteString("ts", ts.ToString(CultureInfo.InvariantCulture));
            json.WriteEndObject();
        });

    public static byte[] Bye() => Encoding.UTF8.GetBytes("{\"bye\":{}}");

    /// <summary>The metadata object every generated message carries (<c>docs/load-tools.md</c>, "Amaçlanan an").</summary>
    public static string Metadata(string runId, long intendedTicks, long sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"{{\"wsload\":{{\"run\":\"{runId}\",\"t\":\"{intendedTicks}\",\"n\":{sequence}}}}}");

    /// <summary>
    /// The metadata of an M4 file message: the same object with <c>k</c> naming its stream (<c>"f"</c> a file message of
    /// the steady stream, <c>"u"</c> the message that binds an upload of the upload phase), so a recipient counts its
    /// delivery apart from the base streams.
    /// </summary>
    public static string FileMetadata(string runId, long intendedTicks, long sequence, bool upload) =>
        string.Create(CultureInfo.InvariantCulture, $"{{\"wsload\":{{\"run\":\"{runId}\",\"t\":\"{intendedTicks}\",\"n\":{sequence},\"k\":\"{(upload ? "u" : "f")}\"}}}}");

    /// <summary>Reads <c>run</c> and <c>t</c> from a message's metadata; false when it is not a generator message.</summary>
    public static bool TryReadMetadata(string? metadata, out string? run, out long intendedTicks) =>
        TryReadMetadata(metadata, out run, out intendedTicks, out _);

    /// <summary>As above, with the file kind: 0 a base message, 1 a file message, 2 an upload's message.</summary>
    public static bool TryReadMetadata(string? metadata, out string? run, out long intendedTicks, out int fileKind)
    {
        run = null;
        intendedTicks = 0;
        fileKind = 0;
        if (string.IsNullOrEmpty(metadata) || !metadata.Contains("\"wsload\"", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(metadata));
            int depth = 0;
            bool inside = false;
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        depth++;
                        break;
                    case JsonTokenType.EndObject:
                        depth--;
                        inside = inside && depth >= 2;
                        break;
                    case JsonTokenType.PropertyName when depth == 1 && reader.ValueTextEquals("wsload"):
                        inside = true;
                        break;
                    case JsonTokenType.PropertyName when inside && depth == 2 && reader.ValueTextEquals("run"):
                        reader.Read();
                        run = reader.GetString();
                        break;
                    case JsonTokenType.PropertyName when inside && depth == 2 && reader.ValueTextEquals("t"):
                        reader.Read();
                        intendedTicks = ReadInt64(ref reader);
                        break;
                    case JsonTokenType.PropertyName when inside && depth == 2 && reader.ValueTextEquals("k"):
                        reader.Read();
                        fileKind = reader.ValueTextEquals("u") ? 2 : reader.ValueTextEquals("f") ? 1 : 0;
                        break;
                    default:
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }

        return run is not null && intendedTicks != 0;
    }

    /// <summary>Decodes one server frame into <paramref name="view"/> (reused by the receive loop).</summary>
    public static void Decode(ReadOnlySpan<byte> utf8, ServerFrameView view)
    {
        view.Kind = FrameKind.Other;
        view.Rid = null;
        view.ErrorCode = null;
        view.Path = null;
        view.Metadata = null;
        view.ResyncFull = false;
        view.ConversationIds.Clear();
        view.Cursors.Clear();
        view.Seq = 0;
        view.AckSeq = 0;
        view.AckRev = 0;
        view.Rev = 0;
        view.RetryAfterMs = 0;
        view.ReconnectDelayMs = 0;
        view.ReconnectReason = null;
        view.CallCard = false;
        view.CallId = Guid.Empty;
        view.CallState = 0;
        view.CallOwnState = 0;
        view.CallOutcome = 0;
        view.CallRingRemainingMs = -1;
        view.CallSeatRequestId = Guid.Empty;

        var reader = new Utf8JsonReader(utf8);
        Expect(ref reader, JsonTokenType.StartObject);
        while (Next(ref reader))
        {
            if (reader.ValueTextEquals("id"))
            {
                reader.Read();
                continue;
            }

            FrameKind kind = KindOf(ref reader);
            reader.Read();
            if (kind == FrameKind.Other || reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            view.Kind = kind;
            ReadBody(ref reader, kind, view);
        }
    }

    private static FrameKind KindOf(ref Utf8JsonReader reader) =>
        reader.ValueTextEquals("messageAppended") ? FrameKind.MessageAppended
        : reader.ValueTextEquals("ack") ? FrameKind.Ack
        : reader.ValueTextEquals("pong") ? FrameKind.Pong
        : reader.ValueTextEquals("messageChanged") ? FrameKind.MessageChanged
        : reader.ValueTextEquals("welcome") ? FrameKind.Welcome
        : reader.ValueTextEquals("error") ? FrameKind.Error
        : reader.ValueTextEquals("resyncRequired") ? FrameKind.ResyncRequired
        : reader.ValueTextEquals("reconnect") ? FrameKind.Reconnect
        : reader.ValueTextEquals("replayComplete") ? FrameKind.ReplayComplete
        : reader.ValueTextEquals("callHint") ? FrameKind.CallHint
        : FrameKind.Other;

    private static void ReadBody(ref Utf8JsonReader reader, FrameKind kind, ServerFrameView view)
    {
        while (Next(ref reader))
        {
            switch (kind)
            {
                case FrameKind.Welcome when reader.ValueTextEquals("userId"):
                    reader.Read();
                    view.UserId = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                    break;
                case FrameKind.Welcome when reader.ValueTextEquals("heartbeatIntervalMs"):
                    reader.Read();
                    view.HeartbeatMs = (int)ReadInt64(ref reader);
                    break;
                case FrameKind.Ack or FrameKind.Error when reader.ValueTextEquals("rid"):
                    reader.Read();
                    view.Rid = reader.GetString();
                    break;
                case FrameKind.Ack when reader.ValueTextEquals("id"):
                    reader.Read();
                    view.AckId = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                    break;
                case FrameKind.Ack when reader.ValueTextEquals("seq"):
                    reader.Read();
                    view.AckSeq = ReadInt64(ref reader);
                    break;
                case FrameKind.Ack when reader.ValueTextEquals("rev"):
                    reader.Read();
                    view.AckRev = ReadInt64(ref reader);
                    break;
                case FrameKind.Error when reader.ValueTextEquals("code"):
                    reader.Read();
                    view.ErrorCode = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : reader.GetInt32().ToString(CultureInfo.InvariantCulture);
                    break;
                case FrameKind.Error when reader.ValueTextEquals("retryAfterMs"):
                    reader.Read();
                    view.RetryAfterMs = (int)ReadInt64(ref reader);
                    break;
                case FrameKind.ResyncRequired when reader.ValueTextEquals("full"):
                    reader.Read();
                    view.ResyncFull = reader.GetBoolean();
                    break;
                case FrameKind.ResyncRequired when reader.ValueTextEquals("conversationIds"):
                    reader.Read();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        view.ConversationIds.Add(Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture));
                    }

                    break;
                case FrameKind.Reconnect when reader.ValueTextEquals("delayMs"):
                    reader.Read();
                    view.ReconnectDelayMs = (int)ReadInt64(ref reader);
                    break;
                case FrameKind.Reconnect when reader.ValueTextEquals("reason"):
                    reader.Read();
                    view.ReconnectReason = reader.GetString();
                    break;
                case FrameKind.MessageAppended or FrameKind.MessageChanged when reader.ValueTextEquals("path"):
                    reader.Read();
                    view.Path = reader.TokenType == JsonTokenType.String ? reader.GetString() : PathName(reader.GetInt32());
                    break;
                case FrameKind.MessageAppended or FrameKind.MessageChanged when reader.ValueTextEquals("message"):
                    reader.Read();
                    ReadMessage(ref reader, view);
                    break;
                case FrameKind.ReplayComplete when reader.ValueTextEquals("cursors"):
                    reader.Read();
                    ReadCursors(ref reader, view);
                    break;
                case FrameKind.CallHint when reader.ValueTextEquals("callId"):
                    reader.Read();
                    view.CallId = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                    break;
                case FrameKind.CallHint when reader.ValueTextEquals("conversationId"):
                    reader.Read();
                    view.ConversationId = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                    break;
                case FrameKind.CallHint when reader.ValueTextEquals("state"):
                    reader.Read();
                    view.CallState = EnumNumber(ref reader, "CALL_STATE_", CallStates);
                    break;
                case FrameKind.CallHint when reader.ValueTextEquals("ownState"):
                    reader.Read();
                    view.CallOwnState = EnumNumber(ref reader, "CALL_PARTICIPANT_STATE_", CallParticipantStates);
                    break;
                case FrameKind.CallHint when reader.ValueTextEquals("outcome"):
                    reader.Read();
                    view.CallOutcome = EnumNumber(ref reader, "CALL_OUTCOME_", CallOutcomes);
                    break;
                case FrameKind.CallHint when reader.ValueTextEquals("ringRemainingMs"):
                    reader.Read();
                    view.CallRingRemainingMs = ReadInt64(ref reader);
                    break;
                case FrameKind.CallHint when reader.ValueTextEquals("seatRequestId"):
                    reader.Read();
                    // Tolerant, as the field was before it was read: a malformed value counts as absent.
                    view.CallSeatRequestId = Guid.TryParse(reader.GetString(), CultureInfo.InvariantCulture, out Guid seat) ? seat : Guid.Empty;
                    break;
                default:
                    reader.Read();
                    reader.Skip();
                    break;
            }
        }
    }

    private static void ReadMessage(ref Utf8JsonReader reader, ServerFrameView view)
    {
        while (Next(ref reader))
        {
            if (reader.ValueTextEquals("id"))
            {
                reader.Read();
                view.MessageId = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
            }
            else if (reader.ValueTextEquals("conversationId"))
            {
                reader.Read();
                view.ConversationId = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
            }
            else if (reader.ValueTextEquals("seq"))
            {
                reader.Read();
                view.Seq = ReadInt64(ref reader);
            }
            else if (reader.ValueTextEquals("metadata"))
            {
                reader.Read();
                view.Metadata = reader.GetString();
            }
            else if (reader.ValueTextEquals("rev"))
            {
                reader.Read();
                view.Rev = ReadInt64(ref reader);
            }
            else if (reader.ValueTextEquals("kind"))
            {
                reader.Read();
                view.CallCard = reader.TokenType == JsonTokenType.String
                    ? reader.ValueTextEquals("MESSAGE_KIND_CALL")
                    : reader.TokenType == JsonTokenType.Number && reader.GetInt32() == 3;
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
    }

    private static void ReadCursors(ref Utf8JsonReader reader, ServerFrameView view)
    {
        while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
        {
            Guid conversation = Guid.Empty;
            long? through = null;
            while (Next(ref reader))
            {
                if (reader.ValueTextEquals("conversationId"))
                {
                    reader.Read();
                    conversation = Guid.Parse(reader.GetString()!, CultureInfo.InvariantCulture);
                }
                else if (reader.ValueTextEquals("throughSeq"))
                {
                    reader.Read();
                    through = ReadInt64(ref reader);
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            view.Cursors.Add((conversation, through));
        }
    }

    /// <summary>The names of <c>CallState</c>, <c>CallParticipantState</c> and <c>CallOutcome</c> after their prefix, by wire number.</summary>
    internal static readonly string[] CallStates = ["UNSPECIFIED", "RINGING", "ACTIVE", "ENDED"];

    internal static readonly string[] CallParticipantStates = ["UNSPECIFIED", "RINGING", "JOINED", "LEFT", "DECLINED", "MISSED", "REMOVED"];

    internal static readonly string[] CallOutcomes = ["UNSPECIFIED", "COMPLETED", "MISSED", "DECLINED", "CANCELLED", "FAILED"];

    /// <summary>A proto3 JSON enum (its name, or its number) as its wire number; -1 for a name the tool does not know.</summary>
    private static int EnumNumber(ref Utf8JsonReader reader, string prefix, string[] names)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.GetInt32();
        }

        string? name = reader.GetString();
        if (name is not null && name.StartsWith(prefix, StringComparison.Ordinal))
        {
            int at = Array.IndexOf(names, name[prefix.Length..]);
            if (at >= 0)
            {
                return at;
            }
        }

        return -1;
    }

    private static string PathName(int value) => value switch
    {
        1 => "DELIVERY_PATH_GAP_FILL",
        2 => "DELIVERY_PATH_CATCH_UP",
        3 => "DELIVERY_PATH_REPLAY",
        4 => "DELIVERY_PATH_REBROADCAST",
        0 => "DELIVERY_PATH_UNSPECIFIED",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>Moves to the next property name of the current object; false at its end.</summary>
    private static bool Next(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return false;
        }

        return reader.TokenType == JsonTokenType.PropertyName;
    }

    private static void Expect(ref Utf8JsonReader reader, JsonTokenType type)
    {
        if (!reader.Read() || reader.TokenType != type)
        {
            throw new JsonException("Unexpected frame shape.");
        }
    }

    public static long ReadInt64(ref Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.String
            ? long.Parse(reader.GetString()!, NumberStyles.Integer, CultureInfo.InvariantCulture)
            : reader.GetInt64();

    private static byte[] Write(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer, WriterOptions))
        {
            json.WriteStartObject();
            body(json);
            json.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}
