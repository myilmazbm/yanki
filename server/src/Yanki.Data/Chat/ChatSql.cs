using System.Collections.Frozen;
using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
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
    /// The message columns every read selects, in the order <see cref="ReadMessage"/> reads them; prefix the
    /// table alias <c>m</c>.
    /// </summary>
    public const string MessageColumns =
        "m.id, m.conversation_id, m.seq, m.rev, m.sender_id, m.client_msg_id, m.body, m.metadata, m.created_at, m.deleted_at";

    /// <summary>Number of columns in <see cref="MessageColumns"/>.</summary>
    public const int MessageColumnCount = 10;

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

    /// <summary>Reads a UTC <c>datetime2</c>.</summary>
    public static DateTime ReadUtc(SqlDataReader reader, int ordinal) =>
        DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    /// <summary>Reads a nullable UTC <c>datetime2</c>.</summary>
    public static DateTime? ReadUtcOrNull(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : ReadUtc(reader, ordinal);

    /// <summary>
    /// Reads the <see cref="MessageColumns"/> starting at <paramref name="offset"/>; null when the row has no
    /// message (an outer apply without a match).
    /// </summary>
    public static ChatMessageRecord? ReadMessage(SqlDataReader reader, int offset)
    {
        if (reader.IsDBNull(offset))
        {
            return null;
        }

        return new ChatMessageRecord(
            MessageIdStorage.Read(reader, offset),
            reader.GetGuid(offset + 1),
            reader.GetInt64(offset + 2),
            reader.IsDBNull(offset + 3) ? 0 : reader.GetInt64(offset + 3),
            reader.GetGuid(offset + 4),
            reader.GetGuid(offset + 5),
            reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
            reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7),
            ReadUtc(reader, offset + 8),
            ReadUtcOrNull(reader, offset + 9));
    }
}
