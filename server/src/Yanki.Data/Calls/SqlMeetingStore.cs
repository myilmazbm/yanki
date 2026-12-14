using Microsoft.Data.SqlClient;
using Yanki.Data.Chat;

namespace Yanki.Data.Calls;

/// <summary>
/// M5 (m5-meetings; T9, P4, P19): the three reads the meeting routes and the membership step need and the call store does
/// not have. Each is one statement on the call tables (and, for P19, a membership probe); none writes, none opens a
/// transaction. Writes go through <see cref="CallTransitions"/> like every other call change.
/// </summary>
/// <remarks>
/// What may be logged about these reads: nothing here logs. A link secret is returned to the caller only, which compares
/// it in constant time and never logs it.
/// </remarks>
public sealed class SqlMeetingStore(SqlConnectionSource connections)
{
    /// <summary>A link meeting's secret: only a call without a conversation that has one (a primary key seek).</summary>
    internal const string LinkSecretSql =
        "SELECT link_secret FROM dbo.calls WHERE id = @id AND conversation_id IS NULL AND link_secret IS NOT NULL;";

    /// <summary>The call a starter's request made (<c>UX_calls_start_request</c>).</summary>
    internal const string StartedSql =
        "SELECT id FROM dbo.calls WHERE started_by = @by AND start_request_id IS NOT NULL AND start_request_id = @request;";

    /// <summary>
    /// P19: the conversation's live call (<c>UX_calls_live_conversation</c>: its whole filter written out) and, of the
    /// people named, those whose row in it rings or is seated and who are not members of the conversation now.
    /// </summary>
    internal const string LeaversSql =
        """
        SELECT c.id, p.user_id
        FROM dbo.calls AS c
        JOIN dbo.call_participants AS p ON p.call_id = c.id AND p.state IN (1, 2)
        JOIN OPENJSON(@users) WITH (u uniqueidentifier '$') AS j ON j.u = p.user_id
        WHERE c.conversation_id IS NOT NULL AND c.conversation_id = @conversation AND c.state < 2
          AND NOT EXISTS (SELECT 1 FROM dbo.conversation_members AS m WHERE m.conversation_id = @conversation AND m.user_id = p.user_id);
        """;

    /// <summary>
    /// The stored secret of the link meeting <paramref name="callId"/>; null when there is no such call, the call belongs
    /// to a conversation, or it has no secret. The same single seek whether the meeting exists or not.
    /// </summary>
    public Task<byte[]?> ReadLinkSecretAsync(Guid callId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            LinkSecretSql,
            command => ChatSql.AddGuid(command, "@id", callId),
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct) && !ChatSql.IsNull(reader, 0) ? (byte[])reader.GetValue(0) : null;
            },
            cancellationToken);

    /// <summary>The call <paramref name="userId"/>'s request <paramref name="requestId"/> started (a start or a link meeting), if any.</summary>
    public Task<Guid?> ReadStartedAsync(Guid userId, Guid requestId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            StartedSql,
            command =>
            {
                ChatSql.AddGuid(command, "@by", userId);
                ChatSql.AddGuid(command, "@request", requestId);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct) ? reader.GetGuid(0) : (Guid?)null;
            },
            cancellationToken);

    /// <summary>
    /// P19: the live call of <paramref name="conversationId"/> with the people of <paramref name="userIds"/> who ring or
    /// sit in it and are no longer members (re-added meanwhile: not listed). Null when the conversation has no live call
    /// or nobody of them is in it.
    /// </summary>
    public Task<CallLeavers?> ReadLeaversAsync(Guid conversationId, IReadOnlyList<Guid> userIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        return ChatSql.RunAsync(
            connections,
            LeaversSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation", conversationId);
                ChatSql.AddIdArray(command, "@users", userIds.Distinct());
            },
            static async (command, ct) =>
            {
                Guid call = Guid.Empty;
                var users = new List<Guid>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    call = reader.GetGuid(0);
                    users.Add(reader.GetGuid(1));
                }

                return users.Count == 0 ? null : new CallLeavers(call, users);
            },
            cancellationToken);
    }
}

/// <summary>P19: a conversation's live call and the people in it who stopped being members.</summary>
/// <param name="CallId">The live call (at most one per conversation).</param>
/// <param name="UserIds">The people to take out.</param>
public sealed record CallLeavers(Guid CallId, IReadOnlyList<Guid> UserIds)
{
    /// <summary>Counts only: no person.</summary>
    public override string ToString() => $"CallLeavers {{ CallId = {CallId}, Count = {UserIds.Count} }}";
}
