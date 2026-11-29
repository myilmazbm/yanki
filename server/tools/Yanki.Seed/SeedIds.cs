using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Yanki.Seed;

/// <summary>
/// Deterministic clustered-key ids of seeded rows. SQL Server orders <c>uniqueidentifier</c> by its last six bytes
/// first (<c>docs/data-model.md</c>, "Neden sıralı GUID"), so the ordinal goes there big-endian and an id sorts
/// exactly like its ordinal: rows written in ordinal order append to their clustered index, the way the product's
/// own sequential GUIDs do. The first ten bytes are a per-database, per-kind prefix derived from the seed marker,
/// so ids are stable across a resumed run and never collide with ids the product generates.
/// </summary>
internal sealed class SeedIds
{
    private readonly byte[] _users;
    private readonly byte[] _sessions;
    private readonly byte[] _conversations;
    private readonly byte[] _other;

    public SeedIds(Guid markerId)
    {
        _users = Prefix(markerId, "users");
        _sessions = Prefix(markerId, "sessions");
        _conversations = Prefix(markerId, "conversations");
        _other = Prefix(markerId, "other");
    }

    public Guid User(long ordinal) => Make(_users, ordinal);

    public Guid Session(long ordinal) => Make(_sessions, ordinal);

    public Guid Conversation(long ordinal) => Make(_conversations, ordinal);

    /// <summary>The identity source (ordinal 0) and the team (ordinal 1).</summary>
    public Guid Other(long ordinal) => Make(_other, ordinal);

    /// <summary>The ordinal of a seeded user id, or -1 when the id was not made by this database's seed.</summary>
    public long UserOrdinal(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        if (!bytes[..10].SequenceEqual(_users))
        {
            return -1;
        }

        Span<byte> ordinal = stackalloc byte[8];
        bytes[10..].CopyTo(ordinal[2..]);
        return (long)BinaryPrimitives.ReadUInt64BigEndian(ordinal);
    }

    private static Guid Make(byte[] prefix, long ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        Span<byte> bytes = stackalloc byte[16];
        prefix.CopyTo(bytes);
        Span<byte> value = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(value, (ulong)ordinal);
        value[2..].CopyTo(bytes[10..]);
        return new Guid(bytes);
    }

    private static byte[] Prefix(Guid markerId, string kind)
    {
        byte[] input = [.. markerId.ToByteArray(), .. System.Text.Encoding.ASCII.GetBytes(kind)];
        return SHA256.HashData(input)[..10];
    }
}
