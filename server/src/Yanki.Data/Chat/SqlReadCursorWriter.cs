using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;

namespace Yanki.Data.Chat;

/// <summary>
/// The read cursor write (docs/protocol.md "Okundu"; M3 "Mention ve sayaçlar", P2): one <c>UPDATE</c> of the caller's
/// member row, joined to the conversation for <c>last_seq</c>. The conversation is read through the row version (RCSI),
/// so the batch takes no lock on the conversation row and never waits for a send; only the member row is locked.
/// </summary>
/// <remarks>
/// The mention counter's reset is decided after the member row is held (P2): the cursor statement reads the counter into
/// a variable; only when it is not zero does a second statement of the same transaction read the committed
/// <c>last_seq</c> and set the counter to 0 when the cursor reached it. A send that mentions the member either waits for
/// the member row (it raises the counter after the reset) or committed before (its seq is the <c>last_seq</c> the second
/// statement reads, so no reset). In the usual case, a counter of 0, the batch runs one statement. No table variable.
/// </remarks>
public sealed class SqlReadCursorWriter(SqlConnectionSource connections, TimeProvider timeProvider) : IReadCursorWriter
{
    // max(last_read_seq, min(@seq, last_seq)); last_read_at moves only with the cursor. The variables tell Advanced from
    // Unchanged; no row (@after NULL) means not a member (or no such conversation).
    private const string MarkReadSql = """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @before bigint, @after bigint, @mentions int;

        BEGIN TRANSACTION;

        UPDATE cm
           SET @before = cm.last_read_seq,
               @mentions = cm.mention_count,
               @after = last_read_seq = v.target,
               last_read_at = CASE WHEN v.target > cm.last_read_seq THEN @now ELSE cm.last_read_at END
          FROM dbo.conversation_members AS cm
          JOIN dbo.conversations AS c ON c.id = cm.conversation_id
         CROSS APPLY (SELECT CASE
                                 WHEN cm.last_read_seq >= CASE WHEN c.last_seq < @seq THEN c.last_seq ELSE @seq END
                                     THEN cm.last_read_seq
                                 ELSE CASE WHEN c.last_seq < @seq THEN c.last_seq ELSE @seq END
                             END AS target) AS v
         WHERE cm.conversation_id = @conversation_id AND cm.user_id = @user_id;

        IF @mentions > 0
        BEGIN
            UPDATE dbo.conversation_members
               SET mention_count = 0
             WHERE conversation_id = @conversation_id AND user_id = @user_id
               AND last_read_seq >= (SELECT c.last_seq FROM dbo.conversations AS c WHERE c.id = @conversation_id);
        END;

        COMMIT TRANSACTION;

        SELECT @before, @after;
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
                if (!await reader.ReadAsync(ct) || ChatSql.IsNull(reader, 1))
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
