using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Yanki.Data.Modeling;

/// <summary>
/// How a message id is stored (plan T13): <c>binary(16)</c> in RFC 9562 byte order, so SQL Server's byte-wise
/// comparison is the UUIDv7's time order and the unique index on <c>messages.id</c> appends at its end. The wire
/// and every record keep the <see cref="Guid"/>; only the data layer sees the bytes. Every column that refers to a
/// message id (<c>messages.parent_id</c>, <c>reactions.message_id</c>, <c>attachments.message_id</c>,
/// <c>thread_meta.root_message_id</c>) uses the same representation, or joins would silently match nothing.
/// </summary>
public static class MessageIdStorage
{
    /// <summary>The SQL column type.</summary>
    public const string ColumnType = "binary(16)";

    private static readonly ValueConverter<Guid, byte[]> Converter = new(
        id => id.ToByteArray(true),
        bytes => new Guid(bytes, true));

    /// <summary>The stored bytes of <paramref name="id"/>.</summary>
    public static byte[] ToBytes(Guid id) => id.ToByteArray(bigEndian: true);

    /// <summary>The id of stored bytes.</summary>
    public static Guid FromBytes(byte[] bytes) => new(bytes, bigEndian: true);

    /// <summary>The id of the stored bytes in column <paramref name="ordinal"/>.</summary>
    internal static Guid Read(SqlDataReader reader, int ordinal)
    {
        byte[] bytes = new byte[16];
        if (reader.GetBytes(ordinal, 0, bytes, 0, 16) != 16)
        {
            throw new InvalidOperationException("A stored message id is not 16 bytes long.");
        }

        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>Adds a <c>binary(16)</c> parameter holding <paramref name="id"/> (or NULL).</summary>
    internal static SqlParameter AddParameter(SqlCommand command, string name, Guid? id)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.Binary, 16);
        parameter.Value = id.HasValue ? ToBytes(id.Value) : DBNull.Value;
        return parameter;
    }

    /// <summary>Maps a <see cref="Guid"/> property to the message id representation.</summary>
    internal static PropertyBuilder<Guid> IsMessageId(this PropertyBuilder<Guid> property) =>
        property.HasConversion(Converter).HasColumnType(ColumnType).IsFixedLength();

    /// <summary>Maps a nullable <see cref="Guid"/> property to the message id representation.</summary>
    internal static PropertyBuilder<Guid?> IsMessageId(this PropertyBuilder<Guid?> property) =>
        property.HasConversion(Converter).HasColumnType(ColumnType).IsFixedLength();
}
