namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>How <c>messages.id</c> is stored in a spike table (T13).</summary>
internal enum IdRepresentation
{
    /// <summary>Today: the UUIDv7 as a <c>uniqueidentifier</c>; random in SQL Server's order.</summary>
    GuidAsIs,

    /// <summary>A <c>uniqueidentifier</c> whose bytes are permuted so SQL Server's order is time order.</summary>
    GuidSqlOrdered,

    /// <summary>The UUIDv7 in RFC 9562 byte order as <c>binary(16)</c>; byte-wise order is time order.</summary>
    Binary16,
}

/// <summary>Conversions between the wire UUIDv7 and the stored representations of T13.</summary>
internal static class MessageIds
{
    /// <summary>
    /// SQL Server compares <c>uniqueidentifier</c> by the bytes of <see cref="Guid.ToByteArray()"/>
    /// in this order: 10..15, then 8..9, then 6..7, then 4..5, then 0..3 (each group high byte
    /// first as listed). Writing the RFC bytes 0..15 of the UUIDv7 into these positions makes the
    /// SQL order equal to the RFC (time) order. The mapping is checked against the server by the
    /// spike itself before any number is taken (<c>MessageIdSpike</c>).
    /// </summary>
    private static readonly int[] SqlOrder = [10, 11, 12, 13, 14, 15, 8, 9, 6, 7, 4, 5, 0, 1, 2, 3];

    public static string SqlType(IdRepresentation representation) =>
        representation == IdRepresentation.Binary16 ? "binary(16)" : "uniqueidentifier";

    /// <summary>The value to send to SQL Server for a wire UUIDv7.</summary>
    public static object ToSql(Guid uuidV7, IdRepresentation representation) => representation switch
    {
        IdRepresentation.GuidAsIs => uuidV7,
        IdRepresentation.GuidSqlOrdered => ToSqlOrderedGuid(uuidV7),
        IdRepresentation.Binary16 => uuidV7.ToByteArray(bigEndian: true),
        _ => throw new ArgumentOutOfRangeException(nameof(representation)),
    };

    public static Guid ToSqlOrderedGuid(Guid uuidV7)
    {
        Span<byte> rfc = stackalloc byte[16];
        uuidV7.TryWriteBytes(rfc, bigEndian: true, out _);
        Span<byte> stored = stackalloc byte[16];
        for (var i = 0; i < 16; i++)
        {
            stored[SqlOrder[i]] = rfc[i];
        }

        return new Guid(stored);
    }

    public static Guid FromSqlOrderedGuid(Guid stored)
    {
        Span<byte> raw = stackalloc byte[16];
        stored.TryWriteBytes(raw);
        Span<byte> rfc = stackalloc byte[16];
        for (var i = 0; i < 16; i++)
        {
            rfc[i] = raw[SqlOrder[i]];
        }

        return new Guid(rfc, bigEndian: true);
    }

    /// <summary>
    /// The smallest UUIDv7-shaped value at a millisecond: timestamp bytes, everything else zero. Every
    /// real UUIDv7 of that millisecond sorts at or after it, so <c>[Floor(t0), Floor(t1))</c> is the
    /// window of ids created in <c>[t0, t1)</c>.
    /// </summary>
    public static Guid Floor(DateTimeOffset at)
    {
        var ms = at.ToUnixTimeMilliseconds();
        Span<byte> rfc = stackalloc byte[16];
        for (var i = 0; i < 6; i++)
        {
            rfc[i] = (byte)(ms >> (8 * (5 - i)));
        }

        return new Guid(rfc, bigEndian: true);
    }
}
