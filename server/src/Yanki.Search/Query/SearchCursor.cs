using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Yanki.Core.Search;

namespace Yanki.Search.Query;

/// <summary>
/// The opaque continuation of a result list (P10, docs/protocol.md "İmleç"). It names the last returned place in the
/// order (<see cref="ResultKey"/>) and the mode the list runs in, and carries a fingerprint of the query it belongs to.
/// It carries no authority: the next page is "the results after this place" under the scopes of that request, so a
/// forged cursor can skip results but never reach outside the scopes.
/// </summary>
/// <remarks>
/// Layout, 35 bytes: version (1) · flags (bit 0: typo-tolerant list) · time (int64 big-endian, UTC ticks) · class ·
/// message id halves (2 × int64 big-endian) · fingerprint (8 bytes). Parsing reads only this fixed layout: any other
/// length, version, flag, class or time, or a fingerprint of another query, is <see cref="SearchIndexStatus.InvalidCursor"/>.
/// The fingerprint covers the text and the filters (<c>q</c>, <c>from</c>, <c>after</c>, <c>before</c> and, since M4,
/// <c>has</c>: added only when set, so a cursor of a query without it is the same bytes as before) but not the
/// scopes, which the api node re-reads for every page (a membership change between pages must not break the list),
/// nor the limit. Decided (P20 (z)): the cursor is bound to <c>q</c>, <c>from</c>, <c>after</c> and <c>before</c>, not to
/// <c>in</c> (which only narrows the scopes and is not part of <see cref="SearchIndexQuery"/>); docs/protocol.md says so.
/// </remarks>
internal readonly record struct SearchCursor(ResultKey After, bool Typo)
{
    /// <summary>The encoded length.</summary>
    public const int Length = 35;

    private const byte Version = 1;
    private const byte TypoFlag = 1;

    /// <summary>Encodes the cursor of <paramref name="query"/>.</summary>
    public byte[] Encode(SearchIndexQuery query)
    {
        byte[] bytes = new byte[Length];
        bytes[0] = Version;
        bytes[1] = Typo ? TypoFlag : (byte)0;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(2), After.Ticks);
        bytes[10] = (byte)After.Class;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(11), After.IdHigh);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(19), After.IdLow);
        Fingerprint(query, bytes.AsSpan(27, 8));
        return bytes;
    }

    /// <summary>Parses untrusted bytes; false when they are not a cursor of <paramref name="query"/>.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> bytes, SearchIndexQuery query, out SearchCursor cursor)
    {
        cursor = default;
        if (bytes.Length != Length || bytes[0] != Version || bytes[1] > TypoFlag)
        {
            return false;
        }

        bool typo = bytes[1] == TypoFlag;
        long ticks = BinaryPrimitives.ReadInt64BigEndian(bytes[2..]);
        int matchClass = bytes[10];
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
            || matchClass > (typo ? MatchClass.Typo : MatchClass.Stemmed))
        {
            return false;
        }

        Span<byte> expected = stackalloc byte[8];
        Fingerprint(query, expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, bytes[27..]))
        {
            return false;
        }

        cursor = new SearchCursor(
            new ResultKey(ticks, matchClass, BinaryPrimitives.ReadInt64BigEndian(bytes[11..]), BinaryPrimitives.ReadInt64BigEndian(bytes[19..])),
            typo);
        return true;
    }

    private static void Fingerprint(SearchIndexQuery query, Span<byte> destination)
    {
        var text = new StringBuilder(query.Text.Length + 128);
        text.Append("yanki.search.cursor.v1\n").Append(query.Text).Append('\n');
        foreach (Guid sender in query.SenderIds.Distinct().Order())
        {
            text.Append(sender.ToString("N", CultureInfo.InvariantCulture)).Append(',');
        }

        text.Append('\n')
            .Append(query.After is DateTime after ? Index.IndexFields.UtcTicks(after).ToString(CultureInfo.InvariantCulture) : "-")
            .Append('\n')
            .Append(query.Before is DateTime before ? Index.IndexFields.UtcTicks(before).ToString(CultureInfo.InvariantCulture) : "-");
        if (query.HasFile)
        {
            text.Append("\nhas:file");
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()), hash);
        hash[..destination.Length].CopyTo(destination);
    }
}
