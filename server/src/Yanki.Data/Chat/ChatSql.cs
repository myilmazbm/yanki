using System.Collections.Frozen;
using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Data.Modeling;

namespace Yanki.Data.Chat;

/// <summary>
/// What the M2 chat paths share: opening a connection and running one batch with the failure translation the data
/// interfaces promise (<see cref="DataUnavailableException"/> for transient failures, cancellation as
/// <see cref="OperationCanceledException"/>, everything else unchanged), and reading a message row.
/// </summary>
internal static class ChatSql
{
    /// <summary>
    /// The message columns every read selects, in the order <see cref="ReadMessage"/> reads them: the table alias
    /// <c>m</c> for the message and <c>t</c> for its thread summary, which <see cref="ThreadJoin"/> brings in (M3, P8:
    /// every root read from SQL carries its summary).
    /// </summary>
    public const string MessageColumns =
        "m.id, m.conversation_id, m.seq, m.rev, m.sender_id, m.client_msg_id, m.body, m.metadata, m.created_at, m.deleted_at, " +
        "m.parent_id, m.kind, m.edited_at, m.mentions, m.reaction_summary, m.deleted_by, " +
        "t.reply_count, t.last_reply_seq, t.last_reply_at, " + AttachmentsColumn;

    /// <summary>
    /// M4 (T10; docs/data-model.md "Dosyalar (M4)"): the index every message read takes a message's attachments from, in
    /// position order with every wire field (<c>(message_id, position) INCLUDE (…) WHERE message_id IS NOT NULL</c>).
    /// </summary>
    public const string AttachmentIndex = "IX_attachments_message_id_position";

    /// <summary>
    /// M4 (T10): a file message's attachments as JSON (<see cref="AttachmentsJson"/>), NULL for every other message and
    /// for a deleted one (it carries none). The CASE guards the subquery: SQL Server runs a CASE's subquery only for the
    /// rows whose condition holds (a pass-through predicate on the apply), so a text message reads nothing more than in
    /// M3. The rows come from the same statement as the message row: one RCSI snapshot, so the state of every
    /// attachment is the one of the message's <c>rev</c>.
    /// </summary>
    public const string AttachmentsColumn =
        "CASE WHEN m.kind = 2 AND m.deleted_at IS NULL THEN (" + AttachmentsJsonPrefix + "m.id" + AttachmentsJsonSuffix + ") END";

    // The attachments of one message (the id expression between the two parts), one range seek on AttachmentIndex.
    private const string AttachmentsJsonPrefix =
        "SELECT a.id AS i, a.file_name AS n, a.media_type AS t, a.size_bytes AS s, a.width AS w, a.height AS h, " +
        "a.placeholder AS p, a.scan_status AS x, a.has_preview AS v " +
        "FROM dbo.attachments AS a WITH (FORCESEEK (" + AttachmentIndex + " (message_id))) " +
        "WHERE a.message_id IS NOT NULL AND a.message_id = ";

    private const string AttachmentsJsonSuffix = " ORDER BY a.position FOR JSON PATH";

    /// <summary>
    /// The attachments of the message whose stored id is <paramref name="messageId"/> (a <c>binary(16)</c> expression), as
    /// the JSON text <see cref="MessageStateCodec.DecodeAttachments"/> reads; NULL when it has none.
    /// </summary>
    public static string AttachmentsJson(string messageId) => "(" + AttachmentsJsonPrefix + messageId + AttachmentsJsonSuffix + ")";

    /// <summary>
    /// The join behind the <c>t</c> columns of <see cref="MessageColumns"/>: one seek on <c>thread_meta</c>'s key per
    /// root row (a reply never matches), after the message rows are chosen.
    /// </summary>
    public const string ThreadJoin =
        "LEFT JOIN dbo.thread_meta AS t ON m.parent_id IS NULL AND t.root_message_id = m.id";

    /// <summary>
    /// The filtered unique index on <c>messages (conversation_id, rev) WHERE rev IS NOT NULL</c> (migration M2Chat): the
    /// access path of a rev-ordered read, named in the replay's FORCESEEK hint (docs/data-model.md "Erişim yolları").
    /// Such a read must state <c>rev IS NOT NULL</c> for the filter to match (and the session needs
    /// <c>QUOTED_IDENTIFIER ON</c>, SqlClient's default).
    /// </summary>
    public const string RevIndex = "IX_messages_conversation_id_rev";

    /// <summary>Number of columns in <see cref="MessageColumns"/>.</summary>
    public const int MessageColumnCount = 20;

    /// <summary>
    /// <see cref="MessageColumnCount"/> typed NULLs, for result rows that carry no message (the constant rows of a
    /// batch's failure path).
    /// </summary>
    public const string NullMessageColumns =
        "CONVERT(binary(16), NULL), CONVERT(uniqueidentifier, NULL), CONVERT(bigint, NULL), CONVERT(bigint, NULL), " +
        "CONVERT(uniqueidentifier, NULL), CONVERT(uniqueidentifier, NULL), CONVERT(nvarchar(4000), NULL), " +
        "CONVERT(nvarchar(max), NULL), CONVERT(datetime2(3), NULL), CONVERT(datetime2(3), NULL), " +
        "CONVERT(binary(16), NULL), CONVERT(tinyint, NULL), CONVERT(datetime2(3), NULL), CONVERT(varbinary(321), NULL), " +
        "CONVERT(varchar(2000), NULL), CONVERT(uniqueidentifier, NULL), CONVERT(int, NULL), CONVERT(bigint, NULL), " +
        "CONVERT(datetime2(3), NULL), CONVERT(nvarchar(max), NULL)";

    /// <summary>
    /// The caller's own emojis on a message (alias <c>m</c>; the caller is <c>@user_id</c>), one key-prefix seek on
    /// <c>reactions</c>, only for a message that has a summary (docs/protocol.md "<c>myReactions</c> zarfı"); its
    /// column is <c>mr.emojis</c>. Whether the summary is incomplete is decided in C# from the same row.
    /// </summary>
    public const string MyReactionsApply =
        "OUTER APPLY (SELECT STRING_AGG(r.emoji, NCHAR(10)) AS emojis FROM dbo.reactions AS r " +
        "WHERE m.reaction_summary IS NOT NULL AND r.message_id = m.id AND r.user_id = @user_id) AS mr";

    /// <summary>Unique index violations (2601, 2627).</summary>
    public static bool IsUniqueViolation(SqlException exception) => exception.Number is 2601 or 2627;

    // Errors after which the same request can succeed: connection loss, timeouts, deadlock victim, lock timeout,
    // failover and database availability, resource limits. Class >= 20 (fatal, connection broken) counts too.
    private static readonly FrozenSet<int> TransientNumbers = new[]
    {
        -2, -1, 2, 53, 64, 121, 233, 258, 1205, 1222, 4060, 4221, 976, 978, 983, 3960, 8628, 8645, 8651,
        10053, 10054, 10060, 10928, 10929, 11001, 40143, 40197, 40501, 40613, 49918, 49919, 49920,
    }.ToFrozenSet();

    /// <summary>
    /// Opens a connection, builds the command, and runs <paramref name="body"/> with the failure translation.
    /// </summary>
    public static Task<T> RunAsync<T>(
        SqlConnectionSource connections,
        string sql,
        Action<SqlCommand> parameters,
        Func<SqlCommand, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken) =>
        RunAsync(connections, sql, parameters, body, null, cancellationToken);

    /// <summary>
    /// <see cref="RunAsync{T}(SqlConnectionSource, string, Action{SqlCommand}, Func{SqlCommand, CancellationToken, Task{T}}, CancellationToken)"/>
    /// with the append's stage timing (<paramref name="diagnostics"/>, finding 3 of docs/m2-measurements.md). The timing
    /// uses the stamps this method takes anyway; for a slow append whose log line is let through, the session's waits are
    /// read on the same connection after the result is returned (the connection then goes back to the pool).
    /// </summary>
    public static async Task<T> RunAsync<T>(
        SqlConnectionSource connections,
        string sql,
        Action<SqlCommand> parameters,
        Func<SqlCommand, CancellationToken, Task<T>> body,
        AppendDiagnostics? diagnostics,
        CancellationToken cancellationToken)
    {
        DataFailureStage stage = DataFailureStage.Connection;
        long begun = Stopwatch.GetTimestamp();
        long started = begun;
        try
        {
            SqlConnection connection;
            try
            {
                connection = await connections.OpenAsync(cancellationToken);
            }
            catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Pool exhaustion ("Timeout expired … obtaining a connection from the pool") is raised this way.
                throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex)
                {
                    Failure = new DataFailure(stage, "pool_timeout", 0, 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
                };
            }

            stage = DataFailureStage.Statement;
            started = Stopwatch.GetTimestamp();
            if (diagnostics is not null)
            {
                AppendDiagnostics.ConnectionOpened(begun, started);
            }

            bool handedOff = false;
            try
            {
                T result;
                await using (SqlCommand command = connections.NewCommand(sql, connection))
                {
                    parameters(command);
                    result = await body(command, cancellationToken);
                }

                // A slow append's wait read takes the connection over and returns it to the pool when done.
                handedOff = diagnostics is not null && diagnostics.BatchFinished(connection, begun, started);
                return result;
            }
            finally
            {
                if (!handedOff)
                {
                    await connection.DisposeAsync();
                }
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // SqlClient reports a cancelled command as a SqlException ("Operation cancelled by user").
            throw new OperationCanceledException(null, ex, cancellationToken);
        }
        catch (SqlException ex) when (IsTransient(ex))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex)
            {
                Failure = Describe(ex, stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
            };
        }
    }

    /// <summary>The loggable facts of a SQL failure: the first error's number and the exception's class, never its message.</summary>
    public static DataFailure Describe(SqlException exception, DataFailureStage stage, double elapsedMs)
    {
        ArgumentNullException.ThrowIfNull(exception);
        int number = exception.Errors.Count > 0 ? exception.Errors[0].Number : exception.Number;
        return new DataFailure(stage, "sql_error", number, exception.Class, elapsedMs);
    }

    /// <summary>Whether a SQL error is one after which the same request can succeed.</summary>
    public static bool IsTransient(SqlException exception)
    {
        if (exception.Class >= 20)
        {
            return true;
        }

        foreach (SqlError error in exception.Errors)
        {
            if (TransientNumbers.Contains(error.Number))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Adds a <c>uniqueidentifier</c> parameter.</summary>
    public static void AddGuid(SqlCommand command, string name, Guid value) =>
        command.Parameters.Add(name, SqlDbType.UniqueIdentifier).Value = value;

    /// <summary>Adds a <c>bigint</c> parameter, NULL when <paramref name="value"/> is null.</summary>
    public static void AddInt64(SqlCommand command, string name, long? value) =>
        command.Parameters.Add(name, SqlDbType.BigInt).Value = value.HasValue ? value.Value : DBNull.Value;

    /// <summary>Adds an <c>int</c> parameter.</summary>
    public static void AddInt32(SqlCommand command, string name, int value) =>
        command.Parameters.Add(name, SqlDbType.Int).Value = value;

    /// <summary>
    /// Adds an <c>nvarchar(max)</c> parameter holding a JSON array of ids, for <c>OPENJSON</c> (no table type needed
    /// in the schema). Ids are written in canonical form; nothing user-controlled reaches the text.
    /// </summary>
    public static void AddIdArray(SqlCommand command, string name, IEnumerable<Guid> ids)
    {
        var json = new StringBuilder("[");
        foreach (Guid id in ids)
        {
            if (json.Length > 1)
            {
                json.Append(',');
            }

            json.Append('"').Append(id.ToString("D")).Append('"');
        }

        json.Append(']');
        command.Parameters.Add(name, SqlDbType.NVarChar, -1).Value = json.ToString();
    }

    /// <summary>Reads a nullable <c>bigint</c> as 0 when NULL (rows are buffered: no blocking read).</summary>
    public static long GetInt64OrZero(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : reader.GetInt64(ordinal);

    /// <summary>Reads a nullable <c>uniqueidentifier</c> (rows are buffered: no blocking read).</summary>
    public static Guid? GetGuidOrNull(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);

    /// <summary>Reads a nullable string (rows are buffered: no blocking read).</summary>
    public static string? GetStringOrNull(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>Whether a column is NULL (rows are buffered: no blocking read).</summary>
    public static bool IsNull(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal);

    /// <summary>Reads a UTC <c>datetime2</c>.</summary>
    public static DateTime ReadUtc(SqlDataReader reader, int ordinal) =>
        DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    /// <summary>Reads a nullable UTC <c>datetime2</c>.</summary>
    public static DateTime? ReadUtcOrNull(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ReadUtc(reader, ordinal);

    /// <summary>
    /// Reads the <see cref="MessageColumns"/> starting at <paramref name="offset"/>; null when the row has no
    /// message (an outer apply without a match). A deleted message carries no body, metadata, mentions, reactions or
    /// edit time (the batches clear them); a root carries its thread summary (<see cref="ThreadSummaryRecord.Empty"/>
    /// without replies), a reply none. M4: a file message carries its attachments; a deleted one carries none.
    /// </summary>
    public static ChatMessageRecord? ReadMessage(SqlDataReader reader, int offset)
    {
        if (reader.IsDBNull(offset))
        {
            return null;
        }

        Guid senderId = reader.GetGuid(offset + 4);
        DateTime? deletedAt = ReadUtcOrNull(reader, offset + 9);
        Guid? parentId = reader.IsDBNull(offset + 10) ? null : MessageIdStorage.Read(reader, offset + 10);
        bool deleted = deletedAt is not null;

        ThreadSummaryRecord? thread = null;
        if (parentId is null)
        {
            thread = reader.IsDBNull(offset + 16)
                ? ThreadSummaryRecord.Empty
                : new ThreadSummaryRecord(
                    reader.GetInt32(offset + 16),
                    GetInt64OrZero(reader, offset + 17),
                    ReadUtcOrNull(reader, offset + 18));
        }

        return new ChatMessageRecord(
            MessageIdStorage.Read(reader, offset),
            reader.GetGuid(offset + 1),
            reader.GetInt64(offset + 2),
            reader.IsDBNull(offset + 3) ? 0 : reader.GetInt64(offset + 3),
            senderId,
            reader.GetGuid(offset + 5),
            deleted || reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
            deleted || reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7),
            ReadUtc(reader, offset + 8),
            deletedAt,
            parentId,
            (MessageKind)reader.GetByte(offset + 11),
            deleted ? null : ReadUtcOrNull(reader, offset + 12),
            deleted || reader.IsDBNull(offset + 13) ? null : MessageStateCodec.DecodeMentions((byte[])reader.GetValue(offset + 13)),
            deleted || reader.IsDBNull(offset + 14) ? null : MessageStateCodec.DecodeSummary(reader.GetString(offset + 14)),
            thread,
            DeletedByModerator: deleted && !reader.IsDBNull(offset + 15) && reader.GetGuid(offset + 15) != senderId,
            Attachments: deleted || reader.IsDBNull(offset + 19) ? null : MessageStateCodec.DecodeAttachments(reader.GetString(offset + 19)));
    }
}
