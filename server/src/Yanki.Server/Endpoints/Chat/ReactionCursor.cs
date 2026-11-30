using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Yanki.Core.Data;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// M3 (T3): the opaque <c>cursor</c> of the reaction detail (docs/protocol.md "HTTP API (M3)", Sayfalama: valid only for
/// the same endpoint and the same query; an invalid one is <c>400 bad_request</c>). Unpadded base64url of 29 bytes:
/// a version byte, the last listed reaction's <c>created_at</c> ticks (big-endian), its user id, and a 4-byte tag that
/// binds the cursor to the query (the message id as the path carries it, case-folded, and the emoji). The cursor carries
/// no right: the next page re-checks membership and visibility in its own statement, so a forged cursor can only move
/// the position inside a list the caller may read anyway.
/// </summary>
internal static class ReactionCursor
{
    private const byte Version = 1;
    private const int ByteLength = 1 + 8 + 16 + 4;

    /// <summary>Longest text a valid cursor has (base64url of <see cref="ByteLength"/> bytes, unpadded).</summary>
    private const int MaxTextLength = ((ByteLength * 4) + 2) / 3;

    /// <summary>The cursor of <paramref name="position"/> for this query.</summary>
    public static string Encode(ReactionUsersCursor position, string messageIdText, string emoji)
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        bytes[0] = Version;
        BinaryPrimitives.WriteInt64BigEndian(bytes[1..], DateTime.SpecifyKind(position.CreatedAt, DateTimeKind.Utc).Ticks);
        position.UserId.TryWriteBytes(bytes.Slice(9, 16), bigEndian: true, out _);
        Tag(messageIdText, emoji, bytes[25..]);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>Whether <paramref name="text"/> is a cursor this endpoint wrote for this query.</summary>
    public static bool TryDecode(string text, string messageIdText, string emoji, out ReactionUsersCursor? position)
    {
        position = null;
        if (text.Length is 0 or > MaxTextLength)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[ByteLength + 3];
        if (!Base64Url.TryDecodeFromChars(text, bytes, out int written) || written != ByteLength || bytes[0] != Version)
        {
            return false;
        }

        long ticks = BinaryPrimitives.ReadInt64BigEndian(bytes[1..]);
        var userId = new Guid(bytes.Slice(9, 16), bigEndian: true);
        Span<byte> tag = stackalloc byte[4];
        Tag(messageIdText, emoji, tag);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks || userId == Guid.Empty || !tag.SequenceEqual(bytes.Slice(25, 4)))
        {
            return false;
        }

        position = new ReactionUsersCursor(new DateTime(ticks, DateTimeKind.Utc), userId);
        return true;
    }

    private static void Tag(string messageIdText, string emoji, Span<byte> destination)
    {
        string query = string.Concat(messageIdText.ToLowerInvariant(), "\n", emoji);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(query), hash);
        hash[..destination.Length].CopyTo(destination);
    }
}
