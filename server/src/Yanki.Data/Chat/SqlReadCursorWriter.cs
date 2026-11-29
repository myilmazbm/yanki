using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;

namespace Yanki.Data.Chat;

/// <summary>
/// The read cursor write (docs/protocol.md "Okundu"): one <c>UPDATE</c> of the caller's member row, joined to the
/// conversation for <c>last_seq</c>. The conversation is read through the row version (RCSI), so the statement
/// takes no lock on the conversation row and never waits for a send; only the member row is locked.
/// </summary>
public sealed class SqlReadCursorWriter(SqlConnectionSource connections, TimeProvider timeProvider) : IReadCursorWriter
{
    // max(last_read_seq, min(@seq, last_seq)); last_read_at moves only with the cursor. OUTPUT deleted/inserted
    // tells Advanced from Unchanged; no row means not a member (or no such conversation).
    private const string MarkReadSql = """
        SET NOCOUNT ON;

        UPDATE cm
           SET last_read_seq = v.target,
               last_read_at = CASE WHEN v.target > cm.last_read_seq THEN @now ELSE cm.last_read_at END
        OUTPUT deleted.last_read_seq, inserted.last_read_seq
          FROM dbo.conversation_members AS cm
          JOIN dbo.conversations AS c ON c.id = cm.conversation_id
         CROSS APPLY (SELECT CASE
                                 WHEN cm.last_read_seq >= CASE WHEN c.last_seq < @seq THEN c.last_seq ELSE @seq END
                                     THEN cm.last_read_seq
                                 ELSE CASE WHEN c.last_seq < @seq THEN c.last_seq ELSE @seq END
                             END AS target) AS v
         WHERE cm.conversation_id = @conversation_id AND cm.user_id = @user_id;
        """;

    /// <inheritdoc />
    public Task<MarkReadResult> MarkReadAsync(Guid conversationId, Guid userId, long seq, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            MarkReadSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                ChatSql.AddInt64(command, "@seq", Math.Max(seq, 0));
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    return new MarkReadResult(MarkReadStatus.NotMember, 0);
                }

                long before = reader.GetInt64(0);
                long after = reader.GetInt64(1);
                return new MarkReadResult(after > before ? MarkReadStatus.Advanced : MarkReadStatus.Unchanged, after);
            },
            cancellationToken);
    }
}
