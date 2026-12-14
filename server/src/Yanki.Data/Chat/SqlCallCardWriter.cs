using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Yanki.Core.Calls;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Core.Ids;
using Yanki.Data.Modeling;

namespace Yanki.Data.Chat;

/// <summary>
/// M5 (T10, P12, P15; m5-calls-jobs): the call card's own write entry. One batch writes the one message of kind
/// <see cref="MessageKind.Call"/> that a conversation keeps of an ended call: sender the person who started the call, no
/// body, the card in <c>metadata</c> (<see cref="CallCardForm"/>), the next <c>seq</c> of the conversation. It needs no
/// proof of membership (the starter may have left the conversation meanwhile) and writes at most once per call.
/// </summary>
/// <remarks>
/// <para><b>Once per call.</b> The call row remembers its card (<c>calls.card_message_id</c>), and the batch records it in
/// the same transaction as the message: a second writer (a repeated end, two nodes, the recovery) finds it recorded and
/// writes nothing, before or after taking the conversation's lock. The message's <c>client_msg_id</c> is the key derived
/// from the starter and the call (<see cref="KeyFor"/>, docs/protocol.md "Arama kartı"); should the starter's own client
/// have used that key for a message of its own first, the card takes a fresh id from the process's UUIDv7 source instead
/// (the call row, not the key, is what makes the card single).</para>
/// <para><b>Who may get a card.</b> Only a call that ended, belongs to this conversation and was started by this sender
/// (read from the call row in the batch itself): nothing but a call of that conversation can put a card into it.</para>
/// <para><b>What it does not do.</b> It moves nobody's read cursor and no mention counter, not even the sender's (P12): no
/// <c>conversation_members</c> row is touched. It does not check the archive (the card records a call that started
/// before; the archive refuses people's writes, not this record of the server's).</para>
/// <para><b>Lock order</b>: <c>conversations</c> (the seq), then <c>calls</c> (the card's id): calls last. No table
/// variable, no temporary table, no <c>OUTPUT … INTO</c>. The batch runs once per ended call, never on the send path.</para>
/// </remarks>
public sealed class SqlCallCardWriter(SqlConnectionSource connections, UuidV7 ids, TimeProvider timeProvider)
{
    // The domain of the derived key (part of the hash input, so no other derivation can produce the same key).
    private static readonly byte[] KeyDomain = "yanki.call-card.v1"u8.ToArray();

    private static readonly string WriteSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;

        DECLARE @status tinyint, @seq bigint, @members_rev bigint, @eligible bit, @recorded binary(16);
        DECLARE @key uniqueidentifier = @derived_key;

        -- The call as committed: ended, of this conversation, started by this sender; and whether its card is recorded.
        SELECT @eligible = CASE WHEN c.state = 2 AND c.conversation_id = @conversation_id AND c.started_by = @sender_id
                                THEN 1 ELSE 0 END,
               @recorded = c.card_message_id
        FROM dbo.calls AS c
        WHERE c.id = @call_id;

        IF @eligible IS NULL OR @eligible = 0
        BEGIN
            SET @status = 2;
        END
        ELSE IF @recorded IS NOT NULL
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            IF EXISTS (SELECT 1 FROM dbo.messages AS k WHERE k.sender_id = @sender_id AND k.client_msg_id = @key)
            BEGIN
                SET @key = @fallback_key;
            END;

            BEGIN TRANSACTION;

            UPDATE dbo.conversations
               SET @seq = last_seq = last_seq + 1,
                   @members_rev = members_rev,
                   last_message_at = @created_at,
                   updated_at = @created_at
             WHERE id = @conversation_id;

            IF @seq IS NULL
            BEGIN
                ROLLBACK TRANSACTION;
                SET @status = 3;
            END
            ELSE
            BEGIN
                UPDATE dbo.calls
                   SET card_message_id = @id
                 WHERE id = @call_id AND card_message_id IS NULL AND state = 2;

                IF @@ROWCOUNT = 0
                BEGIN
                    ROLLBACK TRANSACTION;
                    SELECT @status = 1, @seq = NULL;
                END
                ELSE
                BEGIN
                    INSERT INTO dbo.messages
                        (conversation_id, seq, id, sender_id, kind, parent_id, body, metadata,
                         client_msg_id, rev, edited_at, deleted_at, created_at)
                    VALUES
                        (@conversation_id, @seq, @id, @sender_id, 3, NULL, NULL, @metadata,
                         @key, NULL, NULL, NULL, @created_at);

                    COMMIT TRANSACTION;
                    SET @status = 0;
                END;
            END;
        END;

        SELECT @status, @members_rev, (SELECT r.card_message_id FROM dbo.calls AS r WHERE r.id = @call_id), {ChatSql.MessageColumns}
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN dbo.messages AS m
          ON @status = 0 AND m.conversation_id = @conversation_id AND m.seq = @seq
        {ChatSql.ThreadJoin};
        """;

    /// <summary>
    /// The card's key: a version-8 UUID made from the SHA-256 of a fixed domain, the starter's id and the call's id. The
    /// same call always gives the same key; nothing but this derivation makes it.
    /// </summary>
    public static Guid KeyFor(Guid starterId, Guid callId)
    {
        Span<byte> input = stackalloc byte[KeyDomain.Length + 32];
        KeyDomain.CopyTo(input);
        starterId.TryWriteBytes(input[KeyDomain.Length..], bigEndian: true, out _);
        callId.TryWriteBytes(input[(KeyDomain.Length + 16)..], bigEndian: true, out _);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        Span<byte> bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>Writes the card of <paramref name="callId"/> into <paramref name="conversationId"/>, at most once per call.</summary>
    /// <param name="conversationId">The call's conversation.</param>
    /// <param name="starterId">The person who started the call: the card's sender.</param>
    /// <param name="callId">The ended call.</param>
    /// <param name="card">The card (<see cref="CallCardForm.Encode"/> makes the stored text).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="Core.Data.DataUnavailableException">A transient SQL failure (nothing written).</exception>
    public Task<CallCardWriteResult> WriteAsync(Guid conversationId, Guid starterId, Guid callId, CallCardRecord card, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.CallId != callId)
        {
            throw new ArgumentException("The card is not the call's.", nameof(card));
        }

        string metadata = CallCardForm.Encode(card);
        Guid id = ids.Next();
        Guid fallback = ids.Next();
        DateTime createdAt = SqlTime.UtcNow(timeProvider);
        return ChatSql.RunAsync(
            connections,
            WriteSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@sender_id", starterId);
                ChatSql.AddGuid(command, "@call_id", callId);
                ChatSql.AddGuid(command, "@derived_key", KeyFor(starterId, callId));
                ChatSql.AddGuid(command, "@fallback_key", fallback);
                MessageIdStorage.AddParameter(command, "@id", id);
                command.Parameters.Add("@metadata", SqlDbType.NVarChar, -1).Value = metadata;
                SqlTime.AddTimestamp(command, "@created_at", createdAt);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The call card batch returned no result row.");
                }

                var status = (CallCardWriteStatus)reader.GetByte(0);
                long membersRev = ChatSql.GetInt64OrZero(reader, 1);
                Guid? recorded = ChatSql.IsNull(reader, 2) ? null : MessageIdStorage.Read(reader, 2);
                ChatMessageRecord? message = status == CallCardWriteStatus.Written ? ChatSql.ReadMessage(reader, 3) : null;
                return new CallCardWriteResult(status, message, membersRev, recorded);
            },
            cancellationToken);
    }
}

/// <summary>What <see cref="SqlCallCardWriter.WriteAsync"/> did.</summary>
public enum CallCardWriteStatus
{
    /// <summary>The card was written now (<see cref="CallCardWriteResult.Message"/> is it).</summary>
    Written = 0,

    /// <summary>The call's card was recorded before (another writer, or an earlier attempt): nothing written.</summary>
    AlreadyRecorded = 1,

    /// <summary>No such call, or it has not ended, or it is not of this conversation and starter: nothing written.</summary>
    NotEligible = 2,

    /// <summary>The conversation does not exist: nothing written.</summary>
    NoConversation = 3,
}

/// <summary>The result of a card write.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Message">The written card (status written), for the live frame.</param>
/// <param name="MembersRev"><c>members_rev</c> read in the same statement as the seq (status written), for the event.</param>
/// <param name="RecordedMessageId">The call's <c>card_message_id</c> after the batch (null: none recorded).</param>
public sealed record CallCardWriteResult(CallCardWriteStatus Status, ChatMessageRecord? Message, long MembersRev, Guid? RecordedMessageId);
