using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Chat;

/// <summary>
/// Conversation and member writes (plan T4, T10, K7, K9). Creation is idempotent through unique keys
/// (<c>dm_pairs (user_a, user_b)</c>, <c>conversations (created_by, create_request_id)</c>): the loser of a race
/// gets a unique violation, rolls back and returns the winner. Member writes take the conversation row lock first
/// (<c>UPDLOCK</c>, the same lock a send takes) and run every check as a fresh statement under it, so the member
/// set they check is the one they change, and they serialize with sends (lock order conversations →
/// conversation_members). M3 (P9): a member write keeps <c>conversations.member_count</c> in the statement that moves
/// <c>members_rev</c> (counted once under the lock while it is still NULL); creation leaves it NULL as M2 did. Team
/// channels are written by <c>Yanki.Data.Teams.SqlTeamStore</c>.
/// </summary>
public sealed class SqlConversationWriter(SqlConnectionSource connections, TimeProvider timeProvider) : IConversationWriter
{
    // Status codes: 0 created/changed, 1 existing/exists/no change, 2 unknown user/unavailable/not member,
    // 3 creator not member/not group, 4 unknown user (members), 5 limit exceeded, 6 forbidden.
    private const string SyncRowSql = $"""
        SELECT @status, {SqlConversationReader.SyncColumns}
        FROM dbo.conversation_members AS cm
        {SqlConversationReader.SyncJoins}
        WHERE cm.conversation_id = @cid AND cm.user_id = @user_id;
        """;

    private const string ActivePeerCheckSql = """
        IF NOT EXISTS (SELECT 1 FROM dbo.users WHERE id = @peer_id AND state = 0)
        BEGIN
            SELECT CONVERT(tinyint, 2);
            RETURN;
        END;
        """;

    private const string FindDmSql = $"""
        SET NOCOUNT ON;
        DECLARE @cid uniqueidentifier, @status tinyint = 1;
        {ActivePeerCheckSql}
        SELECT @cid = conversation_id FROM dbo.dm_pairs WHERE user_a = @user_a AND user_b = @user_b;
        {SyncRowSql}
        """;

    private const string CreateDmSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @cid uniqueidentifier, @status tinyint = 1;
        {ActivePeerCheckSql}
        SELECT @cid = conversation_id FROM dbo.dm_pairs WHERE user_a = @user_a AND user_b = @user_b;

        IF @cid IS NULL
        BEGIN
            BEGIN TRY
                BEGIN TRANSACTION;

                INSERT INTO dbo.conversations
                    (id, type, home_domain, last_seq, last_rev, members_rev, archived, created_by, created_at, updated_at)
                SELECT @new_id, 0, u.home_domain, 0, 0, 1, 0, @user_id, @now, @now
                FROM dbo.users AS u
                WHERE u.id = @user_id;

                INSERT INTO dbo.dm_pairs (conversation_id, user_a, user_b, created_at)
                VALUES (@new_id, @user_a, @user_b, @now);

                INSERT INTO dbo.conversation_members
                    (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
                VALUES
                    (@new_id, @user_id, 0, 0, 0, 0, 0, @now, 1),
                    (@new_id, @peer_id, 0, 0, 0, 0, 0, @now, 1);

                COMMIT TRANSACTION;
                SELECT @cid = @new_id, @status = 0;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0
                BEGIN
                    ROLLBACK TRANSACTION;
                END;

                IF ERROR_NUMBER() NOT IN (2601, 2627)
                BEGIN
                    THROW;
                END;

                -- The other side (or a retry) created it first.
                SELECT @cid = conversation_id FROM dbo.dm_pairs WHERE user_a = @user_a AND user_b = @user_b;
                IF @cid IS NULL
                BEGIN
                    THROW;
                END;
            END CATCH;
        END;

        {SyncRowSql}
        """;

    private const string GroupKeyLookupSql = """
        SELECT @cid = id FROM dbo.conversations WHERE created_by = @user_id AND create_request_id = @request_id;
        """;

    // The key space (created_by, create_request_id) is shared with channels and teams' General channels (P20 au): a key
    // the creator used for anything but a group is answered as "not yours here" (404), never as that conversation.
    // P20 (au) names teams and channels; this group side and its protocol sentence await the lead's confirmation.
    private const string GroupResultSql = $"""
        IF NOT EXISTS (SELECT 1 FROM dbo.conversations WHERE id = @cid AND type = 1)
           OR NOT EXISTS (SELECT 1 FROM dbo.conversation_members WHERE conversation_id = @cid AND user_id = @user_id)
        BEGIN
            SELECT CONVERT(tinyint, 3);
            RETURN;
        END;

        {SyncRowSql}
        """;

    private const string FindGroupSql = $"""
        SET NOCOUNT ON;
        DECLARE @cid uniqueidentifier, @status tinyint = 1;
        {GroupKeyLookupSql}
        IF @cid IS NULL
        BEGIN
            RETURN;
        END;

        {GroupResultSql}
        """;

    private const string CreateGroupSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @cid uniqueidentifier, @status tinyint = 1;
        {GroupKeyLookupSql}

        IF @cid IS NULL
        BEGIN
            IF EXISTS (SELECT 1 FROM OPENJSON(@members) WITH (id uniqueidentifier '$') AS j
                       WHERE NOT EXISTS (SELECT 1 FROM dbo.users AS u WHERE u.id = j.id AND u.state = 0))
            BEGIN
                SELECT CONVERT(tinyint, 2);
                RETURN;
            END;

            BEGIN TRY
                BEGIN TRANSACTION;

                INSERT INTO dbo.conversations
                    (id, type, home_domain, title, last_seq, last_rev, members_rev, archived, created_by,
                     create_request_id, created_at, updated_at)
                SELECT @new_id, 1, u.home_domain, @title, 0, 0, 1, 0, @user_id, @request_id, @now, @now
                FROM dbo.users AS u
                WHERE u.id = @user_id;

                INSERT INTO dbo.conversation_members
                    (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
                SELECT @new_id, @user_id, 2, 0, 0, 0, 0, @now, 1
                UNION ALL
                SELECT DISTINCT @new_id, j.id, 0, 0, 0, 0, 0, @now, 1
                FROM OPENJSON(@members) WITH (id uniqueidentifier '$') AS j
                WHERE j.id <> @user_id;

                COMMIT TRANSACTION;
                SELECT @cid = @new_id, @status = 0;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() <> 0
                BEGIN
                    ROLLBACK TRANSACTION;
                END;

                IF ERROR_NUMBER() NOT IN (2601, 2627)
                BEGIN
                    THROW;
                END;

                -- A concurrent request with the same key created it first.
                {GroupKeyLookupSql}
                IF @cid IS NULL
                BEGIN
                    THROW;
                END;
            END CATCH;
        END;

        {GroupResultSql}
        """;

    private const string AddMembersSql = """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @type tinyint, @last_seq bigint, @members_rev bigint, @status tinyint, @count int, @new int;
        DECLARE @actor_visible_from bigint;
        DECLARE @add TABLE (user_id uniqueidentifier NOT NULL PRIMARY KEY);

        BEGIN TRANSACTION;

        SELECT @type = c.type, @last_seq = c.last_seq, @members_rev = c.members_rev
        FROM dbo.conversations AS c WITH (UPDLOCK, ROWLOCK)
        WHERE c.id = @conversation_id;

        -- Under the conversation lock, which every member write takes: the actor's row cannot change before the insert.
        SELECT @actor_visible_from = visible_from_seq
        FROM dbo.conversation_members
        WHERE conversation_id = @conversation_id AND user_id = @actor_id;

        IF @type IS NULL OR @actor_visible_from IS NULL
        BEGIN
            SET @status = 2;
        END
        ELSE IF @type <> 1
        BEGIN
            SET @status = 3;
        END
        ELSE IF EXISTS (SELECT 1 FROM OPENJSON(@users) WITH (id uniqueidentifier '$') AS j
                        WHERE NOT EXISTS (SELECT 1 FROM dbo.users AS u WHERE u.id = j.id AND u.state = 0))
        BEGIN
            SET @status = 4;
        END
        ELSE
        BEGIN
            INSERT INTO @add (user_id)
            SELECT DISTINCT j.id
            FROM OPENJSON(@users) WITH (id uniqueidentifier '$') AS j
            WHERE NOT EXISTS (SELECT 1 FROM dbo.conversation_members AS cm
                              WHERE cm.conversation_id = @conversation_id AND cm.user_id = j.id);
            SET @new = @@ROWCOUNT;

            SELECT @count = COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @conversation_id;

            IF @new = 0
            BEGIN
                SET @status = 1;
            END
            ELSE IF @count + @new > @max_members
            BEGIN
                SET @status = 5;
            END
            ELSE
            BEGIN
                -- M3 (P9): the statement that moves members_rev keeps member_count (counted above).
                UPDATE dbo.conversations
                   SET members_rev = members_rev + 1, member_count = @count + @new, updated_at = @now
                 WHERE id = @conversation_id;
                SET @members_rev = @members_rev + 1;

                -- K7: included history reaches back as far as the actor's own does, never further.
                INSERT INTO dbo.conversation_members
                    (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
                SELECT @conversation_id, a.user_id, 0, @last_seq, 0, 0, 0, @now,
                       CASE WHEN @include_history = 1 THEN @actor_visible_from ELSE @last_seq + 1 END
                FROM @add AS a;

                SET @status = 0;
            END;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @members_rev, a.user_id
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN @add AS a ON @status = 0;
        """;

    private const string RemoveMemberSql = """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @type tinyint, @members_rev bigint, @status tinyint, @actor_role tinyint, @target_role tinyint;
        DECLARE @new_owner uniqueidentifier;

        BEGIN TRANSACTION;

        SELECT @type = c.type, @members_rev = c.members_rev
        FROM dbo.conversations AS c WITH (UPDLOCK, ROWLOCK)
        WHERE c.id = @conversation_id;

        SELECT @actor_role = role FROM dbo.conversation_members WHERE conversation_id = @conversation_id AND user_id = @actor_id;

        IF @type IS NULL OR @actor_role IS NULL
        BEGIN
            SET @status = 2;
        END
        ELSE IF @type <> 1
        BEGIN
            SET @status = 3;
        END
        ELSE IF @target_id <> @actor_id AND @actor_role <> 2
        BEGIN
            SET @status = 6;
        END
        ELSE
        BEGIN
            SELECT @target_role = role FROM dbo.conversation_members WHERE conversation_id = @conversation_id AND user_id = @target_id;

            IF @target_role IS NULL
            BEGIN
                SET @status = 1;
            END
            ELSE
            BEGIN
                -- M3 (P9): the statement that moves members_rev keeps member_count; counted once while still NULL.
                UPDATE dbo.conversations
                   SET members_rev = members_rev + 1,
                       member_count = CASE WHEN member_count IS NULL
                                           THEN (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @conversation_id) - 1
                                           ELSE member_count - 1 END,
                       updated_at = @now
                 WHERE id = @conversation_id;
                SET @members_rev = @members_rev + 1;

                DELETE FROM dbo.conversation_members WHERE conversation_id = @conversation_id AND user_id = @target_id;

                -- K9: the owner left; the oldest member inherits, ties by the canonical lower-case id string.
                IF @target_role = 2
                BEGIN
                    SELECT TOP (1) @new_owner = user_id
                    FROM dbo.conversation_members
                    WHERE conversation_id = @conversation_id
                    ORDER BY joined_at, LOWER(CONVERT(nchar(36), user_id)) COLLATE Latin1_General_BIN2;

                    IF @new_owner IS NOT NULL
                    BEGIN
                        UPDATE dbo.conversation_members SET role = 2
                         WHERE conversation_id = @conversation_id AND user_id = @new_owner;
                    END;
                END;

                SET @status = 0;
            END;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @members_rev, @new_owner;
        """;

    // M4 (T16): the group rename. The conversation row lock first (the lock a send and a member write take), then the
    // membership as a fresh statement under it, so a member removed a moment ago is answered "not a member". Statuses as
    // above: 0 changed, 1 no change, 2 not a member, 3 not a group. Nothing but the title and updated_at moves.
    private const string RenameGroupSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @type tinyint, @members_rev bigint, @status tinyint, @title0 nvarchar(2000);
        DECLARE @cid uniqueidentifier = @conversation_id, @user_id uniqueidentifier = @actor_id;

        BEGIN TRANSACTION;

        SELECT @type = c.type, @members_rev = c.members_rev, @title0 = c.title
        FROM dbo.conversations AS c WITH (UPDLOCK, ROWLOCK)
        WHERE c.id = @conversation_id;

        IF @type IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.conversation_members WHERE conversation_id = @conversation_id AND user_id = @actor_id)
        BEGIN
            SET @status = 2;
        END
        ELSE IF @type <> 1
        BEGIN
            SET @status = 3;
        END
        ELSE IF @title0 IS NOT NULL AND @title0 = @title COLLATE Latin1_General_BIN2 AND DATALENGTH(@title0) = DATALENGTH(@title)
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            UPDATE dbo.conversations SET title = @title, updated_at = @now WHERE id = @conversation_id;
            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @members_rev;
        IF @status IN (0, 1)
        BEGIN
            SELECT {SqlConversationReader.SyncColumns}
            FROM dbo.conversation_members AS cm
            {SqlConversationReader.SyncJoins}
            WHERE cm.conversation_id = @cid AND cm.user_id = @user_id;
        END;
        """;

    /// <inheritdoc />
    public Task<GroupRenameResult> RenameGroupAsync(Guid conversationId, Guid actorId, string title, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(title);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            RenameGroupSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@actor_id", actorId);
                command.Parameters.Add("@title", SqlDbType.NVarChar, 2000).Value = title;
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The group rename batch returned no status.");
                }

                byte status = reader.GetByte(0);
                long membersRev = ChatSql.GetInt64OrZero(reader, 1);
                SyncConversationRecord? row = null;
                if (await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
                {
                    row = SqlConversationReader.ReadSyncRow(reader, actorId);
                }

                return status switch
                {
                    0 => new GroupRenameResult(MemberChangeStatus.Changed, membersRev, row),
                    1 => new GroupRenameResult(MemberChangeStatus.NoChange, membersRev, row),
                    2 => new GroupRenameResult(MemberChangeStatus.NotMember, 0, null),
                    3 => new GroupRenameResult(MemberChangeStatus.NotGroup, 0, null),
                    _ => throw new InvalidOperationException($"The group rename batch returned an unknown status {status}."),
                };
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<DmLookup> FindDmAsync(Guid userId, Guid peerId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            FindDmSql,
            command => AddDmParameters(command, userId, peerId),
            async (command, ct) =>
            {
                (byte? status, SyncConversationRecord? row) = await ReadStatusAndRowAsync(command, userId, ct);
                return status switch
                {
                    null => new DmLookup(LookupStatus.NotFound, null),
                    2 => new DmLookup(LookupStatus.Unavailable, null),
                    _ => new DmLookup(LookupStatus.Exists, row),
                };
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<DmCreateResult> CreateDmAsync(Guid userId, Guid peerId, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            CreateDmSql,
            command =>
            {
                AddDmParameters(command, userId, peerId);
                ChatSql.AddGuid(command, "@new_id", SequentialGuid.Next());
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                (byte? status, SyncConversationRecord? row) = await ReadStatusAndRowAsync(command, userId, ct);
                return status switch
                {
                    0 => new DmCreateResult(CreateStatus.Created, row, [userId, peerId]),
                    1 when row is not null => new DmCreateResult(CreateStatus.Existing, row, []),
                    2 => new DmCreateResult(CreateStatus.UnknownUser, null, []),
                    _ => throw new InvalidOperationException("A DM pair exists without the caller's member row."),
                };
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<GroupLookup> FindGroupAsync(Guid creatorId, Guid requestId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            FindGroupSql,
            command =>
            {
                ChatSql.AddGuid(command, "@user_id", creatorId);
                ChatSql.AddGuid(command, "@request_id", requestId);
            },
            async (command, ct) =>
            {
                (byte? status, SyncConversationRecord? row) = await ReadStatusAndRowAsync(command, creatorId, ct);
                return status switch
                {
                    null => new GroupLookup(LookupStatus.NotFound, null),
                    3 => new GroupLookup(LookupStatus.Unavailable, null),
                    _ => new GroupLookup(LookupStatus.Exists, row),
                };
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<GroupCreateResult> CreateGroupAsync(GroupCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DateTime now = SqlTime.UtcNow(timeProvider);
        Guid[] others = request.MemberUserIds.Where(id => id != request.CreatorId).Distinct().ToArray();

        return ChatSql.RunAsync(
            connections,
            CreateGroupSql,
            command =>
            {
                ChatSql.AddGuid(command, "@user_id", request.CreatorId);
                ChatSql.AddGuid(command, "@request_id", request.RequestId);
                ChatSql.AddGuid(command, "@new_id", SequentialGuid.Next());
                ChatSql.AddIdArray(command, "@members", others);
                command.Parameters.Add("@title", SqlDbType.NVarChar, 2000).Value = (object?)request.Title ?? DBNull.Value;
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                (byte? status, SyncConversationRecord? row) = await ReadStatusAndRowAsync(command, request.CreatorId, ct);
                return status switch
                {
                    0 => new GroupCreateResult(CreateStatus.Created, row, [request.CreatorId, .. others]),
                    1 => new GroupCreateResult(CreateStatus.Existing, row, []),
                    2 => new GroupCreateResult(CreateStatus.UnknownUser, null, []),
                    3 => new GroupCreateResult(CreateStatus.CreatorNotMember, null, []),
                    _ => throw new InvalidOperationException("The group create batch returned no status."),
                };
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<AddMembersResult> AddMembersAsync(
        Guid conversationId,
        Guid actorId,
        IReadOnlyCollection<Guid> userIds,
        bool includeHistory,
        int maxMembers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            AddMembersSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@actor_id", actorId);
                ChatSql.AddIdArray(command, "@users", userIds);
                command.Parameters.Add("@include_history", SqlDbType.Bit).Value = includeHistory;
                ChatSql.AddInt32(command, "@max_members", maxMembers);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                byte status = 2;
                long membersRev = 0;
                var added = new List<Guid>();
                while (await reader.ReadAsync(ct))
                {
                    status = reader.GetByte(0);
                    membersRev = ChatSql.GetInt64OrZero(reader, 1);
                    if (ChatSql.GetGuidOrNull(reader, 2) is { } addedId)
                    {
                        added.Add(addedId);
                    }
                }

                return status switch
                {
                    0 => new AddMembersResult(MemberChangeStatus.Changed, membersRev, added),
                    1 => new AddMembersResult(MemberChangeStatus.NoChange, membersRev, []),
                    2 => new AddMembersResult(MemberChangeStatus.NotMember, 0, []),
                    3 => new AddMembersResult(MemberChangeStatus.NotGroup, 0, []),
                    4 => new AddMembersResult(MemberChangeStatus.UnknownUser, 0, []),
                    5 => new AddMembersResult(MemberChangeStatus.LimitExceeded, 0, []),
                    _ => throw new InvalidOperationException($"The add members batch returned an unknown status {status}."),
                };
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<RemoveMemberResult> RemoveMemberAsync(Guid conversationId, Guid actorId, Guid targetUserId, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            RemoveMemberSql,
            command =>
            {
                ChatSql.AddGuid(command, "@conversation_id", conversationId);
                ChatSql.AddGuid(command, "@actor_id", actorId);
                ChatSql.AddGuid(command, "@target_id", targetUserId);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    throw new InvalidOperationException("The remove member batch returned no row.");
                }

                byte status = reader.GetByte(0);
                long membersRev = ChatSql.GetInt64OrZero(reader, 1);
                Guid? newOwner = ChatSql.GetGuidOrNull(reader, 2);
                return status switch
                {
                    0 => new RemoveMemberResult(MemberChangeStatus.Changed, membersRev, newOwner),
                    1 => new RemoveMemberResult(MemberChangeStatus.NoChange, membersRev, null),
                    2 => new RemoveMemberResult(MemberChangeStatus.NotMember, 0, null),
                    3 => new RemoveMemberResult(MemberChangeStatus.NotGroup, 0, null),
                    6 => new RemoveMemberResult(MemberChangeStatus.Forbidden, 0, null),
                    _ => throw new InvalidOperationException($"The remove member batch returned an unknown status {status}."),
                };
            },
            cancellationToken);
    }

    private static void AddDmParameters(SqlCommand command, Guid userId, Guid peerId)
    {
        (Guid userA, Guid userB) = DmPair.Order(userId, peerId);
        ChatSql.AddGuid(command, "@user_id", userId);
        ChatSql.AddGuid(command, "@peer_id", peerId);
        ChatSql.AddGuid(command, "@user_a", userA);
        ChatSql.AddGuid(command, "@user_b", userB);
    }

    /// <summary>The status column and, when present, the caller's sync row; (null, null) when the batch returned no row.</summary>
    private static async Task<(byte? Status, SyncConversationRecord? Row)> ReadStatusAndRowAsync(
        SqlCommand command,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        do
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                byte status = reader.GetByte(0);
                SyncConversationRecord? row = reader.FieldCount > 1 ? SqlConversationReader.ReadSyncRow(reader, userId, offset: 1) : null;
                return (status, row);
            }
        }
        while (await reader.NextResultAsync(cancellationToken));

        return (null, null);
    }
}
