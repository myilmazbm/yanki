using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Push;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Push.Sender;

namespace Yanki.Push.Notification;

/// <summary>What a push's notification shows (docs/protocol.md "Bildirimin içeriği (T15 d)").</summary>
/// <param name="Type">The conversation's type.</param>
/// <param name="Title">A group's or channel's title; null for a DM, an untitled group and a team's General channel.</param>
/// <param name="SenderName">The message's sender or the caller.</param>
/// <param name="Text">The message's text, cut to <see cref="PushContract.MaxNotificationTextLength"/>; null for a call, a deleted message and a file without caption.</param>
/// <param name="AttachmentCount">The message's files.</param>
/// <param name="MentionNames">
/// M5 (P38 b): the display names of the people <paramref name="Text"/> mentions, in the message's list order: an id of the
/// stored mention list whose canonical token is in the returned text and that the directory knows; null when there is
/// none (and always when there is no text).
/// </param>
public sealed record PushNotificationContent(
    ConversationType Type,
    string? Title,
    string? SenderName,
    string? Text,
    int AttachmentCount,
    IReadOnlyList<PushMentionName>? MentionNames = null)
{
    /// <summary>The type only: the rest is personal data.</summary>
    public override string ToString() => $"PushNotificationContent {{ Type = {Type} }}";
}

/// <summary>M5 (P38 b): a mentioned person's id and display name, as the directory resolves it.</summary>
/// <param name="UserId">The person.</param>
/// <param name="DisplayName">Their display name.</param>
public sealed record PushMentionName(Guid UserId, string DisplayName)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"PushMentionName {{ UserId = {UserId} }}";
}

/// <summary>
/// M5 (T15 d): the read behind <c>POST /api/v1/push/notification</c>, made with the session of the browser that got the
/// push. One statement under RCSI. The conversation must be the caller's (a membership), the message one they can see
/// (at or after their visibility frontier), the call one of that conversation; anything else is null (the endpoint's
/// 404, the same answer as a thing that does not exist).
/// </summary>
public sealed class PushNotificationReader(SqlConnectionSource connections)
{
    private const string ConversationColumns = """
        c.type,
        CASE WHEN c.type = 0 THEN NULL
             WHEN c.type = 2 AND EXISTS (SELECT 1 FROM dbo.teams AS t WHERE t.general_conversation_id = c.id) THEN NULL
             ELSE c.title END
        """;

    // The mentioned names (P38 b) in the same statement as the text, under the same condition: one clustered seek on users
    // per id of the stored list (at most 20, docs/data-model.md "Mention listesi"), in the list's order. The directory's
    // rule (docs/protocol.md "Kullanıcı dizini"): every signed-in person resolves every existing user row (inactive users,
    // bots and tombstones alike), so the join on users is the whole visibility check; an id without a row has no name.
    // The caller keeps only the ids whose token is in the text it returns.
    private const string MessageSql = $"""
        SET NOCOUNT ON;
        SELECT {ConversationColumns}, u.display_name,
               CASE WHEN m.deleted_at IS NULL AND m.kind IN (0, 2) THEN m.body END,
               CASE WHEN m.deleted_at IS NULL AND m.kind = 2
                    THEN (SELECT COUNT(*) FROM dbo.attachments AS a WHERE a.message_id IS NOT NULL AND a.message_id = m.id) ELSE 0 END,
               CASE WHEN m.deleted_at IS NULL AND m.kind IN (0, 2) AND DATALENGTH(m.mentions) >= 17
                    THEN (SELECT mu.id AS i, mu.display_name AS n
                          FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9),
                                       (10), (11), (12), (13), (14), (15), (16), (17), (18), (19)) AS p (i)
                          JOIN dbo.users AS mu ON mu.id = CAST(SUBSTRING(m.mentions, 2 + 16 * p.i, 16) AS uniqueidentifier)
                          WHERE DATALENGTH(m.mentions) >= 17 + 16 * p.i
                          ORDER BY p.i
                          FOR JSON PATH) END
        FROM dbo.conversations AS c
        JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user
        JOIN dbo.messages AS m ON m.id = @message AND m.conversation_id = c.id AND m.seq >= cm.visible_from_seq
        LEFT JOIN dbo.users AS u ON u.id = m.sender_id
        WHERE c.id = @conversation;
        """;

    private const string CallSql = $"""
        SET NOCOUNT ON;
        SELECT {ConversationColumns}, u.display_name, CAST(NULL AS nvarchar(1)), 0, CAST(NULL AS nvarchar(1))
        FROM dbo.conversations AS c
        JOIN dbo.conversation_members AS cm ON cm.conversation_id = c.id AND cm.user_id = @user
        JOIN dbo.calls AS k ON k.id = @call AND k.conversation_id = c.id
        LEFT JOIN dbo.users AS u ON u.id = k.started_by
        WHERE c.id = @conversation;
        """;

    /// <summary>The notification's content, or null when the caller may not see it.</summary>
    public async Task<PushNotificationContent?> ReadAsync(
        Guid userId, PushPayloadKind kind, Guid conversationId, Guid? messageId, Guid? callId, CancellationToken cancellationToken)
    {
        bool isCall = kind != PushPayloadKind.Message;
        if ((isCall ? callId : messageId) is not { } itemId)
        {
            return null;
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(isCall ? CallSql : MessageSql, connection) { CommandTimeout = 15 };
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = conversationId;
        if (isCall)
        {
            command.Parameters.Add("@call", SqlDbType.UniqueIdentifier).Value = itemId;
        }
        else
        {
            command.Parameters.Add("@message", SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(itemId);
        }

        await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        string? text = await reader.IsDBNullAsync(3, cancellationToken) ? null : Cut(reader.GetString(3));
        text = string.IsNullOrEmpty(text) ? null : text;
        string? names = !isCall && text is not null && !await reader.IsDBNullAsync(5, cancellationToken) ? reader.GetString(5) : null;
        return new PushNotificationContent(
            (ConversationType)reader.GetByte(0),
            await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1),
            await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2),
            text,
            reader.GetInt32(4),
            names is null ? null : MentionedIn(text!, names));
    }

    /// <summary>
    /// The names of <paramref name="json"/> (the statement's <c>[{"i": id, "n": name}]</c>, list order) whose canonical
    /// token <c>&lt;@id&gt;</c> is in <paramref name="text"/>, the text the answer returns; null when none is.
    /// </summary>
    internal static IReadOnlyList<PushMentionName>? MentionedIn(string text, string json)
    {
        List<PushMentionName>? names = null;
        using JsonDocument document = JsonDocument.Parse(json);
        foreach (JsonElement row in document.RootElement.EnumerateArray())
        {
            Guid id = row.GetProperty("i").GetGuid();
            if (row.TryGetProperty("n", out JsonElement name)
                && name.GetString() is { } displayName
                && text.Contains($"<@{id:D}>", StringComparison.Ordinal))
            {
                (names ??= []).Add(new PushMentionName(id, displayName));
            }
        }

        return names;
    }

    /// <summary>At most <see cref="PushContract.MaxNotificationTextLength"/> UTF-16 units, never cut inside a surrogate pair.</summary>
    internal static string Cut(string text)
    {
        int max = PushContract.MaxNotificationTextLength;
        if (text.Length <= max)
        {
            return text;
        }

        int length = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..length];
    }
}
