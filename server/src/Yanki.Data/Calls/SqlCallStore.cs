using System.Buffers;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Data.Chat;
using Yanki.Data.Configurations;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Calls;

/// <summary>
/// <see cref="ICallStore"/> and <see cref="ICallAccessStore"/> over raw ADO.NET (M5, m5-calls; docs/data-model.md
/// "Aramalar (M5)"). Every member is one batch; the writes are one short transaction on the call tables only, in the
/// order <c>calls</c>, then <c>call_participants</c> (calls come last in the lock order of the brief: no batch here locks
/// a conversation, a member or a message row; a membership is only read, under read committed). No transaction is held
/// across anything outside SQL: the callers decide, write, commit, then call the media side.
/// </summary>
/// <remarks>
/// A transient failure surfaces as <c>DataUnavailableException</c> (<see cref="ChatSql.RunAsync{T}(SqlConnectionSource, string, Action{SqlCommand}, Func{SqlCommand, CancellationToken, Task{T}}, CancellationToken)"/>).
/// Participant changes travel as one JSON array parameter read with <c>OPENJSON</c> (no table type, no table variable,
/// no temporary table). What is logged here: nothing (the callers log ids and outcomes).
/// </remarks>
public sealed class SqlCallStore(SqlConnectionSource connections, TimeProvider time) : ICallStore, ICallAccessStore
{
    // ---------------------------------------------------------------------------------------------------------------
    // SQL
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The columns of a snapshot row: the call (0–16), then one participant (17–25; NULL when the call has none).</summary>
    private const string SnapshotColumns =
        "c.id, c.conversation_id, c.kind, c.state, c.outcome, c.version, c.started_by, c.started_at, c.answered_at, c.ended_at, " +
        "c.ring_deadline, c.webinar, c.title, c.link_secret, c.media_node, c.media_room_id, c.card_message_id, " +
        "p.user_id, p.state, p.role, p.seat_request_id, p.seat_session_id, p.media_session_id, p.joined_at, p.removed_by, p.media_gone_at";

    /// <summary>Who may see call <c>c</c>: a member of its conversation, or a person with a row in a link meeting (<c>@actor</c>).</summary>
    private const string VisibleToActor =
        "((c.conversation_id IS NULL AND EXISTS (SELECT 1 FROM dbo.call_participants AS v WHERE v.call_id = c.id AND v.user_id = @actor)) " +
        "OR (c.conversation_id IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.conversation_members AS vm WHERE vm.conversation_id = c.conversation_id AND vm.user_id = @actor)))";

    /// <summary>The call with every participant row.</summary>
    internal const string ReadSql =
        "SELECT " + SnapshotColumns + " FROM dbo.calls AS c LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id WHERE c.id = @id;";

    /// <summary>The call with every participant row, only when <c>@actor</c> may see it.</summary>
    internal const string ReadVisibleSql =
        "SELECT " + SnapshotColumns + " FROM dbo.calls AS c LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id " +
        "WHERE c.id = @id AND " + VisibleToActor + ";";

    /// <summary>
    /// The insert of a call and its first rows (the starter seated; the rung people ringing). With <c>@check</c> the
    /// starter's membership is proven by the insert's own predicate; result 3 when it does not hold. Result 0, then the
    /// snapshot. A lost unique index (one live call per conversation, the starter's request id) raises 2601.
    /// </summary>
    internal const string CreateSql =
        """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        BEGIN TRANSACTION;

        INSERT INTO dbo.calls (id, conversation_id, kind, state, started_by, room_name, started_at, answered_at,
                               participant_count, version, ring_deadline, outcome, start_request_id, webinar, link_secret, title)
        SELECT @id, @conversation, @kind, @state, @by, @room, @now, @answered, 1, 1, @ring_deadline, 0, @request, @webinar,
               @secret, @title
        WHERE @check = 0 OR @conversation IS NULL
           OR EXISTS (SELECT 1 FROM dbo.conversation_members AS m WHERE m.conversation_id = @conversation AND m.user_id = @by);

        IF @@ROWCOUNT = 0
        BEGIN
            ROLLBACK;
            SELECT CAST(3 AS tinyint);
            RETURN;
        END;

        INSERT INTO dbo.call_participants (call_id, user_id, state, invited_at, joined_at, role, seat_request_id, seat_session_id)
        SELECT @id, @by, 2, @now, @now, @role, @request, @session
        UNION ALL
        SELECT @id, j.u, 1, @now, NULL, 0, NULL, NULL
        FROM OPENJSON(@ring) WITH (u uniqueidentifier '$') AS j
        WHERE j.u <> @by;

        COMMIT;
        SELECT CAST(0 AS tinyint);
        """ + "\n" + ReadSql;

    /// <summary>The call this starter's request made, and the conversation's live call (after a lost insert).</summary>
    internal const string FindAfterConflictSql =
        """
        SELECT id FROM dbo.calls WHERE started_by = @by AND start_request_id IS NOT NULL AND start_request_id = @request;
        SELECT id FROM dbo.calls WHERE conversation_id IS NOT NULL AND conversation_id = @conversation AND state < 2;
        """;

    /// <summary>
    /// The guarded transition. Result 0: written (then the snapshot after); 1: lost on the version or the placement
    /// (then the call as found); 2: the version and placement held but <c>@actor</c> may not see the call (nothing written).
    /// </summary>
    internal const string ApplySql =
        """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @result tinyint = 0;
        BEGIN TRANSACTION;

        UPDATE c
        SET state = @state,
            outcome = @outcome,
            version = c.version + 1,
            ring_deadline = @ring_deadline,
            answered_at = COALESCE(c.answered_at, @answered),
            ended_at = CASE WHEN @state = 2 THEN COALESCE(c.ended_at, @now) ELSE c.ended_at END,
            participant_count = CASE WHEN @peak > c.participant_count THEN @peak ELSE c.participant_count END
        FROM dbo.calls AS c
        WHERE c.id = @id AND c.version = @version
          AND c.media_node IS NOT DISTINCT FROM @node AND c.media_room_id IS NOT DISTINCT FROM @room
          AND (@actor IS NULL OR
        """ + VisibleToActor + ");\n" +
        """
        IF @@ROWCOUNT = 0
        BEGIN
            ROLLBACK;
            SET @result = CASE WHEN @actor IS NOT NULL AND EXISTS (
                SELECT 1 FROM dbo.calls AS c
                WHERE c.id = @id AND c.version = @version
                  AND c.media_node IS NOT DISTINCT FROM @node AND c.media_room_id IS NOT DISTINCT FROM @room) THEN 2 ELSE 1 END;
        END
        ELSE
        BEGIN
            UPDATE p
            SET state = j.t,
                role = j.r,
                seat_request_id = j.q,
                seat_session_id = j.s,
                media_session_id = j.m,
                joined_at = CASE WHEN j.k = 1 THEN @now ELSE p.joined_at END,
                left_at = CASE WHEN p.state = 2 AND j.t <> 2 THEN @now ELSE p.left_at END,
                duration_seconds = CASE WHEN p.state = 2 AND p.joined_at IS NOT NULL AND (j.t <> 2 OR j.k = 1)
                                        THEN ISNULL(p.duration_seconds, 0) + DATEDIFF(second, p.joined_at, @now)
                                        ELSE p.duration_seconds END,
                removed_by = CASE WHEN j.t = 6 THEN j.b ELSE p.removed_by END,
                removed_at = CASE WHEN j.t = 6 AND p.state <> 6 THEN @now ELSE p.removed_at END,
                media_gone_at = j.g
            FROM dbo.call_participants AS p
            JOIN OPENJSON(@changes) WITH (u uniqueidentifier, f tinyint, t tinyint, r tinyint, q uniqueidentifier,
                                          s uniqueidentifier, m varchar(64), k bit, b uniqueidentifier, g datetime2(3)) AS j
              ON p.call_id = @id AND p.user_id = j.u
            WHERE j.f IS NOT NULL;

            INSERT INTO dbo.call_participants (call_id, user_id, state, invited_at, joined_at, role, seat_request_id,
                                               seat_session_id, media_session_id, removed_by, removed_at)
            SELECT @id, j.u, j.t, @now, CASE WHEN j.k = 1 THEN @now END, j.r, j.q, j.s, j.m,
                   CASE WHEN j.t = 6 THEN j.b END, CASE WHEN j.t = 6 THEN @now END
            FROM OPENJSON(@changes) WITH (u uniqueidentifier, f tinyint, t tinyint, r tinyint, q uniqueidentifier,
                                          s uniqueidentifier, m varchar(64), k bit, b uniqueidentifier) AS j
            WHERE j.f IS NULL;

            COMMIT;
        END;

        SELECT @result;
        """ + "\n" + ReadSql;

    /// <summary>
    /// The guarded placement (T6): only while the call lives and its node is the expected one; then the placement in force.
    /// A change of a placement that existed (the room made again, P29, or moved, T6) marks every seat of the call "media gone
    /// since" now (P46 as the special case of P48: everyone has to come to the new room, each gets the whole grace from the
    /// change, a second change starts it again) and stamps <c>calls.media_moved_at</c> (the last change, for the record); the
    /// first placement and the same placement written again change neither. One short transaction, <c>calls</c> then
    /// <c>call_participants</c>; the version is not raised (the participants' marks are invisible on the wire, and every
    /// guarded transition decided on the placement before loses on the placement and decides again).
    /// </summary>
    internal const string SetPlacementSql =
        """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @moved bit = 0;
        BEGIN TRANSACTION;

        UPDATE dbo.calls
        SET @moved = CASE WHEN media_node IS NULL OR (media_node = @node AND media_room_id = @room) THEN 0 ELSE 1 END,
            media_moved_at = CASE WHEN media_node IS NULL OR (media_node = @node AND media_room_id = @room) THEN media_moved_at ELSE @now END,
            media_node = @node, media_room_id = @room
        WHERE id = @id AND state < 2 AND media_node IS NOT DISTINCT FROM @expected;

        IF @moved = 1
            UPDATE dbo.call_participants SET media_gone_at = @now WHERE call_id = @id AND state = 2;

        COMMIT;
        SELECT state, media_node, media_room_id FROM dbo.calls WHERE id = @id;
        """;

    /// <summary>
    /// "My ringing and live calls" (T1 a, T11): the plan of docs/data-model.md, two index seeks per branch. The second
    /// branch carries the caller's own row when it is neither ringing nor seated (declined, missed, left, removed): the
    /// protocol leaves <c>seat</c> out only when there is no row, and a device that missed the hint learns from the list
    /// that its person declined or left elsewhere (client rule 6). A call whose room is not placed yet is in neither branch
    /// (P20: nothing announces a call before its placement; docs/protocol.md, the start's 503 row).
    /// </summary>
    internal const string LiveForUserSql =
        """
        SELECT c.id, c.conversation_id, c.kind, c.state, c.version, c.started_by, c.started_at, c.ring_deadline, c.webinar,
               p.state, p.role, p.seat_request_id
        FROM dbo.call_participants AS p JOIN dbo.calls AS c ON c.id = p.call_id
        WHERE p.user_id = @me AND p.state IN (1, 2) AND c.state < 2 AND c.media_node IS NOT NULL
        UNION ALL
        SELECT c.id, c.conversation_id, c.kind, c.state, c.version, c.started_by, c.started_at, c.ring_deadline, c.webinar,
               p2.state, p2.role, p2.seat_request_id
        FROM dbo.conversation_members AS m JOIN dbo.calls AS c ON c.conversation_id = m.conversation_id AND c.state < 2
        LEFT JOIN dbo.call_participants AS p2 ON p2.call_id = c.id AND p2.user_id = @me
        WHERE m.user_id = @me AND c.media_node IS NOT NULL AND (p2.state IS NULL OR p2.state NOT IN (1, 2));
        """;

    /// <summary>The column of <see cref="RingingPageSql"/> that holds the index row's deadline (after the snapshot's columns).</summary>
    private const int RingingKeyColumn = 26;

    /// <summary>
    /// The calls with a ringing row whose deadline is due, earliest deadline first: the index's whole filter as literals
    /// (IX_calls_ringing), then the due bound.
    /// </summary>
    internal const string RingingSql =
        "SELECT TOP (@max) id, ring_deadline, version FROM dbo.calls WHERE state < 2 AND ring_deadline IS NOT NULL AND ring_deadline <= @due ORDER BY ring_deadline;";

    /// <summary>
    /// One page of the calls with a ringing row (IX_calls_ringing, key (ring_deadline, id)), each call's columns and its
    /// ringing rows only. The cursor's bound is written as a range on the key's first column plus the tie on the id
    /// (<c>ring_deadline &gt;= @d AND (ring_deadline &gt; @d OR id &gt; @id)</c>), so a later page seeks to its start instead
    /// of scanning the index from its beginning. The LEFT JOIN keeps a call whose rows stopped ringing since its index row
    /// was read, so every call of the page comes back (the page's length decides whether it was the last). The cursor of
    /// the first page is (the smallest timestamp, empty). The index row's deadline comes back last (column 26): the cursor
    /// is built from it, not from the call row's, which may be read after the row stopped ringing.
    /// </summary>
    internal const string RingingPageSql =
        "SELECT " + SnapshotColumns + ", k.ring_deadline\n" +
        """
        FROM (SELECT TOP (@max) id, ring_deadline FROM dbo.calls
              WHERE state < 2 AND ring_deadline IS NOT NULL
                AND ring_deadline >= @after_deadline AND (ring_deadline > @after_deadline OR id > @after_id)
              ORDER BY ring_deadline, id) AS k
        JOIN dbo.calls AS c ON c.id = k.id
        LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id AND p.state = 1
        ORDER BY k.ring_deadline, k.id;
        """;

    /// <summary>The live calls of one node with their seated and removed rows (IX_calls_live_node, then the participants' key).</summary>
    internal const string OnNodeSql =
        """
        SELECT c.id, c.media_room_id, c.version, p.user_id, p.state, p.media_session_id, p.joined_at, p.seat_session_id,
               CASE WHEN p.state = 2 AND EXISTS (
                   SELECT 1 FROM dbo.sessions AS s
                   WHERE s.id = p.seat_session_id AND s.revoked_at IS NULL AND s.expires_at > @now) THEN 1 ELSE 0 END
        FROM dbo.calls AS c
        LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id AND p.state IN (2, 6)
        WHERE c.state < 2 AND c.media_node IS NOT NULL AND c.media_node = @node
        ORDER BY c.id;
        """;

    /// <summary>
    /// One page of every live call (IX_calls_state, key (state, id)): the calls after the cursor, then their rows with
    /// whether a seat's session still lives. The cursor of the first page is (-1, empty).
    /// </summary>
    internal const string LivePageSql =
        "SELECT " + SnapshotColumns + ",\n" +
        """
               CASE WHEN p.state = 2 AND NOT EXISTS (
                   SELECT 1 FROM dbo.sessions AS s
                   WHERE s.id = p.seat_session_id AND s.revoked_at IS NULL AND s.expires_at > @now) THEN 1 ELSE 0 END
        FROM (SELECT TOP (@max) id, state FROM dbo.calls
              WHERE state < 2 AND (state > @after_state OR (state = @after_state AND id > @after_id))
              ORDER BY state, id) AS k
        JOIN dbo.calls AS c ON c.id = k.id
        LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id
        ORDER BY k.state, k.id;
        """;

    /// <summary>Seated participants per media node over the live calls (T6).</summary>
    internal const string NodeLoadsSql =
        """
        SELECT c.media_node, COUNT(p.user_id)
        FROM dbo.calls AS c
        LEFT JOIN dbo.call_participants AS p ON p.call_id = c.id AND p.state = 2
        WHERE c.state < 2 AND c.media_node IS NOT NULL
        GROUP BY c.media_node;
        """;

    /// <summary>
    /// Ended calls of a conversation without a card (IX_calls_uncarded's whole filter). A call that never had a placement
    /// is among them until the card's writer records that it gets none (P20).
    /// </summary>
    internal const string UncardedSql =
        """
        SELECT TOP (@max) id FROM dbo.calls
        WHERE state = 2 AND card_message_id IS NULL AND conversation_id IS NOT NULL AND ended_at < @before
        ORDER BY ended_at;
        """;

    /// <summary>Records the card's message id once.</summary>
    internal const string SetCardSql =
        "SET NOCOUNT OFF; UPDATE dbo.calls SET card_message_id = @message WHERE id = @id AND card_message_id IS NULL;";

    /// <summary>
    /// A start's context: the conversation for a member (none: not a member or no conversation), the call the request
    /// made before, the conversation's live call, and the members to ring when a ring is allowed there.
    /// </summary>
    internal const string StartContextSql =
        """
        SET NOCOUNT ON;
        DECLARE @type tinyint, @archived bit, @count int;
        SELECT @type = c.type, @archived = c.archived,
               @count = COALESCE(c.member_count, (SELECT COUNT(*) FROM dbo.conversation_members AS x WHERE x.conversation_id = c.id))
        FROM dbo.conversations AS c
        JOIN dbo.conversation_members AS m ON m.conversation_id = c.id AND m.user_id = @user
        WHERE c.id = @conversation;

        SELECT @type, @archived, @count,
               (SELECT id FROM dbo.calls WHERE started_by = @user AND start_request_id IS NOT NULL AND start_request_id = @request),
               (SELECT id FROM dbo.calls WHERE conversation_id IS NOT NULL AND conversation_id = @conversation AND state < 2);

        IF @type = 0 OR (@type = 1 AND @count <= @ring_limit)
            SELECT user_id FROM dbo.conversation_members WHERE conversation_id = @conversation AND user_id <> @user;
        """;

    // ---------------------------------------------------------------------------------------------------------------
    // ICallStore
    // ---------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<CallCreateResult> CreateAsync(NewCall request, CancellationToken cancellationToken) =>
        await CreateCoreAsync(request, check: false, cancellationToken)
        ?? throw new InvalidOperationException("A call created without a membership check was refused.");

    /// <inheritdoc />
    public Task<CallSnapshot?> ReadAsync(Guid callId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ReadSql,
            command => ChatSql.AddGuid(command, "@id", callId),
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                return await ReadSnapshotAsync(reader, ct);
            },
            cancellationToken);

    /// <inheritdoc />
    public async Task<CallApplyResult> ApplyAsync(CallSnapshot basis, CallDecision decision, DateTime now, CancellationToken cancellationToken)
    {
        CallAccessApplyResult result = await ApplyCoreAsync(basis, decision, actor: null, now, cancellationToken);
        return new CallApplyResult(result.Applied, result.Call, result.Changes);
    }

    /// <inheritdoc />
    public Task<CallPlacement?> SetPlacementAsync(Guid callId, string? expectedNode, CallPlacement placement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(placement);
        if (!CallContract.IsMediaNodeName(placement.NodeName) || !CallContract.IsLiveKitId(placement.RoomId))
        {
            throw new ArgumentException("The placement is not a media node name and a LiveKit room id.", nameof(placement));
        }

        DateTime now = time.GetUtcNow().UtcDateTime;
        return ChatSql.RunAsync(
            connections,
            SetPlacementSql,
            command =>
            {
                ChatSql.AddGuid(command, "@id", callId);
                AddAscii(command, "@node", placement.NodeName, CallContract.MaxMediaNodeNameLength);
                AddAscii(command, "@room", placement.RoomId, CallContract.MaxLiveKitIdLength);
                AddAscii(command, "@expected", expectedNode, CallContract.MaxMediaNodeNameLength);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct) || reader.GetByte(0) >= (byte)CallState.Ended || ChatSql.IsNull(reader, 1) || ChatSql.IsNull(reader, 2))
                {
                    return null;
                }

                return new CallPlacement(reader.GetString(1), reader.GetString(2));
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LiveCallSummary>> ReadLiveCallsForUserAsync(Guid userId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            LiveForUserSql,
            command => ChatSql.AddGuid(command, "@me", userId),
            static async (command, ct) =>
            {
                var calls = new List<LiveCallSummary>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    calls.Add(new LiveCallSummary(
                        reader.GetGuid(0),
                        ChatSql.GetGuidOrNull(reader, 1),
                        (CallKind)reader.GetByte(2),
                        (CallState)reader.GetByte(3),
                        ChatSql.GetInt64OrZero(reader, 4),
                        reader.GetGuid(5),
                        ChatSql.ReadUtc(reader, 6),
                        ChatSql.ReadUtcOrNull(reader, 7),
                        !ChatSql.IsNull(reader, 8) && reader.GetBoolean(8),
                        ChatSql.IsNull(reader, 9) ? null : (CallParticipantState)reader.GetByte(9),
                        ChatSql.IsNull(reader, 10) ? null : (CallParticipantRole)reader.GetByte(10),
                        ChatSql.GetGuidOrNull(reader, 11)));
                }

                return (IReadOnlyList<LiveCallSummary>)Dedupe(calls);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<RingingCall>> ReadRingingAsync(DateTime dueBy, int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        return ChatSql.RunAsync(
            connections,
            RingingSql,
            command =>
            {
                ChatSql.AddInt32(command, "@max", max);
                AddTimestampOrNull(command, "@due", dueBy);
            },
            static async (command, ct) =>
            {
                var calls = new List<RingingCall>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    calls.Add(new RingingCall(reader.GetGuid(0), ChatSql.ReadUtc(reader, 1), ChatSql.GetInt64OrZero(reader, 2)));
                }

                return (IReadOnlyList<RingingCall>)calls;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RingingRead>> ReadRingingPageAsync(RingingCursor? after, int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        return ChatSql.RunAsync(
            connections,
            RingingPageSql,
            command =>
            {
                ChatSql.AddInt32(command, "@max", max);
                // The first page starts before every deadline: datetime2's smallest value.
                AddTimestampOrNull(command, "@after_deadline", after?.RingDeadline ?? DateTime.MinValue);
                ChatSql.AddGuid(command, "@after_id", after?.CallId ?? Guid.Empty);
            },
            static async (command, ct) =>
            {
                var calls = new List<RingingRead>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                var builder = new SnapshotBuilder();
                DateTime key = default;
                while (await reader.ReadAsync(ct))
                {
                    if (builder.HasCall && reader.GetGuid(0) != builder.CallId)
                    {
                        calls.Add(new RingingRead(builder.Build(), new RingingCursor(key, builder.CallId)));
                        builder = new SnapshotBuilder();
                    }

                    if (!builder.HasCall)
                    {
                        key = ChatSql.ReadUtc(reader, RingingKeyColumn);
                    }

                    builder.Add(reader);
                }

                if (builder.HasCall)
                {
                    calls.Add(new RingingRead(builder.Build(), new RingingCursor(key, builder.CallId)));
                }

                return (IReadOnlyList<RingingRead>)calls;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LiveCallOnNode>> ReadLiveCallsOnNodeAsync(string nodeName, DateTime now, CancellationToken cancellationToken)
    {
        if (!CallContract.IsMediaNodeName(nodeName))
        {
            throw new ArgumentException("Not a media node name.", nameof(nodeName));
        }

        return ChatSql.RunAsync(
            connections,
            OnNodeSql,
            command =>
            {
                AddAscii(command, "@node", nodeName, CallContract.MaxMediaNodeNameLength);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                var calls = new List<LiveCallOnNode>();
                Guid current = Guid.Empty;
                string room = string.Empty;
                long version = 0;
                List<LiveSeat> seats = [];
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    Guid id = reader.GetGuid(0);
                    if (id != current)
                    {
                        if (current != Guid.Empty)
                        {
                            calls.Add(new LiveCallOnNode(current, room, version, seats));
                        }

                        current = id;
                        room = ChatSql.IsNull(reader, 1) ? string.Empty : reader.GetString(1);
                        version = ChatSql.GetInt64OrZero(reader, 2);
                        seats = [];
                    }

                    if (!ChatSql.IsNull(reader, 3))
                    {
                        seats.Add(new LiveSeat(
                            reader.GetGuid(3),
                            (CallParticipantState)reader.GetByte(4),
                            ChatSql.GetStringOrNull(reader, 5),
                            ChatSql.ReadUtcOrNull(reader, 6),
                            ChatSql.GetGuidOrNull(reader, 7),
                            reader.GetInt32(8) == 1));
                    }
                }

                if (current != Guid.Empty)
                {
                    calls.Add(new LiveCallOnNode(current, room, version, seats));
                }

                return (IReadOnlyList<LiveCallOnNode>)calls;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LiveCallRead>> ReadLiveCallsAsync(LiveCallCursor? after, int max, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        return ChatSql.RunAsync(
            connections,
            LivePageSql,
            command =>
            {
                ChatSql.AddInt32(command, "@max", max);
                command.Parameters.Add("@after_state", SqlDbType.Int).Value = after is null ? -1 : (int)after.State;
                ChatSql.AddGuid(command, "@after_id", after?.CallId ?? Guid.Empty);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                var calls = new List<LiveCallRead>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                var builder = new SnapshotBuilder();
                var ended = new List<CallSeatSessionEndedEvent>();
                while (await reader.ReadAsync(ct))
                {
                    if (builder.HasCall && reader.GetGuid(0) != builder.CallId)
                    {
                        calls.Add(new LiveCallRead(builder.Build(), [.. ended]));
                        builder = new SnapshotBuilder();
                        ended.Clear();
                    }

                    builder.Add(reader);
                    if (reader.GetInt32(26) == 1 && !ChatSql.IsNull(reader, 17) && !ChatSql.IsNull(reader, 21))
                    {
                        ended.Add(new CallSeatSessionEndedEvent(reader.GetGuid(17), reader.GetGuid(21)));
                    }
                }

                if (builder.HasCall)
                {
                    calls.Add(new LiveCallRead(builder.Build(), [.. ended]));
                }

                return (IReadOnlyList<LiveCallRead>)calls;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, int>> ReadNodeLoadsAsync(CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            NodeLoadsSql,
            static _ => { },
            static async (command, ct) =>
            {
                var loads = new Dictionary<string, int>(StringComparer.Ordinal);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    loads[reader.GetString(0)] = reader.GetInt32(1);
                }

                return (IReadOnlyDictionary<string, int>)loads;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<Guid>> ReadUncardedAsync(DateTime endedBefore, int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        return ChatSql.RunAsync(
            connections,
            UncardedSql,
            command =>
            {
                ChatSql.AddInt32(command, "@max", max);
                SqlTime.AddTimestamp(command, "@before", endedBefore);
            },
            static async (command, ct) =>
            {
                var ids = new List<Guid>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(reader.GetGuid(0));
                }

                return (IReadOnlyList<Guid>)ids;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> SetCardMessageAsync(Guid callId, Guid messageId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            SetCardSql,
            command =>
            {
                ChatSql.AddGuid(command, "@id", callId);
                Modeling.MessageIdStorage.AddParameter(command, "@message", messageId);
            },
            static async (command, ct) => await command.ExecuteNonQueryAsync(ct) == 1,
            cancellationToken);

    // ---------------------------------------------------------------------------------------------------------------
    // ICallAccessStore
    // ---------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public Task<CallStartContext?> ReadStartContextAsync(Guid conversationId, Guid userId, Guid startRequestId, int ringLimit, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            StartContextSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation", conversationId);
                ChatSql.AddGuid(command, "@user", userId);
                ChatSql.AddGuid(command, "@request", startRequestId);
                ChatSql.AddInt32(command, "@ring_limit", ringLimit);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct) || ChatSql.IsNull(reader, 0))
                {
                    return null;
                }

                var type = (ConversationType)reader.GetByte(0);
                bool archived = !ChatSql.IsNull(reader, 1) && reader.GetBoolean(1);
                int count = ChatSql.IsNull(reader, 2) ? 0 : reader.GetInt32(2);
                Guid? repeated = ChatSql.GetGuidOrNull(reader, 3);
                Guid? live = ChatSql.GetGuidOrNull(reader, 4);
                var ring = new List<Guid>();
                if (await reader.NextResultAsync(ct))
                {
                    while (await reader.ReadAsync(ct))
                    {
                        ring.Add(reader.GetGuid(0));
                    }
                }

                return new CallStartContext(type, archived, count, repeated, live, ring);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<CallCreateResult?> CreateAsMemberAsync(NewCall request, CancellationToken cancellationToken) =>
        CreateCoreAsync(request, check: true, cancellationToken);

    /// <inheritdoc />
    public Task<CallSnapshot?> ReadVisibleAsync(Guid callId, Guid userId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ReadVisibleSql,
            command =>
            {
                ChatSql.AddGuid(command, "@id", callId);
                ChatSql.AddGuid(command, "@actor", userId);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                return await ReadSnapshotAsync(reader, ct);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<CallAccessApplyResult> ApplyAsMemberAsync(CallSnapshot basis, CallDecision decision, Guid userId, DateTime now, CancellationToken cancellationToken) =>
        ApplyCoreAsync(basis, decision, userId, now, cancellationToken);

    // ---------------------------------------------------------------------------------------------------------------
    // Core
    // ---------------------------------------------------------------------------------------------------------------

    private async Task<CallCreateResult?> CreateCoreAsync(NewCall request, bool check, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.LinkSecret is { Length: not CallContract.LinkSecretBytes })
        {
            throw new ArgumentException("A link secret has the contract's length.", nameof(request));
        }

        if (request.Title is { Length: > CallBounds.TitleMaxUnits })
        {
            throw new ArgumentException("The title is longer than its column.", nameof(request));
        }

        // A conversation's start may lose against another start (one live call) or repeat itself; the live call it lost
        // against may end before it is read, and then the start inserts once more (ICallStore.CreateAsync).
        for (int attempt = 0; ; attempt++)
        {
            Guid id = SequentialGuid.Next();
            try
            {
                (byte result, CallSnapshot? created) = await ChatSql.RunAsync(
                    connections,
                    CreateSql,
                    command => AddCreateParameters(command, id, request, check),
                    static async (command, ct) =>
                    {
                        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                        byte code = await reader.ReadAsync(ct) ? reader.GetByte(0) : (byte)3;
                        CallSnapshot? snapshot = code == 0 && await reader.NextResultAsync(ct) ? await ReadSnapshotAsync(reader, ct) : null;
                        return (code, snapshot);
                    },
                    cancellationToken);
                if (result == 3)
                {
                    return null;
                }

                return new CallCreateResult(CallCreateKind.Created, created ?? throw new InvalidOperationException("A created call was not read back."));
            }
            catch (SqlException ex) when (CallSchema.IsRepeatedStart(ex) || CallSchema.IsLiveConversationConflict(ex))
            {
                (Guid? repeated, Guid? live) = await FindAfterConflictAsync(request, cancellationToken);
                if (repeated is { } repeatedId && await ReadAsync(repeatedId, cancellationToken) is { } repeatedCall)
                {
                    return new CallCreateResult(CallCreateKind.Repeated, repeatedCall);
                }

                if (live is { } liveId && await ReadAsync(liveId, cancellationToken) is { } liveCall && liveCall.IsLive)
                {
                    return new CallCreateResult(CallCreateKind.LiveCallExists, liveCall);
                }

                if (attempt >= 3)
                {
                    throw;
                }
            }
        }
    }

    private Task<(Guid? Repeated, Guid? Live)> FindAfterConflictAsync(NewCall request, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            FindAfterConflictSql,
            command =>
            {
                ChatSql.AddGuid(command, "@by", request.StartedBy);
                ChatSql.AddGuid(command, "@request", request.StartRequestId);
                command.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = request.ConversationId is { } c ? c : DBNull.Value;
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                Guid? repeated = await reader.ReadAsync(ct) ? reader.GetGuid(0) : null;
                Guid? live = null;
                if (await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
                {
                    live = reader.GetGuid(0);
                }

                return (repeated, live);
            },
            cancellationToken);

    private static void AddCreateParameters(SqlCommand command, Guid id, NewCall request, bool check)
    {
        bool meeting = request.Kind == CallKind.Meeting;
        ChatSql.AddGuid(command, "@id", id);
        command.Parameters.Add("@conversation", SqlDbType.UniqueIdentifier).Value = request.ConversationId is { } c ? c : DBNull.Value;
        command.Parameters.Add("@kind", SqlDbType.TinyInt).Value = (byte)request.Kind;
        command.Parameters.Add("@state", SqlDbType.TinyInt).Value = (byte)(meeting ? CallState.Active : CallState.Ringing);
        ChatSql.AddGuid(command, "@by", request.StartedBy);
        command.Parameters.Add("@room", SqlDbType.NVarChar, 128).Value = MediaNames.RoomName(id);
        SqlTime.AddTimestamp(command, "@now", request.Now);
        AddTimestampOrNull(command, "@answered", meeting ? request.Now : null);
        AddTimestampOrNull(command, "@ring_deadline", meeting ? null : request.RingDeadline);
        ChatSql.AddGuid(command, "@request", request.StartRequestId);
        ChatSql.AddGuid(command, "@session", request.StartSessionId);
        command.Parameters.Add("@webinar", SqlDbType.Bit).Value = meeting && request.Webinar;
        command.Parameters.Add("@secret", SqlDbType.Binary, CallContract.LinkSecretBytes).Value = request.LinkSecret is { } secret ? secret : DBNull.Value;
        command.Parameters.Add("@title", SqlDbType.NVarChar, CallBounds.TitleMaxUnits).Value = request.Title is { } title ? title : DBNull.Value;
        command.Parameters.Add("@role", SqlDbType.TinyInt).Value = (byte)(meeting ? CallParticipantRole.Host : CallParticipantRole.Participant);
        command.Parameters.Add("@check", SqlDbType.Bit).Value = check;
        ChatSql.AddIdArray(command, "@ring", meeting ? Array.Empty<Guid>() : request.Ring.Distinct());
    }

    private async Task<CallAccessApplyResult> ApplyCoreAsync(CallSnapshot basis, CallDecision decision, Guid? actor, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(basis);
        ArgumentNullException.ThrowIfNull(decision);
        if (!decision.Write)
        {
            throw new ArgumentException("The decision has nothing to write.", nameof(decision));
        }

        int peak = JoinedAfter(basis, decision);
        (byte result, CallSnapshot? call) = await ChatSql.RunAsync(
            connections,
            ApplySql,
            command =>
            {
                ChatSql.AddGuid(command, "@id", basis.CallId);
                ChatSql.AddInt64(command, "@version", basis.Version);
                AddAscii(command, "@node", basis.MediaNode, CallContract.MaxMediaNodeNameLength);
                AddAscii(command, "@room", basis.MediaRoomId, CallContract.MaxLiveKitIdLength);
                command.Parameters.Add("@actor", SqlDbType.UniqueIdentifier).Value = actor is { } a ? a : DBNull.Value;
                command.Parameters.Add("@state", SqlDbType.TinyInt).Value = (byte)decision.State;
                command.Parameters.Add("@outcome", SqlDbType.TinyInt).Value = (byte)decision.Outcome;
                AddTimestampOrNull(command, "@ring_deadline", decision.RingDeadline);
                AddTimestampOrNull(command, "@answered", basis.State == CallState.Ringing && decision.State == CallState.Active ? now : null);
                SqlTime.AddTimestamp(command, "@now", now);
                ChatSql.AddInt32(command, "@peak", peak);
                command.Parameters.Add("@changes", SqlDbType.NVarChar, -1).Value = ChangesJson(decision.Changes);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                byte code = await reader.ReadAsync(ct) ? reader.GetByte(0) : (byte)1;
                CallSnapshot? snapshot = await reader.NextResultAsync(ct) ? await ReadSnapshotAsync(reader, ct) : null;
                return (code, snapshot);
            },
            cancellationToken);

        return result switch
        {
            0 => new CallAccessApplyResult(Applied: true, NotVisible: false, call, decision.Changes),
            2 => new CallAccessApplyResult(Applied: false, NotVisible: true, null, []),
            _ => new CallAccessApplyResult(Applied: false, NotVisible: false, call, []),
        };
    }

    /// <summary>The number of people seated once the decision is written (the peak column keeps the largest).</summary>
    private static int JoinedAfter(CallSnapshot basis, CallDecision decision)
    {
        var states = new Dictionary<Guid, CallParticipantState>();
        foreach (CallSeat seat in basis.Participants)
        {
            states[seat.UserId] = seat.State;
        }

        foreach (CallSeatChange change in decision.Changes)
        {
            states[change.UserId] = change.To;
        }

        return states.Values.Count(static s => s == CallParticipantState.Joined);
    }

    /// <summary>The changes as the JSON array <see cref="ApplySql"/> reads (short keys; ids canonical; nothing user-written).</summary>
    internal static string ChangesJson(IReadOnlyList<CallSeatChange> changes)
    {
        var buffer = new ArrayBufferWriter<byte>(64 + (changes.Count * 200));
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (CallSeatChange change in changes)
            {
                if (change.MediaSessionId is { } media && !CallContract.IsLiveKitId(media))
                {
                    throw new ArgumentException("A media session id is not a LiveKit id.", nameof(changes));
                }

                json.WriteStartObject();
                json.WriteString("u", change.UserId);
                if (change.From is { } from)
                {
                    json.WriteNumber("f", (byte)from);
                }
                else
                {
                    json.WriteNull("f");
                }

                json.WriteNumber("t", (byte)change.To);
                json.WriteNumber("r", (byte)change.Role);
                WriteGuidOrNull(json, "q", change.SeatRequestId);
                WriteGuidOrNull(json, "s", change.SeatSessionId);
                if (change.MediaSessionId is { } session)
                {
                    json.WriteString("m", session);
                }
                else
                {
                    json.WriteNull("m");
                }

                json.WriteBoolean("k", change.SeatTaken);
                WriteGuidOrNull(json, "b", change.RemovedBy);
                if (change.MediaGoneAt is { } gone)
                {
                    // ISO 8601 with milliseconds: OPENJSON reads it as datetime2(3) whatever the session's date format.
                    json.WriteString("g", gone.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture));
                }
                else
                {
                    json.WriteNull("g");
                }
                json.WriteEndObject();
            }

            json.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteGuidOrNull(Utf8JsonWriter json, string name, Guid? value)
    {
        if (value is { } id)
        {
            json.WriteString(name, id);
        }
        else
        {
            json.WriteNull(name);
        }
    }

    /// <summary>The calls of the two branches, each once (a call is in at most one branch; kept for safety).</summary>
    private static List<LiveCallSummary> Dedupe(List<LiveCallSummary> calls)
    {
        if (calls.Count < 2)
        {
            return calls;
        }

        var seen = new HashSet<Guid>();
        var result = new List<LiveCallSummary>(calls.Count);
        foreach (LiveCallSummary call in calls)
        {
            if (seen.Add(call.CallId))
            {
                result.Add(call);
            }
        }

        return result;
    }

    /// <summary>Reads one call's rows (<see cref="SnapshotColumns"/>); null when there are none.</summary>
    private static async Task<CallSnapshot?> ReadSnapshotAsync(SqlDataReader reader, CancellationToken cancellationToken)
    {
        var builder = new SnapshotBuilder();
        while (await reader.ReadAsync(cancellationToken))
        {
            builder.Add(reader);
        }

        return builder.HasCall ? builder.Build() : null;
    }

    private static void AddAscii(SqlCommand command, string name, string? value, int size) =>
        command.Parameters.Add(name, SqlDbType.VarChar, size).Value = value is null ? DBNull.Value : value;

    private static void AddTimestampOrNull(SqlCommand command, string name, DateTime? value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value is { } v ? v : DBNull.Value;
    }

    /// <summary>Builds a <see cref="CallSnapshot"/> from its joined rows.</summary>
    private sealed class SnapshotBuilder
    {
        private readonly List<CallSeat> _seats = [];
        private CallSnapshot? _call;

        public bool HasCall => _call is not null;

        public Guid CallId => _call?.CallId ?? Guid.Empty;

        public void Add(SqlDataReader reader)
        {
            _call ??= new CallSnapshot(
                reader.GetGuid(0),
                ChatSql.GetGuidOrNull(reader, 1),
                (CallKind)reader.GetByte(2),
                (CallState)reader.GetByte(3),
                ChatSql.IsNull(reader, 4) ? CallOutcome.None : (CallOutcome)reader.GetByte(4),
                ChatSql.GetInt64OrZero(reader, 5),
                reader.GetGuid(6),
                ChatSql.ReadUtc(reader, 7),
                ChatSql.ReadUtcOrNull(reader, 8),
                ChatSql.ReadUtcOrNull(reader, 9),
                ChatSql.ReadUtcOrNull(reader, 10),
                !ChatSql.IsNull(reader, 11) && reader.GetBoolean(11),
                ChatSql.GetStringOrNull(reader, 12),
                ChatSql.IsNull(reader, 13) ? null : (byte[])reader.GetValue(13),
                ChatSql.GetStringOrNull(reader, 14),
                ChatSql.GetStringOrNull(reader, 15),
                ChatSql.IsNull(reader, 16) ? null : Modeling.MessageIdStorage.Read(reader, 16),
                []);

            if (!ChatSql.IsNull(reader, 17))
            {
                _seats.Add(new CallSeat(
                    reader.GetGuid(17),
                    (CallParticipantState)reader.GetByte(18),
                    ChatSql.IsNull(reader, 19) ? CallParticipantRole.Participant : (CallParticipantRole)reader.GetByte(19),
                    ChatSql.GetGuidOrNull(reader, 20),
                    ChatSql.GetGuidOrNull(reader, 21),
                    ChatSql.GetStringOrNull(reader, 22),
                    ChatSql.ReadUtcOrNull(reader, 23),
                    ChatSql.GetGuidOrNull(reader, 24),
                    ChatSql.ReadUtcOrNull(reader, 25)));
            }
        }

        public CallSnapshot Build() => (_call ?? throw new InvalidOperationException("No call was read.")) with { Participants = [.. _seats] };
    }
}
