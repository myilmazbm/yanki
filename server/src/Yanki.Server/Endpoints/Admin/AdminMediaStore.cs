using System.Collections.Frozen;
using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Server.Endpoints.Admin;

/// <summary>One live call as the admin list reads it: never a title, a link secret or a seat's request or session.</summary>
/// <param name="Id">The call.</param>
/// <param name="ConversationId">Its conversation; null for a link meeting.</param>
/// <param name="Kind">Direct, group or meeting.</param>
/// <param name="State">Ringing or active.</param>
/// <param name="StartedAt">When it started (UTC).</param>
/// <param name="Node">The media node it is placed on; null before placement.</param>
/// <param name="Participants">Its participant rows; <c>RemovedBy</c> as the row holds it (written for a removed row).</param>
internal sealed record AdminLiveCall(
    Guid Id,
    Guid? ConversationId,
    CallKind Kind,
    CallState State,
    DateTime StartedAt,
    string? Node,
    IReadOnlyList<(Guid UserId, CallParticipantState State, CallParticipantRole Role, Guid? RemovedBy)> Participants);

/// <summary>One page of <see cref="AdminMediaStore.ReadLiveCallsAsync"/>.</summary>
/// <param name="Calls">At most the page's size, newest first.</param>
/// <param name="NextBefore">The last call of the page when there is a next one.</param>
internal sealed record AdminLiveCallPage(IReadOnlyList<AdminLiveCall> Calls, Guid? NextBefore);

/// <summary>
/// M5 (m5-admin-media): the SQL of the admin panel's media and push reads. Each read is one short batch on the call or
/// push tables, never a transaction; nothing here writes. A transient SQL failure is <see cref="DataUnavailableException"/>
/// (503), as in the other admin stores of this assembly (<c>AdminFileStore</c>).
/// </summary>
internal sealed class AdminMediaStore(SqlConnectionSource connections)
{
    // IX_calls_live_node (media_node) INCLUDE (media_room_id, version) WHERE state < 2 AND media_node IS NOT NULL: the
    // live calls per node (the filter's terms as literals, so the filtered index is used), then the seated rows of each
    // in the participants' key (call_id, user_id). The same reading of "seated" as the placement's (ReadNodeLoadsAsync).
    internal const string NodeCountsSql =
        """
        SELECT c.media_node, COUNT(DISTINCT c.id), COUNT(p.user_id)
        FROM dbo.calls AS c
        LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id AND p.state = 2
        WHERE c.state < 2 AND c.media_node IS NOT NULL
        GROUP BY c.media_node;
        """;

    // IX_calls_state (state) WHERE state < 2, whose key carries the clustered id: the page's ids are read from the index
    // alone, newest first (ids are sequential in SQL Server's order: their order is the calls' creation order). The index
    // is ordered by state first, so the TOP sorts the live entries (a few thousand at the plan's scale; ended calls are
    // never read). Then the page's calls and every participant row, by the clustered keys. One more call than the page
    // is read to know whether a next page exists. The outer state test drops a call that ended between the two reads.
    private const string LivePageColumns =
        """
        SELECT c.id, c.conversation_id, c.kind, c.state, c.started_at, c.media_node, p.user_id, p.state, p.role, p.removed_by
        FROM (SELECT TOP (@take) id FROM dbo.calls WHERE state < 2
        """;

    private const string LivePageTail =
        """
              ORDER BY id DESC) AS k
        JOIN dbo.calls AS c ON c.id = k.id
        LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id
        WHERE c.state < 2
        ORDER BY c.id DESC, p.user_id;
        """;

    internal const string LiveFirstPageSql = LivePageColumns + LivePageTail;

    internal const string LiveNextPageSql = LivePageColumns + " AND id < @before" + LivePageTail;

    // Two counts in one round trip: devices (written by the device registration, IDeviceRegistry) and stored web push
    // subscriptions. Each counts the rows of a narrow index; neither table holds more than a few rows per person.
    internal const string PushCountsSql =
        """
        SELECT COUNT_BIG(*) FROM dbo.devices;
        SELECT COUNT_BIG(*) FROM dbo.web_push_subscriptions;
        """;

    // Errors after which the same request can succeed: the chat path's set (ChatSql.IsTransient, internal to
    // Yanki.Data), as AdminFileStore keeps it. Class >= 20 (connection broken) counts too.
    private static readonly FrozenSet<int> TransientNumbers = new[]
    {
        -2, -1, 2, 53, 64, 121, 233, 258, 1205, 1222, 4060, 4221, 976, 978, 983, 3960, 8628, 8645, 8651,
        10053, 10054, 10060, 10928, 10929, 11001, 40143, 40197, 40501, 40613, 49918, 49919, 49920,
    }.ToFrozenSet();

    /// <summary>Live calls and seated participants per media node, over our records (a node without a live call is absent).</summary>
    public Task<IReadOnlyDictionary<string, (int Rooms, int Participants)>> ReadNodeCountsAsync(CancellationToken cancellationToken) =>
        RunAsync<IReadOnlyDictionary<string, (int Rooms, int Participants)>>(
            async ct =>
            {
                await using SqlConnection connection = await connections.OpenAsync(ct).ConfigureAwait(false);
                await using var command = new SqlCommand(NodeCountsSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var counts = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    counts[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2));
                }

                return counts;
            },
            cancellationToken);

    /// <summary>
    /// One page of the live calls, newest first: at most <paramref name="max"/> calls before <paramref name="before"/>
    /// (null: from the newest), each with every participant row.
    /// </summary>
    public Task<AdminLiveCallPage> ReadLiveCallsAsync(Guid? before, int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        return RunAsync(
            async ct =>
            {
                await using SqlConnection connection = await connections.OpenAsync(ct).ConfigureAwait(false);
                await using var command = new SqlCommand(before is null ? LiveFirstPageSql : LiveNextPageSql, connection)
                {
                    CommandTimeout = connections.CommandTimeoutSeconds,
                };
                command.Parameters.Add("@take", SqlDbType.Int).Value = max + 1;
                if (before is { } id)
                {
                    command.Parameters.Add("@before", SqlDbType.UniqueIdentifier).Value = id;
                }

                var calls = new List<AdminLiveCall>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                AdminLiveCall? current = null;
                List<(Guid, CallParticipantState, CallParticipantRole, Guid?)>? rows = null;
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    Guid callId = reader.GetGuid(0);
                    if (current is null || current.Id != callId)
                    {
                        rows = [];
                        current = new AdminLiveCall(
                            callId,
                            IsNull(reader, 1) ? null : reader.GetGuid(1),
                            (CallKind)reader.GetByte(2),
                            (CallState)reader.GetByte(3),
                            DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
                            IsNull(reader, 5) ? null : reader.GetString(5),
                            rows);
                        calls.Add(current);
                    }

                    if (!IsNull(reader, 6))
                    {
                        rows!.Add((
                            reader.GetGuid(6),
                            (CallParticipantState)reader.GetByte(7),
                            IsNull(reader, 8) ? CallParticipantRole.Participant : (CallParticipantRole)reader.GetByte(8),
                            IsNull(reader, 9) ? null : reader.GetGuid(9)));
                    }
                }

                return calls.Count > max
                    ? new AdminLiveCallPage(calls.GetRange(0, max), calls[max - 1].Id)
                    : new AdminLiveCallPage(calls, null);
            },
            cancellationToken);
    }

    /// <summary>Registered devices and stored web push subscriptions.</summary>
    public Task<(long Devices, long Subscriptions)> ReadPushCountsAsync(CancellationToken cancellationToken) =>
        RunAsync(
            async ct =>
            {
                await using SqlConnection connection = await connections.OpenAsync(ct).ConfigureAwait(false);
                await using var command = new SqlCommand(PushCountsSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                long devices = await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetInt64(0) : 0;
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                long subscriptions = await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetInt64(0) : 0;
                return (devices, subscriptions);
            },
            cancellationToken);

    private static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        try
        {
            return await body(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested && IsTransient(ex))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
        catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested && ex is not ObjectDisposedException)
        {
            // Pool exhaustion ("Timeout expired … obtaining a connection from the pool") is raised this way.
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
    }

    // The rows are read whole (the default behaviour, not SequentialAccess): a null test of a column in the current row
    // does no I/O, so it is not awaited (as ChatSql.IsNull).
    private static bool IsNull(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal);

    private static bool IsTransient(SqlException exception)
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
}
