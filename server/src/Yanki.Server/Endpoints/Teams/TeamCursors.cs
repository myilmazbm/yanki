using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Yanki.Core.Data;

namespace Yanki.Server.Endpoints.Teams;

/// <summary>
/// The opaque <c>cursor</c>s of the team member list and the channel list (docs/protocol.md "HTTP API (M3)", Sayfalama:
/// valid only for the same endpoint and query; an invalid one is <c>400 bad_request</c>). Unpadded base64url of a version
/// byte, a 4-byte tag that binds the cursor to its endpoint and team (the team id as the path carries it, case-folded),
/// and the position: the last listed member's id; or the last listed channel's General flag, id and folded title (UTF-8,
/// the rest of the bytes). A cursor carries no right: the next page checks membership again, so a forged one only moves
/// the position inside a list the caller may read anyway.
/// </summary>
internal static class TeamCursors
{
    private const byte MemberVersion = 1;
    private const byte ChannelVersion = 2;
    private const int MemberBytes = 1 + 4 + 16;
    private const int ChannelHeaderBytes = 1 + 4 + 1 + 16;

    /// <summary>A folded title is at most a few thousand bytes (1,000 code points); anything longer is not ours.</summary>
    private const int MaxChannelTextLength = 8_192;

    /// <summary>The cursor after <paramref name="lastUserId"/> in <paramref name="teamIdText"/>'s member list.</summary>
    public static string EncodeMember(Guid lastUserId, string teamIdText)
    {
        Span<byte> bytes = stackalloc byte[MemberBytes];
        bytes[0] = MemberVersion;
        Tag("members", teamIdText, bytes.Slice(1, 4));
        lastUserId.TryWriteBytes(bytes.Slice(5, 16), bigEndian: true, out _);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>Whether <paramref name="text"/> is a member cursor of this team's list.</summary>
    public static bool TryDecodeMember(string text, string teamIdText, out Guid lastUserId)
    {
        lastUserId = Guid.Empty;
        Span<byte> bytes = stackalloc byte[MemberBytes + 3];
        if (text.Length is 0 or > 64
            || !Base64Url.TryDecodeFromChars(text, bytes, out int written)
            || written != MemberBytes
            || bytes[0] != MemberVersion
            || !TagMatches("members", teamIdText, bytes.Slice(1, 4)))
        {
            return false;
        }

        lastUserId = new Guid(bytes.Slice(5, 16), bigEndian: true);
        return lastUserId != Guid.Empty;
    }

    /// <summary>The cursor after <paramref name="position"/> in <paramref name="teamIdText"/>'s channel list.</summary>
    public static string EncodeChannel(ChannelListCursor position, string teamIdText)
    {
        ArgumentNullException.ThrowIfNull(position);
        byte[] title = Encoding.UTF8.GetBytes(position.FoldedTitle);
        byte[] bytes = new byte[ChannelHeaderBytes + title.Length];
        bytes[0] = ChannelVersion;
        Tag("channels", teamIdText, bytes.AsSpan(1, 4));
        bytes[5] = position.General ? (byte)1 : (byte)0;
        position.Id.TryWriteBytes(bytes.AsSpan(6, 16), bigEndian: true, out _);
        title.CopyTo(bytes, ChannelHeaderBytes);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>Whether <paramref name="text"/> is a channel cursor of this team's list.</summary>
    public static bool TryDecodeChannel(string text, string teamIdText, out ChannelListCursor? position)
    {
        position = null;
        if (text.Length is 0 or > MaxChannelTextLength)
        {
            return false;
        }

        byte[] bytes = new byte[Base64Url.GetMaxDecodedLength(text.Length)];
        if (!Base64Url.TryDecodeFromChars(text, bytes, out int written)
            || written < ChannelHeaderBytes
            || bytes[0] != ChannelVersion
            || bytes[5] > 1
            || !TagMatches("channels", teamIdText, bytes.AsSpan(1, 4)))
        {
            return false;
        }

        var id = new Guid(bytes.AsSpan(6, 16), bigEndian: true);
        string folded;
        try
        {
            folded = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes, ChannelHeaderBytes, written - ChannelHeaderBytes);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (id == Guid.Empty)
        {
            return false;
        }

        position = new ChannelListCursor(bytes[5] == 1, folded, id);
        return true;
    }

    private static bool TagMatches(string list, string teamIdText, ReadOnlySpan<byte> tag)
    {
        Span<byte> expected = stackalloc byte[4];
        Tag(list, teamIdText, expected);
        return expected.SequenceEqual(tag);
    }

    private static void Tag(string list, string teamIdText, Span<byte> destination)
    {
        string query = string.Concat(list, "\n", teamIdText.ToLowerInvariant());
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(query), hash);
        hash[..destination.Length].CopyTo(destination);
    }
}
