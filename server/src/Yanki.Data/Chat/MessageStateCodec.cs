using System.Text;
using System.Text.Json;
using Yanki.Core.Conversations;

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
            throw new InvalidOperationException("A stored reaction summary ended early.");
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
            throw new InvalidOperationException($"A stored reaction summary has {reader.TokenType} where {type} belongs.");
        }
    }
}
