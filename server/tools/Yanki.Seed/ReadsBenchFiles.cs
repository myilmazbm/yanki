using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Data.Modeling;

namespace Yanki.Seed;

/// <summary>
/// The file part of <c>yanki-seed reads</c> (M4's build only; the build before M4 has no file message, and its copy of the
/// command is <c>ReadsBench.cs</c> without this file): the catch-up read over 500 file messages of ten attachments each
/// (the most a message carries), as m4-files-message's benchmark measured it. Each round writes 5,000 completed, clean
/// attachment rows of the group's members (the state a finished upload and its check leave, so no scan job is queued
/// for them), sends 500 file messages that bind them through the product's writer, then reads them back.
/// </summary>
internal static partial class ReadsBench
{
    private const int FilesPerMessage = 10;

    static partial void AddFileSteps(List<Func<int, Task>> steps, Context bench, CancellationToken cancellationToken) =>
        steps.Add(round => FileCatchUpAsync(round, bench, cancellationToken));

    private static async Task FileCatchUpAsync(int round, Context bench, CancellationToken cancellationToken)
    {
        Population population = bench.Population;
        Guid[] senders = [.. Enumerable.Range(0, Context.CatchUp).Select(_ => bench.NextMember())];
        Guid[] pool = await InsertAttachmentsAsync(bench.ConnectionString, population.Hot, senders, cancellationToken);
        bench.AttachmentRowsWritten += pool.Length;
        DateTime fileStart = DateTime.UtcNow.AddMilliseconds(-5);
        for (int i = 0; i < Context.CatchUp; i++)
        {
            AppendResult sent = await bench.Writer.AppendAsync(
                new ChatAppendRequest(population.Hot, senders[i], Core.Ids.UuidV7.Shared.Next(), "Çalışma planı ekte.", null, AttachmentIds: pool[(i * FilesPerMessage)..((i + 1) * FilesPerMessage)]),
                cancellationToken);
            if (sent.Status != AppendStatus.Appended)
            {
                throw new InvalidOperationException("A file message was refused: " + sent.Status);
            }

            bench.FileMessagesWritten++;
        }

        Dictionary<string, (long Reads, long Executions)> before = await bench.CatchUpReadsAsync(cancellationToken);
        await bench.MeasureAsync(round, "catch-up read, 500 recent file messages x 10 attachments", Context.CatchUp, async () =>
        {
            RecentPage page = await bench.Delivery.ReadRecentAsync(fileStart, null, Context.CatchUp, cancellationToken);
            return page.Messages.Count == Context.CatchUp && page.Messages[^1].Message.Attachments is { Count: FilesPerMessage }
                ? page
                : throw new InvalidOperationException("The catch-up read did not return the file messages.");
        });
        bench.Note(await bench.CatchUpReadsAsync(cancellationToken), before);
    }

    /// <summary>Ten stored, clean, unbound attachments per sender (the uploader is the message's sender).</summary>
    private static async Task<Guid[]> InsertAttachmentsAsync(string connectionString, Guid conversation, Guid[] senders, CancellationToken cancellationToken)
    {
        DateTime now = DateTime.UtcNow;
        using var table = new DataTable();
        (string Name, Type Type)[] columns =
        [
            ("id", typeof(byte[])), ("kind", typeof(byte)), ("conversation_id", typeof(Guid)), ("uploader_id", typeof(Guid)),
            ("object_key", typeof(string)), ("stored_at", typeof(DateTime)), ("file_name", typeof(string)), ("media_type", typeof(string)),
            ("size_bytes", typeof(long)), ("scan_status", typeof(byte)), ("scanned_at", typeof(DateTime)), ("scanned_by", typeof(string)),
            ("has_preview", typeof(bool)), ("created_at", typeof(DateTime)),
        ];
        foreach ((string name, Type type) in columns)
        {
            table.Columns.Add(name, type);
        }

        var ids = new Guid[senders.Length * FilesPerMessage];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = Core.Ids.UuidV7.Shared.Next();
            table.Rows.Add(
                MessageIdStorage.ToBytes(ids[i]), (byte)0, conversation, senders[i / FilesPerMessage], BlobKeys.Final(ids[i]), now,
                "Çalışma planı.pdf", "application/pdf", 123_456L, (byte)1, now, "yanki-seed reads", false, now);
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        using var copy = new SqlBulkCopy(connection) { DestinationTableName = "dbo.attachments", BulkCopyTimeout = 600 };
        foreach ((string name, _) in columns)
        {
            copy.ColumnMappings.Add(name, name);
        }

        await copy.WriteToServerAsync(table, cancellationToken);
        return ids;
    }
}
