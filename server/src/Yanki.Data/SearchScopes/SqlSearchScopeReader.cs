using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Search;
using Yanki.Data.Chat;

namespace Yanki.Data.SearchScopes;

/// <summary>
/// The search authorization read (T10, P10, P18 f; docs/protocol.md "Arama (M3)"), made for every query and every page:
/// one statement over the member index on <c>user_id</c> (the index <c>/sync</c> reads; it includes
/// <c>visible_from_seq</c>) and one clustered seek per membership for <c>last_seq</c>, so membership, frontier and
/// <c>last_seq</c> come from one RCSI snapshot. Nothing is cached and no <c>messages</c> row is read.
/// </summary>
/// <remarks>
/// <para>Without <c>in</c> the statement takes at most <c>maxScopes + 1</c> memberships: more than <c>maxScopes</c> of them
/// is P10's 422 whatever their visibility (the limit counts memberships), and the read stops there. A scope with
/// nothing visible (<c>last_seq &lt; visible_from_seq</c>: joined without history and nothing sent since) is left out.</para>
/// <para>The access path is pinned (P20 (fu), docs/data-model.md "Erişim yolları"): a seek on the member index and a
/// nested-loop clustered seek per membership, whoever compiles the plan. Left to the optimizer, a plan compiled for a
/// caller with thousands of memberships merge-joined a scan of all of <c>conversations</c> and served it to everyone
/// (45 ms and 10,668 reads per call at 511,835 conversations); pinned, the cost follows the caller's own memberships.</para>
/// </remarks>
public sealed class SqlSearchScopeReader(SqlConnectionSource connections) : ISearchScopeReader
{
    private const string AllSql = """
        SET NOCOUNT ON;
        SELECT TOP (@take) cm.conversation_id, cm.visible_from_seq, c.last_seq
        FROM dbo.conversation_members AS cm WITH (FORCESEEK)
        INNER LOOP JOIN dbo.conversations AS c WITH (FORCESEEK) ON c.id = cm.conversation_id
        WHERE cm.user_id = @user_id;
        """;

    private const string OneSql = """
        SET NOCOUNT ON;
        SELECT cm.conversation_id, cm.visible_from_seq, c.last_seq
        FROM dbo.conversation_members AS cm
        JOIN dbo.conversations AS c ON c.id = cm.conversation_id
        WHERE cm.conversation_id = @conversation_id AND cm.user_id = @user_id;
        """;

    /// <inheritdoc />
    public Task<SearchScopeRead> ReadScopesAsync(Guid userId, Guid? conversationId, int maxScopes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxScopes);

        return ChatSql.RunAsync(
            connections,
            conversationId is null ? AllSql : OneSql,
            command =>
            {
                ChatSql.AddGuid(command, "@user_id", userId);
                if (conversationId is { } id)
                {
                    ChatSql.AddGuid(command, "@conversation_id", id);
                }
                else
                {
                    ChatSql.AddInt32(command, "@take", maxScopes + 1);
                }
            },
            async (command, ct) =>
            {
                var scopes = new List<SearchScope>();
                int memberships = 0;
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult | CommandBehavior.SequentialAccess, ct);
                while (await reader.ReadAsync(ct))
                {
                    memberships++;
                    if (memberships > maxScopes)
                    {
                        return new SearchScopeRead([], IsMember: true, TooMany: true);
                    }

                    Guid conversation = reader.GetGuid(0);
                    long visibleFrom = reader.GetInt64(1);
                    long lastSeq = reader.GetInt64(2);
                    if (lastSeq >= visibleFrom)
                    {
                        scopes.Add(new SearchScope(conversation, visibleFrom, lastSeq));
                    }
                }

                return conversationId is not null && memberships == 0
                    ? new SearchScopeRead([], IsMember: false, TooMany: false)
                    : new SearchScopeRead(scopes, IsMember: true, TooMany: false);
            },
            cancellationToken);
    }
}
