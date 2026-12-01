using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Search;
using Yanki.Data.Modeling;

namespace Yanki.Data.Search;

/// <summary>What the search node's statements share: the window bound on SQL Server's clock and reading a message row.</summary>
internal static class SearchSql
{
    /// <summary>
    /// The message columns the search statements select, in the order <see cref="ReadRow"/> reads them; prefix the table
    /// alias <c>m</c>. Only what a search document needs: no metadata, mentions or reaction summary.
    /// </summary>
    public const string MessageColumns =
        "m.id, m.conversation_id, m.seq, m.sender_id, m.created_at, m.parent_id, m.body, m.deleted_at";

    /// <summary>Number of columns in <see cref="MessageColumns"/>.</summary>
    public const int MessageColumnCount = 8;

    /// <summary>
    /// T-SQL that declares <c>@now</c> (SQL Server's clock) and <c>@bound</c>: the largest stored message id whose UUIDv7
    /// time is at most <c>@now − @margin_ms</c> (the 48-bit millisecond prefix of the RFC byte order, the rest all ones).
    /// <c>CAST(bigint AS binary(8))</c> is big-endian, so bytes 3–8 are the 48-bit time.
    /// </summary>
    public const string DeclareBound = """
        DECLARE @now datetime2(3) = SYSUTCDATETIME();
        DECLARE @bound binary(16) = CAST(
            SUBSTRING(CAST(DATEDIFF_BIG(millisecond, CONVERT(datetime2(3), '1970-01-01'), DATEADD(millisecond, -@margin_ms, @now)) AS binary(8)), 3, 6)
            + 0xFFFFFFFFFFFFFFFFFFFF AS binary(16));
        """;

    /// <summary>The smallest stored id: "after nothing".</summary>
    private static readonly byte[] Zero = new byte[16];

    /// <summary>Adds <c>@after</c>: the stored bytes of <paramref name="afterId"/>, or all zeros (before every UUIDv7).</summary>
    public static void AddAfter(SqlCommand command, Guid? afterId)
    {
        SqlParameter parameter = command.Parameters.Add("@after", SqlDbType.Binary, 16);
        parameter.Value = afterId.HasValue ? MessageIdStorage.ToBytes(afterId.Value) : Zero;
    }

    /// <summary>Adds <c>@margin_ms</c>, clamped to a day.</summary>
    public static void AddMargin(SqlCommand command, TimeSpan margin) =>
        command.Parameters.Add("@margin_ms", SqlDbType.Int).Value = (int)Math.Clamp(margin.TotalMilliseconds, 0, TimeSpan.FromDays(1).TotalMilliseconds);

    /// <summary>Reads the <see cref="MessageColumns"/> starting at <paramref name="offset"/>; null when there is no row (outer join).</summary>
    public static SearchRow? ReadRow(SqlDataReader reader, int offset)
    {
        if (reader.IsDBNull(offset))
        {
            return null;
        }

        Guid id = MessageIdStorage.Read(reader, offset);
        Guid conversationId = reader.GetGuid(offset + 1);
        long seq = reader.GetInt64(offset + 2);
        DateTime createdAt = DateTime.SpecifyKind(reader.GetDateTime(offset + 4), DateTimeKind.Utc);
        bool deleted = !reader.IsDBNull(offset + 7);
        if (deleted)
        {
            return new SearchRow(id, conversationId, seq, createdAt, null);
        }

        // A row of any kind becomes a document; one without text has no text tokens (P20 (dz): every seq is indexed).
        var document = new SearchDocument(
            id,
            conversationId,
            seq,
            reader.GetGuid(offset + 3),
            createdAt,
            reader.IsDBNull(offset + 5) ? null : MessageIdStorage.Read(reader, offset + 5),
            reader.IsDBNull(offset + 6) ? string.Empty : reader.GetString(offset + 6));
        return new SearchRow(id, conversationId, seq, createdAt, document);
    }

    /// <summary>A UTC <c>datetime2</c>.</summary>
    public static DateTime Utc(SqlDataReader reader, int ordinal) =>
        DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    /// <summary>A nullable UTC <c>datetime2</c>.</summary>
    public static DateTime? UtcOrNull(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Utc(reader, ordinal);
}
