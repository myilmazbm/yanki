using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Data.Modeling;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// M4 (m4-files-message): completed uploads written straight into <c>attachments</c>, the state the upload package's
/// complete leaves (the row with its final key, moved in), so the message paths can be tested without the upload routes.
/// </summary>
internal static class FileMessageSeed
{
    /// <summary>What one seeded attachment row looks like; every field defaults to a bindable, stored, pending file.</summary>
    public sealed record Row(Guid ConversationId, Guid UploaderId)
    {
        public Guid Id { get; init; } = Guid.CreateVersion7();

        public AttachmentKind Kind { get; init; } = AttachmentKind.File;

        public Guid? ThumbnailOf { get; init; }

        public bool Stored { get; init; } = true;

        public ScanStatus State { get; init; } = ScanStatus.Pending;

        public bool HasPreview { get; init; }

        public string Name { get; init; } = "rapor.pdf";

        public string MediaType { get; init; } = "application/pdf";

        public long Size { get; init; } = 1234;

        public int? Width { get; init; }

        public int? Height { get; init; }

        public string? Placeholder { get; init; }

        /// <summary>The completion time; null is "now" of the caller's clock.</summary>
        public DateTime? CreatedAt { get; init; }
    }

    /// <summary>Inserts <paramref name="rows"/> on <paramref name="connectionString"/>'s database; returns their ids.</summary>
    public static async Task<Guid[]> InsertAsync(string connectionString, DateTime now, CancellationToken cancellationToken, params Row[] rows)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        foreach (Row row in rows)
        {
            await using var command = new SqlCommand(
                """
                INSERT INTO dbo.attachments
                    (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key, stored_at,
                     file_name, media_type, size_bytes, sha256, scan_status, scan_detail, scanned_at, scanned_by, has_preview,
                     placeholder, width, height, created_at, deleted_at, content_deleted_at)
                VALUES
                    (@id, @kind, @thumbnail_of, @conversation_id, @uploader_id, NULL, NULL, @object_key, @stored_at,
                     @name, @media_type, @size, NULL, @state, NULL, NULL, NULL, @has_preview,
                     @placeholder, @width, @height, @created_at, NULL, NULL);
                """,
                connection);
            DateTime created = row.CreatedAt ?? now;
            command.Parameters.Add("@id", System.Data.SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(row.Id);
            command.Parameters.Add("@kind", System.Data.SqlDbType.TinyInt).Value = (byte)row.Kind;
            command.Parameters.Add("@thumbnail_of", System.Data.SqlDbType.Binary, 16).Value =
                row.ThumbnailOf is { } of ? MessageIdStorage.ToBytes(of) : DBNull.Value;
            command.Parameters.AddWithValue("@conversation_id", row.ConversationId);
            command.Parameters.AddWithValue("@uploader_id", row.UploaderId);
            command.Parameters.AddWithValue("@object_key", BlobKeys.Final(row.Id));
            command.Parameters.Add("@stored_at", System.Data.SqlDbType.DateTime2).Value = row.Stored ? created : DBNull.Value;
            command.Parameters.AddWithValue("@name", row.Name);
            command.Parameters.Add("@media_type", System.Data.SqlDbType.VarChar, 100).Value = row.MediaType;
            command.Parameters.AddWithValue("@size", row.Size);
            command.Parameters.Add("@state", System.Data.SqlDbType.TinyInt).Value = (byte)row.State;
            command.Parameters.AddWithValue("@has_preview", row.HasPreview);
            command.Parameters.Add("@placeholder", System.Data.SqlDbType.VarChar, 64).Value = (object?)row.Placeholder ?? DBNull.Value;
            command.Parameters.Add("@width", System.Data.SqlDbType.Int).Value = (object?)row.Width ?? DBNull.Value;
            command.Parameters.Add("@height", System.Data.SqlDbType.Int).Value = (object?)row.Height ?? DBNull.Value;
            command.Parameters.Add("@created_at", System.Data.SqlDbType.DateTime2).Value = created;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return [.. rows.Select(static r => r.Id)];
    }
}
