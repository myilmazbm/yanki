using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Search;
using Yanki.Data.Chat;
using Yanki.Data.Modeling;

namespace Yanki.Data.Search;

/// <summary>What the search node's statements share: the window bound on SQL Server's clock and reading a message row.</summary>
internal static class SearchSql
{
    /// <summary>
    /// The message columns the search statements select, in the order <see cref="ReadRow"/> reads them; prefix the table
    /// alias <c>m</c>. Only what a search document needs: no metadata, mentions or reaction summary. The last is
    /// <see cref="AttachmentsColumn"/>.
    /// </summary>
    public const string MessageColumns =
        "m.id, m.conversation_id, m.seq, m.sender_id, m.created_at, m.parent_id, m.body, m.deleted_at, " + AttachmentsColumn;

    /// <summary>Number of columns in <see cref="MessageColumns"/>.</summary>
    public const int MessageColumnCount = 9;

    /// <summary>
    /// M4 (m4-search-files): a live file message's attachments as JSON (name, media type, size, in position order), NULL
    /// for every other row. The pattern of the message read path (<see cref="ChatSql.AttachmentsColumn"/>, docs/data-model.md
    /// "Okuma"): SQL Server runs a CASE's subquery only for the rows whose condition holds, so a text message reads nothing
    /// more than before, and a file message adds one range seek on <see cref="ChatSql.AttachmentIndex"/>, whose INCLUDE
    /// list covers the three columns (no key lookup). The rows come from the same statement as the message row.
    /// </summary>
    public const string AttachmentsColumn =
        "CASE WHEN m.kind = 2 AND m.deleted_at IS NULL THEN (" +
        "SELECT a.file_name AS n, a.media_type AS t, a.size_bytes AS s " +
        "FROM dbo.attachments AS a WITH (FORCESEEK (" + ChatSql.AttachmentIndex + " (message_id))) " +
        "WHERE a.message_id IS NOT NULL AND a.message_id = m.id ORDER BY a.position FOR JSON PATH) END";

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
            reader.IsDBNull(offset + 6) ? string.Empty : reader.GetString(offset + 6),
            reader.IsDBNull(offset + 8) ? null : DecodeAttachments(reader.GetString(offset + 8)));
        return new SearchRow(id, conversationId, seq, createdAt, document);
    }

    /// <summary>The JSON of <see cref="AttachmentsColumn"/>: <c>[{"n": name, "t": media type, "s": size}, …]</c>.</summary>
    internal static IReadOnlyList<SearchAttachment>? DecodeAttachments(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var attachments = new List<SearchAttachment>(document.RootElement.GetArrayLength());
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            attachments.Add(new SearchAttachment(
                item.GetProperty("n").GetString() ?? string.Empty,
                item.GetProperty("t").GetString() ?? string.Empty,
                item.GetProperty("s").GetInt64()));
        }

        return attachments.Count == 0 ? null : attachments;
    }

    /// <summary>A UTC <c>datetime2</c>.</summary>
    public static DateTime Utc(SqlDataReader reader, int ordinal) =>
        DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    /// <summary>A nullable UTC <c>datetime2</c>.</summary>
    public static DateTime? UtcOrNull(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Utc(reader, ordinal);
}
