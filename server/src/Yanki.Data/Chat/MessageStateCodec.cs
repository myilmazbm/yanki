using System.Text;
using System.Text.Json;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Data.Modeling;

namespace Yanki.Data.Chat;

/// <summary>
/// The stored forms of the M3 message state (docs/data-model.md "Mention listesi", "Reaksiyon özeti"): the mention list
/// as one flag byte and 16-byte user ids, and the reaction summary as an unescaped JSON array. The summary is written only
/// by the reaction batch's T-SQL (never from C#); this class reads it.
/// </summary>
internal static class MessageStateCodec
{
    /// <summary>Largest stored mention list: the flag byte and 20 ids (<c>varbinary(321)</c>).</summary>
    public const int MaxMentionBytes = 1 + (16 * 20);

    private const byte EveryoneFlag = 0x01;

    /// <summary>
    /// The stored bytes of <paramref name="mentions"/>, or null when it mentions nobody (the column is NULL then, never
    /// an empty value). Ids keep the sender's order, in SQL Server's <c>uniqueidentifier</c> byte layout.
    /// </summary>
    public static byte[]? EncodeMentions(MessageMentions? mentions)
    {
        if (mentions is null || mentions.IsEmpty)
        {
            return null;
        }

        if (mentions.UserIds.Count > 20)
        {
            throw new ArgumentException("A mention list holds at most 20 user ids.", nameof(mentions));
        }

        byte[] bytes = new byte[1 + (16 * mentions.UserIds.Count)];
        bytes[0] = mentions.Everyone ? EveryoneFlag : (byte)0;
        for (int i = 0; i < mentions.UserIds.Count; i++)
        {
            if (!mentions.UserIds[i].TryWriteBytes(bytes.AsSpan(1 + (16 * i), 16)))
            {
                throw new InvalidOperationException("A user id did not fit 16 bytes.");
            }
        }

        return bytes;
    }

    /// <summary>The mention list of stored bytes; null for NULL.</summary>
    public static MessageMentions? DecodeMentions(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        int count = (bytes.Length - 1) / 16;
        var ids = new Guid[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = new Guid(bytes.AsSpan(1 + (16 * i), 16));
        }

        return new MessageMentions(ids, (bytes[0] & EveryoneFlag) != 0);
    }

    /// <summary>
    /// The reaction summary of its stored text (<c>[["👍",3,"id","id"],["🎉",1]]</c>); null for NULL. Entries keep the
    /// stored order, ids their order within the entry.
    /// </summary>
    public static IReadOnlyList<ReactionGroupRecord>? DecodeSummary(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text));
        var groups = new List<ReactionGroupRecord>();
        Expect(ref reader, JsonTokenType.StartArray);
        while (Next(ref reader) != JsonTokenType.EndArray)
        {
            Require(reader, JsonTokenType.StartArray);
            Expect(ref reader, JsonTokenType.String);
            string emoji = reader.GetString()!;
            Expect(ref reader, JsonTokenType.Number);
            int count = reader.GetInt32();
            var ids = new List<Guid>();
            while (Next(ref reader) != JsonTokenType.EndArray)
            {
                Require(reader, JsonTokenType.String);
                ids.Add(reader.GetGuid());
            }

            groups.Add(new ReactionGroupRecord(emoji, count, ids));
        }

        return groups.Count == 0 ? null : groups;
    }

    /// <summary>
    /// M4 (T10): a file message's attachments from the JSON <see cref="ChatSql.AttachmentsColumn"/> builds (one object per
    /// attachment, in position order: <c>i</c> the id's stored bytes in base64, <c>n</c> name, <c>t</c> media type,
    /// <c>s</c> size, <c>w</c>/<c>h</c> dimensions and <c>p</c> placeholder when set, <c>x</c> scan status, <c>v</c> preview
    /// flag); null for NULL or an empty list.
    /// </summary>
    public static IReadOnlyList<AttachmentRecord>? DecodeAttachments(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
        var attachments = new List<AttachmentRecord>(1);
        Expect(ref reader, JsonTokenType.StartArray);
        while (Next(ref reader) != JsonTokenType.EndArray)
        {
            Require(reader, JsonTokenType.StartObject);
            Guid id = Guid.Empty;
            string name = string.Empty;
            string mediaType = string.Empty;
            long size = 0;
            int? width = null;
            int? height = null;
            string? placeholder = null;
            ScanStatus state = ScanStatus.Pending;
            bool hasPreview = false;
            while (Next(ref reader) != JsonTokenType.EndObject)
            {
                Require(reader, JsonTokenType.PropertyName);
                string property = reader.GetString()!;
                Next(ref reader);
                switch (property)
                {
                    case "i":
                        id = MessageIdStorage.FromBytes(reader.GetBytesFromBase64());
                        break;
                    case "n":
                        name = reader.GetString()!;
                        break;
                    case "t":
                        mediaType = reader.GetString()!;
                        break;
                    case "s":
                        size = reader.GetInt64();
                        break;
                    case "w":
                        width = reader.GetInt32();
                        break;
                    case "h":
                        height = reader.GetInt32();
                        break;
                    case "p":
                        placeholder = reader.GetString();
                        break;
                    case "x":
                        state = (ScanStatus)reader.GetByte();
                        break;
                    case "v":
                        hasPreview = reader.GetBoolean();
                        break;
                    default:
                        throw new InvalidOperationException("A stored attachment list has an unknown property.");
                }
            }

            attachments.Add(new AttachmentRecord(id, name, mediaType, size, width, height, placeholder, state, hasPreview));
        }

        return attachments.Count == 0 ? null : attachments;
    }

    /// <summary>
    /// M4: the attachment ids of a send as one <c>varbinary</c> of 16-byte message-id-representation ids in request order
    /// (the batch splits it with positions 0 to 9, as it splits a mention list).
    /// </summary>
    public static byte[] EncodeAttachmentIds(IReadOnlyList<Guid> ids)
    {
        byte[] bytes = new byte[16 * ids.Count];
        for (int i = 0; i < ids.Count; i++)
        {
            if (!ids[i].TryWriteBytes(bytes.AsSpan(16 * i, 16), bigEndian: true, out _))
            {
                throw new InvalidOperationException("An attachment id did not fit 16 bytes.");
            }
        }

        return bytes;
    }

    /// <summary>Whether a summary has an entry that does not list every user of its emoji.</summary>
    public static bool IsIncomplete(IReadOnlyList<ReactionGroupRecord>? summary)
    {
        if (summary is null)
        {
            return false;
        }

        foreach (ReactionGroupRecord group in summary)
        {
            if (!group.IsComplete)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The emoji set aggregated by T-SQL (<c>STRING_AGG(emoji, NCHAR(10))</c>); empty for NULL.</summary>
    public static IReadOnlyList<string> SplitEmojis(string? aggregated) =>
        string.IsNullOrEmpty(aggregated) ? [] : aggregated.Split('\n');

    private static JsonTokenType Next(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new InvalidOperationException("A stored message state value ended early.");
        }

        return reader.TokenType;
    }

    private static void Expect(ref Utf8JsonReader reader, JsonTokenType type)
    {
        Next(ref reader);
        Require(reader, type);
    }

    private static void Require(Utf8JsonReader reader, JsonTokenType type)
    {
        if (reader.TokenType != type)
        {
            throw new InvalidOperationException($"A stored message state value has {reader.TokenType} where {type} belongs.");
        }
    }
}
