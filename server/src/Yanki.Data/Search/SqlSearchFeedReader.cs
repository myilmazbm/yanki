using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Ids;
using Yanki.Core.Search;
using Yanki.Data.Chat;

namespace Yanki.Data.Search;

/// <summary>
/// The search node's feed reads (T9). Each is one statement under RCSI: no shared lock is taken on <c>messages</c> or
/// <c>message_changes</c>, nothing is held after the statement, and the send path gains no work. New messages are a range
/// seek on the time-ordered unique index of <c>messages.id</c> (M2's catch-up pattern) with a key lookup per row for the
/// body; changes are a range of <c>message_changes</c>' clustered key with a clustered seek per row on <c>messages</c>.
/// </summary>
public sealed class SqlSearchFeedReader(SqlConnectionSource connections) : ISearchFeedReader
{
    /// <summary>A rebuild page may read a cold part of <c>messages</c>: it gets more time than a request (seconds).</summary>
    internal const int RebuildCommandTimeoutSeconds = 300;

    private const string NewMessagesSql = $"""
        SET NOCOUNT ON;
        {SearchSql.DeclareBound}
        SELECT k.id, {SearchSql.MessageColumns}
        FROM (SELECT TOP (@limit) i.id, i.conversation_id, i.seq
              FROM dbo.messages AS i WITH (FORCESEEK (IX_messages_id (id)))
              WHERE i.id > @after AND i.id <= @bound
              ORDER BY i.id) AS k
        JOIN dbo.messages AS m ON m.conversation_id = k.conversation_id AND m.seq = k.seq
        ORDER BY k.id;
        """;

    // The rebuild scan: the same seek without the clock bound (the rebuild bounds it itself). Deleted rows are read too:
    // they come back as deletions, and the rebuild writes their placeholders (P20 (dz)).
    private const string RebuildSql = $"""
        SET NOCOUNT ON;
        SELECT k.id, {SearchSql.MessageColumns}
        FROM (SELECT TOP (@limit) i.id, i.conversation_id, i.seq
              FROM dbo.messages AS i WITH (FORCESEEK (IX_messages_id (id)))
              WHERE i.id > @after
              ORDER BY i.id) AS k
        JOIN dbo.messages AS m ON m.conversation_id = k.conversation_id AND m.seq = k.seq
        ORDER BY k.id;
        """;

    // SYSUTCDATETIME() is a runtime constant of the statement: the gap age is measured against the clock of the read.
    private const string ChangesSql = $"""
        SET NOCOUNT ON;
        SELECT TOP (@limit) c.id, c.changed_at, c.message_id, SYSUTCDATETIME(), c.conversation_id, c.seq, {SearchSql.MessageColumns}
        FROM dbo.message_changes AS c
        LEFT JOIN dbo.messages AS m ON m.conversation_id = c.conversation_id AND m.seq = c.seq
        WHERE c.id > @after_change
        ORDER BY c.id;
        """;

    /// <inheritdoc />
    public Task<SearchFeedPage> ReadNewMessagesAsync(Guid? afterMessageId, TimeSpan settleMargin, int limit, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            NewMessagesSql,
            command =>
            {
                SearchSql.AddAfter(command, afterMessageId);
                SearchSql.AddMargin(command, settleMargin);
                ChatSql.AddInt32(command, "@limit", Math.Max(limit, 1));
            },
            ReadPageAsync,
            cancellationToken);

    /// <inheritdoc />
    public Task<SearchFeedPage> ReadForRebuildAsync(Guid? afterMessageId, int limit, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            RebuildSql,
            command =>
            {
                command.CommandTimeout = Math.Max(command.CommandTimeout, RebuildCommandTimeoutSeconds);
                SearchSql.AddAfter(command, afterMessageId);
                ChatSql.AddInt32(command, "@limit", Math.Max(limit, 1));
            },
            ReadPageAsync,
            cancellationToken);

    /// <inheritdoc />
    public Task<SearchChangePage> ReadChangesAsync(long afterChangeId, TimeSpan gapMargin, int limit, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ChangesSql,
            command =>
            {
                ChatSql.AddInt64(command, "@after_change", Math.Max(afterChangeId, 0));
                ChatSql.AddInt32(command, "@limit", Math.Max(limit, 1));
            },
            async (command, ct) =>
            {
                var rows = new List<ChangeRow>();
                await using (SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct))
                {
                    while (await reader.ReadAsync(ct))
                    {
                        rows.Add(new ChangeRow(
                            reader.GetInt64(0),
                            SearchSql.Utc(reader, 1),
                            Modeling.MessageIdStorage.Read(reader, 2),
                            SearchSql.Utc(reader, 3),
                            reader.GetGuid(4),
                            reader.GetInt64(5),
                            SearchSql.ReadRow(reader, 6)));
                    }
                }

                return TakeGaplessPrefix(rows, Math.Max(afterChangeId, 0), gapMargin);
            },
            cancellationToken);

    /// <summary>
    /// The change rows of one read (docs/data-model.md, <c>message_changes</c>). The cursor (<see cref="SearchChangePage.LastChangeId"/>)
    /// moves only over the gapless prefix: in id order, each missing id stops it until the row after it is older than
    /// <paramref name="gapMargin"/> on the read's clock (then the id is taken as rolled back). The rows past an unexpired
    /// gap are returned too, so that a later edit or deletion is not held back by an in-flight or rolled-back change for
    /// the margin: each row carries its message's current state, so applying it now and again when the cursor passes it
    /// is harmless ("Boşluğun ötesindeki satırlar beklerken de uygulanabilir"). The next read starts at the same cursor, so
    /// nothing is skipped. Several changes of one message collapse to its state (one statement reads one state per message).
    /// </summary>
    internal static SearchChangePage TakeGaplessPrefix(IReadOnlyList<ChangeRow> rows, long afterChangeId, TimeSpan gapMargin)
    {
        long expected = afterChangeId + 1;
        long last = afterChangeId;
        bool held = false;
        var upserts = new Dictionary<Guid, SearchDocument>();
        var deletions = new Dictionary<Guid, SearchDeletion>();
        var order = new List<Guid>();

        foreach (ChangeRow row in rows)
        {
            if (!held && row.Id != expected && row.Now - row.ChangedAt < gapMargin)
            {
                held = true;
            }

            if (!held)
            {
                last = row.Id;
                expected = row.Id + 1;
            }

            // The message is deleted or its row is gone (purged): either way the index keeps only its placeholder. A gone
            // row's time is its id's time (the change row has no creation time; the placeholder only needs a time near it).
            if (row.Message is not { Document: { } document })
            {
                SearchDeletion deletion = row.Message?.AsDeletion()
                    ?? new SearchDeletion(row.MessageId, row.ConversationId, row.Seq, UuidV7.TimeOf(row.MessageId).UtcDateTime);
                if (deletions.TryAdd(row.MessageId, deletion))
                {
                    upserts.Remove(row.MessageId);
                    order.Remove(row.MessageId);
                }

                continue;
            }

            if (deletions.ContainsKey(row.MessageId))
            {
                continue;
            }

            if (!upserts.ContainsKey(row.MessageId))
            {
                order.Add(row.MessageId);
            }

            upserts[row.MessageId] = document;
        }

        return new SearchChangePage([.. order.Select(id => upserts[id])], [.. deletions.Values], last);
    }

    private static async Task<SearchFeedPage> ReadPageAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var documents = new List<SearchDocument>();
        var deletions = new List<SearchDeletion>();
        Guid? last = null;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            last = Modeling.MessageIdStorage.Read(reader, 0);
            SearchRow row = SearchSql.ReadRow(reader, 1)!;
            if (row.Document is { } document)
            {
                documents.Add(document);
            }
            else
            {
                deletions.Add(row.AsDeletion());
            }
        }

        return new SearchFeedPage(documents, deletions, last);
    }

    /// <summary>One <c>message_changes</c> row with its message's current state (null when the message row is gone).</summary>
    internal sealed record ChangeRow(long Id, DateTime ChangedAt, Guid MessageId, DateTime Now, Guid ConversationId, long Seq, SearchRow? Message);
}
