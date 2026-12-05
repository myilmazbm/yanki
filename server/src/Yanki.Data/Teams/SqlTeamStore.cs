using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Teams;
using Yanki.Core.Text;
using Yanki.Data.Chat;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Teams;

/// <summary>
/// The team and channel SQL (<see cref="ITeamStore"/>), the lock-free reads in front of it (<see cref="ITeamAccessReader"/>)
/// and the administrator's moderation (<see cref="ITeamModerationStore"/>). The lock order, the rule parameters and the
/// counters are described on <see cref="TeamSql"/>. Singleton, thread-safe; transient failures throw
/// <see cref="DataUnavailableException"/>.
/// </summary>
/// <remarks>
/// <para><b>Idempotency keys</b> (M2's group rule; P20 au): every key lives in <c>conversations (created_by,
/// create_request_id)</c>, one unique key space per creator: a group's and a channel's on their own row, a team's on its
/// General channel's row. <c>teams.slug</c> carries nothing of the creator: it holds the team's id (canonical string)
/// until federation gives it a meaning. A key that already names something else of the same creator (a group, a channel,
/// another team's General, a channel of another team) is answered as "not yours here" (404).</para>
/// <para><b>Channel lists</b> (P5) are ordered by the folded title (<see cref="NameFolding"/>, one home with the
/// directory), which SQL cannot compute: the list reads every visible channel's id, title and General flag of the team
/// (a seek on <c>IX_conversations_team_id</c> and one key lookup per channel, at most the cap of 1,000 rows), sorts and
/// pages in memory, then reads the channel objects (owner, member count, membership) of the page only.</para>
/// <para><b>Team member lists</b> are ordered by the canonical id string (<see cref="TeamMembersPage"/>), which no index
/// serves: every page reads and sorts all of the team's member rows (about 320 logical reads and 17 to 30 ms per page at
/// 50,000 members on a developer's LocalDB). The primary key order <c>(team_id, user_id)</c> would make a page a seek of
/// about ten reads; choosing it changes the order the seam documents (open for the lead).</para>
/// </remarks>
public sealed class SqlTeamStore(SqlConnectionSource connections, TimeProvider timeProvider) : ITeamStore, ITeamAccessReader, ITeamModerationStore
{
    /// <summary>
    /// <c>teams.description</c> and <c>conversations.topic</c> are <c>nvarchar(2000)</c> (P20 at): the protocol's 1,000 code
    /// points are at most 2,000 UTF-16 units.
    /// </summary>
    private const int TextUnits = 2_000;

    // The caller's teams: the /sync shape (a user's member rows joined to their parent), pinned the same way (P20 (fu),
    // docs/data-model.md "Erişim yolları"): a seek on the member index on user_id and one clustered seek per team, so a
    // plan compiled for a member of many teams never scans teams for everyone.
    private const string ListTeamsSql = """
        SET NOCOUNT ON;
        SELECT t.id, t.name, t.description, m.role, t.general_conversation_id
        FROM dbo.team_members AS m WITH (FORCESEEK)
        INNER LOOP JOIN dbo.teams AS t WITH (FORCESEEK) ON t.id = m.team_id
        WHERE m.user_id = @user_id;
        """;

    private const string GetTeamSql = $"""
        SET NOCOUNT ON;
        {TeamSql.TeamRow}
        """;

    // The key on General's row (P20 au): @cid is whatever the creator made with the key, @tid the team when it is a General.
    private const string TeamKeyLookupSql = """
        SELECT @cid = id FROM dbo.conversations WHERE created_by = @user_id AND create_request_id = @request_id;
        IF @cid IS NOT NULL
        BEGIN
            SELECT @tid = id FROM dbo.teams WHERE general_conversation_id = @cid;
        END;
        """;

    // Status, then the team object, then General's sync row; "absent" when the key names nothing, "creator not member"
    // when it names something else than a team's General or the creator left the team.
    private const string TeamCreationResultSql = $"""
        IF @cid IS NULL
        BEGIN
            SELECT CONVERT(tinyint, 9);
            RETURN;
        END;

        IF @tid IS NULL
        BEGIN
            SELECT CONVERT(tinyint, 8);
            RETURN;
        END;

        SET @team_id = @tid;
        IF NOT EXISTS (SELECT 1 FROM dbo.team_members WHERE team_id = @tid AND user_id = @user_id)
        BEGIN
            SELECT CONVERT(tinyint, 8);
            RETURN;
        END;

        SELECT @status;
        {TeamSql.TeamRow}
        {TeamSql.SyncRow}
        """;

    private const string FindTeamSql = $"""
        SET NOCOUNT ON;
        DECLARE @tid uniqueidentifier, @cid uniqueidentifier, @team_id uniqueidentifier, @status tinyint = 3;
        {TeamKeyLookupSql}
        {TeamCreationResultSql}
        """;

    private const string CreateTeamSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @tid uniqueidentifier, @cid uniqueidentifier, @team_id uniqueidentifier, @status tinyint = 3;
        {TeamKeyLookupSql}

        IF @cid IS NULL
        BEGIN
            BEGIN TRY
                BEGIN TRANSACTION;

                -- The slug is a placeholder until federation gives it a meaning: the team's own id (P20 au).
                INSERT INTO dbo.teams
                    (id, home_domain, slug, name, description, is_private, archived, general_conversation_id, created_by, created_at, updated_at)
                SELECT @new_team_id, u.home_domain, LOWER(CONVERT(nvarchar(36), @new_team_id)), @name, @description, 0, 0, NULL,
                       @user_id, @now, @now
                FROM dbo.users AS u
                WHERE u.id = @user_id;

                -- The creation key lives on General's row, in the key space of groups and channels.
                INSERT INTO dbo.conversations
                    (id, type, home_domain, team_id, last_seq, last_rev, members_rev, archived, visibility, member_count,
                     created_by, create_request_id, created_at, updated_at)
                SELECT @new_general_id, 2, u.home_domain, @new_team_id, 0, 0, 1, 0, 0, 1, @user_id, @request_id, @now, @now
                FROM dbo.users AS u
                WHERE u.id = @user_id;

                UPDATE dbo.teams SET general_conversation_id = @new_general_id WHERE id = @new_team_id;

                INSERT INTO dbo.team_members (team_id, user_id, role, joined_at)
                VALUES (@new_team_id, @user_id, 1, @now);

                INSERT INTO dbo.conversation_members
                    (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
                VALUES (@new_general_id, @user_id, 2, 0, 0, 0, 0, @now, 1);

                COMMIT TRANSACTION;
                SELECT @tid = @new_team_id, @cid = @new_general_id, @status = 2;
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

                -- A concurrent request with the same key created it first (or made something else with it).
                {TeamKeyLookupSql}
                IF @cid IS NULL
                BEGIN
                    THROW;
                END;
            END CATCH;
        END;

        {TeamCreationResultSql}
        """;

    private const string UpdateTeamSql = """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @found bit, @gid uniqueidentifier, @role tinyint, @status tinyint, @grev bigint = 0,
                @name0 nvarchar(256), @desc0 nvarchar(2000), @name1 nvarchar(256), @desc1 nvarchar(2000);

        BEGIN TRANSACTION;

        SELECT @found = 1, @gid = general_conversation_id, @name0 = name, @desc0 = description
        FROM dbo.teams WITH (UPDLOCK, ROWLOCK)
        WHERE id = @team_id;
        SELECT @role = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @user_id;

        IF @found IS NULL OR @role IS NULL
        BEGIN
            SET @status = 4;
        END
        ELSE IF @role < @required
        BEGIN
            SET @status = 5;
        END
        ELSE
        BEGIN
            SET @name1 = ISNULL(@name, @name0);
            SET @desc1 = CASE WHEN @description IS NULL THEN @desc0 WHEN @description = N'' THEN NULL ELSE @description END;

            -- Ordinal, length-exact comparison: a change of case or of trailing spaces is a change.
            IF @name1 = @name0 COLLATE Latin1_General_BIN2 AND DATALENGTH(@name1) = DATALENGTH(@name0)
               AND ((@desc1 IS NULL AND @desc0 IS NULL)
                    OR (@desc1 = @desc0 COLLATE Latin1_General_BIN2 AND DATALENGTH(@desc1) = DATALENGTH(@desc0)))
            BEGIN
                SET @status = 1;
            END
            ELSE
            BEGIN
                UPDATE dbo.teams SET name = @name1, description = @desc1, updated_at = @now WHERE id = @team_id;
                SELECT @grev = members_rev FROM dbo.conversations WHERE id = @gid;
                SET @status = 0;
            END;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @grev;
        IF @status IN (0, 1)
        BEGIN
            SELECT t.id, t.name, t.description, m.role, t.general_conversation_id
            FROM dbo.teams AS t
            JOIN dbo.team_members AS m ON m.team_id = t.id AND m.user_id = @user_id
            WHERE t.id = @team_id;
        END;
        """;

    private static readonly string ListTeamMembersSql = $"""
        SET NOCOUNT ON;
        IF NOT EXISTS (SELECT 1 FROM dbo.team_members WHERE team_id = @team_id AND user_id = @user_id)
        BEGIN
            RETURN;
        END;

        SELECT TOP (@take) user_id, role
        FROM dbo.team_members
        WHERE team_id = @team_id
          AND (@after IS NULL OR {TeamSql.CanonicalOrder("user_id")} > @after)
        ORDER BY {TeamSql.CanonicalOrder("user_id")};
        """;

    private const string AddTeamMembersSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @found bit, @gid uniqueidentifier, @role tinyint, @status tinyint, @rev bigint, @last_seq bigint, @new int;
        DECLARE @add TABLE (user_id uniqueidentifier NOT NULL PRIMARY KEY);

        BEGIN TRANSACTION;

        SELECT @found = 1, @gid = general_conversation_id FROM dbo.teams WITH (UPDLOCK, ROWLOCK) WHERE id = @team_id;
        SELECT @role = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @actor_id;

        IF @found IS NULL OR @role IS NULL
        BEGIN
            SET @status = 4;
        END
        ELSE IF @role < @required
        BEGIN
            SET @status = 5;
        END
        ELSE IF NOT {TeamSql.AllUsersActive}
        BEGIN
            SET @status = 6;
        END
        ELSE
        BEGIN
            INSERT INTO @add (user_id)
            SELECT DISTINCT j.id
            FROM OPENJSON(@users) WITH (id uniqueidentifier '$') AS j
            WHERE NOT EXISTS (SELECT 1 FROM dbo.team_members AS m WHERE m.team_id = @team_id AND m.user_id = j.id);
            SET @new = @@ROWCOUNT;

            IF @new = 0
            BEGIN
                SET @status = 1;
            END
            ELSE
            BEGIN
                INSERT INTO dbo.team_members (team_id, user_id, role, joined_at)
                SELECT @team_id, a.user_id, 0, @now FROM @add AS a;

                -- K4 (b): each added user joins General (teams → conversations → conversation_members).
                SELECT @last_seq = last_seq, @rev = members_rev
                FROM dbo.conversations WITH (UPDLOCK, ROWLOCK)
                WHERE id = @gid;

                INSERT INTO dbo.conversation_members
                    (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
                SELECT @gid, a.user_id, 0, @last_seq, 0, 0, 0, @now, 1
                FROM @add AS a
                WHERE NOT EXISTS (SELECT 1 FROM dbo.conversation_members AS cm WHERE cm.conversation_id = @gid AND cm.user_id = a.user_id);
                SET @new = @@ROWCOUNT;

                IF @new > 0
                BEGIN
                    UPDATE dbo.conversations
                       SET members_rev = members_rev + 1,
                           member_count = CASE WHEN member_count IS NULL
                                               THEN (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @gid)
                                               ELSE member_count + @new END,
                           updated_at = @now
                     WHERE id = @gid;
                    SET @rev = @rev + 1;
                END;

                SET @status = 0;
            END;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @gid, @rev, a.user_id
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN @add AS a ON @status = 0;
        """;

    // The member-facing removal (@admin = 0: membership and the role apply) and the administrator's (@admin = 1: an
    // audit row instead). Every channel membership of the target in the team goes, in id order; the team's ownership
    // passes when the last owner went.
    private static readonly string RemoveTeamMemberSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @found bit, @gid uniqueidentifier, @role tinyint, @trole tinyint, @status tinyint, @team_heir uniqueidentifier,
                @cid uniqueidentifier, @next uniqueidentifier;
        {TeamSql.RemoveMemberDeclarations}
        DECLARE @todo TABLE (conversation_id uniqueidentifier NOT NULL PRIMARY KEY);
        DECLARE @changes TABLE (conversation_id uniqueidentifier NOT NULL PRIMARY KEY, members_rev bigint NOT NULL, new_owner uniqueidentifier NULL);

        BEGIN TRANSACTION;

        SELECT @found = 1, @gid = general_conversation_id FROM dbo.teams WITH (UPDLOCK, ROWLOCK) WHERE id = @team_id;
        SELECT @role = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @actor_id;

        IF @found IS NULL OR (@admin = 0 AND @role IS NULL)
        BEGIN
            SET @status = 4;
        END
        ELSE IF @admin = 0 AND @target_id <> @actor_id AND @role < @required
        BEGIN
            SET @status = 5;
        END
        ELSE
        BEGIN
            SELECT @trole = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @target_id;
            IF @trole IS NULL
            BEGIN
                SET @status = 1;
            END
            ELSE
            BEGIN
                DELETE FROM dbo.team_members WHERE team_id = @team_id AND user_id = @target_id;

                INSERT INTO @todo (conversation_id)
                SELECT cm.conversation_id
                FROM dbo.conversation_members AS cm
                JOIN dbo.conversations AS c ON c.id = cm.conversation_id
                WHERE cm.user_id = @target_id AND c.team_id = @team_id AND c.type = 2;

                SELECT TOP (1) @cid = conversation_id FROM @todo ORDER BY conversation_id;
                WHILE @cid IS NOT NULL
                BEGIN
                    {TeamSql.RemoveMember("@cid", "@target_id")}
                    INSERT INTO @changes (conversation_id, members_rev, new_owner) VALUES (@cid, @x_rev, @x_heir);

                    SET @next = NULL;
                    SELECT TOP (1) @next = conversation_id FROM @todo WHERE conversation_id > @cid ORDER BY conversation_id;
                    SET @cid = @next;
                END;

                -- The team's last owner went: the oldest member inherits (K9's rule).
                IF @trole = 1 AND NOT EXISTS (SELECT 1 FROM dbo.team_members WHERE team_id = @team_id AND role = 1)
                BEGIN
                    SELECT TOP (1) @team_heir = user_id
                    FROM dbo.team_members
                    WHERE team_id = @team_id
                    ORDER BY joined_at, {TeamSql.CanonicalOrder("user_id")};
                    IF @team_heir IS NOT NULL
                    BEGIN
                        UPDATE dbo.team_members SET role = 1 WHERE team_id = @team_id AND user_id = @team_heir;
                    END;
                END;

                IF @admin = 1
                BEGIN
                    {TeamSql.Audit}
                END;

                SET @status = 0;
            END;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @gid, @team_heir, ch.conversation_id, ch.members_rev, ch.new_owner
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN @changes AS ch ON @status = 0;
        """;

    private const string SetTeamRoleSql = """
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @found bit, @role tinyint, @trole tinyint, @status tinyint;

        BEGIN TRANSACTION;

        SELECT @found = 1 FROM dbo.teams WITH (UPDLOCK, ROWLOCK) WHERE id = @team_id;
        SELECT @role = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @actor_id;
        SELECT @trole = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @target_id;

        IF @found IS NULL OR @role IS NULL
        BEGIN
            SET @status = 4;
        END
        ELSE IF @role < @required
        BEGIN
            SET @status = 5;
        END
        ELSE IF @trole IS NULL
        BEGIN
            SET @status = 4;
        END
        ELSE IF @trole = 1 AND @new_role = 0
                AND NOT EXISTS (SELECT 1 FROM dbo.team_members WHERE team_id = @team_id AND role = 1 AND user_id <> @target_id)
        BEGIN
            -- The last owner is never made a member.
            SET @status = 5;
        END
        ELSE IF @trole = @new_role
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            UPDATE dbo.team_members SET role = @new_role WHERE team_id = @team_id AND user_id = @target_id;
            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        SELECT @status;
        """;

    // Phase one of a channel list: the visible channels' sort keys (@all = 1: every channel, for the administrator).
    // FORCESEEK keeps the seek on the team_id index (the only index a seek on team_id can use) whoever compiled the
    // plan (P20 (fu), docs/data-model.md "Erişim yolları"): compiled for a team with hundreds of channels the optimizer
    // scans all of conversations instead, and every team then pays that scan.
    private const string ChannelKeysSql = """
        SET NOCOUNT ON;
        DECLARE @found bit, @gid uniqueidentifier, @trole tinyint;
        SELECT @found = 1, @gid = general_conversation_id FROM dbo.teams WHERE id = @team_id;
        SELECT @trole = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @user_id;

        IF @found IS NULL OR (@all = 0 AND @trole IS NULL)
        BEGIN
            RETURN;
        END;

        SELECT c.id, c.title, CONVERT(bit, CASE WHEN c.id = @gid THEN 1 ELSE 0 END)
        FROM dbo.conversations AS c WITH (FORCESEEK)
        WHERE c.team_id = @team_id
          AND c.type = 2
          AND (@all = 1
               OR ISNULL(c.visibility, 0) = 0
               OR @trole = 1
               OR EXISTS (SELECT 1 FROM dbo.conversation_members AS me WHERE me.conversation_id = c.id AND me.user_id = @user_id));
        """;

    // Phase two: the channel objects of one page.
    private const string ChannelObjectsSql = $"""
        SET NOCOUNT ON;
        SELECT {TeamSql.ChannelColumns}
        FROM OPENJSON(@ids) WITH (id uniqueidentifier '$') AS j
        JOIN dbo.conversations AS ch ON ch.id = j.id
        JOIN dbo.teams AS tt ON tt.id = ch.team_id;
        """;

    private const string ChannelKeyLookupSql = """
        SELECT @cid = id FROM dbo.conversations WHERE created_by = @user_id AND create_request_id = @request_id;
        """;

    // Existing or created: the creator's sync row; "creator not member" when the key names something else or the creator left.
    private const string ChannelCreationResultSql = $"""
        IF @cid IS NULL
        BEGIN
            SELECT CONVERT(tinyint, ISNULL(@status_fail, 9));
            RETURN;
        END;

        -- A team's General carries its team's key (P20 au): never answered as a channel the key created.
        IF NOT EXISTS (SELECT 1 FROM dbo.conversations WHERE id = @cid AND team_id = @team_id AND type = 2)
           OR EXISTS (SELECT 1 FROM dbo.teams WHERE general_conversation_id = @cid)
           OR NOT EXISTS (SELECT 1 FROM dbo.conversation_members WHERE conversation_id = @cid AND user_id = @user_id)
        BEGIN
            SELECT CONVERT(tinyint, 8);
            RETURN;
        END;

        SELECT @status;
        {TeamSql.SyncRow}
        """;

    private const string FindChannelSql = $"""
        SET NOCOUNT ON;
        DECLARE @cid uniqueidentifier, @status tinyint = 3, @status_fail tinyint;
        {ChannelKeyLookupSql}
        {ChannelCreationResultSql}
        """;

    // M4 (T16): a creation is two batches in one client transaction, because the folding (NameFolding) is C#'s and the
    // name check must hold the teams row lock from the read of the titles to the insert. Phase one: the key (an existing
    // key answers as before, before any check), the teams row lock, the key again under it (a request with the same key
    // that held the lock first has committed by now), membership and the cap; then status 255 and the titles of the
    // channels the creator sees (TeamSql.VisibleChannelTitles), the transaction still open. The caller folds and compares;
    // a clash rolls back (409), otherwise phase two inserts in the same transaction.
    private const string CreateChannelCheckSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @cid uniqueidentifier, @status tinyint = 3, @status_fail tinyint, @found bit, @team_role tinyint, @count int,
                @gid uniqueidentifier, @self uniqueidentifier;
        {ChannelKeyLookupSql}

        IF @cid IS NULL
        BEGIN
            SELECT @found = 1, @gid = general_conversation_id FROM dbo.teams WITH (UPDLOCK, ROWLOCK) WHERE id = @team_id;
            {ChannelKeyLookupSql}
        END;

        IF @cid IS NULL
        BEGIN
            SELECT @team_role = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @user_id;
            IF @found IS NULL OR @team_role IS NULL
            BEGIN
                SET @status_fail = 4;
            END
            ELSE
            BEGIN
                -- P5: the cap counts every channel of the team (archived ones and General too), along the filtered index.
                SELECT @count = COUNT(*) FROM dbo.conversations WHERE team_id = @team_id;
                IF @count >= @max_channels
                BEGIN
                    SET @status_fail = 7;
                END;
            END;

            IF @status_fail IS NULL
            BEGIN
                SELECT CONVERT(tinyint, 255);
                {TeamSql.VisibleChannelTitles}
                RETURN;
            END;
        END;

        {ChannelCreationResultSql}
        """;

    // Phase two of a creation, in phase one's transaction (the teams row is still locked by it).
    private const string CreateChannelInsertSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @cid uniqueidentifier, @status tinyint = 2, @status_fail tinyint;

        INSERT INTO dbo.conversations
            (id, type, home_domain, team_id, title, topic, last_seq, last_rev, members_rev, archived, visibility,
             member_count, created_by, create_request_id, created_at, updated_at)
        SELECT @new_id, 2, t.home_domain, @team_id, @title, @topic, 0, 0, 1, 0, @visibility, 1,
               @user_id, @request_id, @now, @now
        FROM dbo.teams AS t
        WHERE t.id = @team_id;

        INSERT INTO dbo.conversation_members
            (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
        VALUES (@new_id, @user_id, 2, 0, 0, 0, 0, @now, 1);

        SET @cid = @new_id;
        {ChannelCreationResultSql}
        """;

    private const string JoinChannelSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @status tinyint, @cid uniqueidentifier = @channel_id, @user_id uniqueidentifier = @actor_id;

        BEGIN TRANSACTION;
        {TeamSql.ChannelPrelude}

        IF @locked IS NULL OR @team_role IS NULL
        BEGIN
            SET @status = 4;
        END
        ELSE IF @role IS NOT NULL
        BEGIN
            -- P15 (b): already a member (public or private): no change.
            SET @status = 1;
        END
        ELSE IF @visibility = 1
        BEGIN
            -- P4: the team owner sees the private channel but cannot add itself; anyone else does not see it.
            SET @status = CASE WHEN @team_role = 1 THEN 5 ELSE 4 END;
        END
        ELSE
        BEGIN
            INSERT INTO dbo.conversation_members
                (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
            VALUES (@channel_id, @actor_id, 0, @last_seq, 0, 0, 0, @now, 1);

            UPDATE dbo.conversations
               SET members_rev = members_rev + 1,
                   member_count = CASE WHEN member_count IS NULL
                                       THEN (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @channel_id)
                                       ELSE member_count + 1 END,
                   updated_at = @now
             WHERE id = @channel_id;
            SET @rev = @rev + 1;
            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @rev;
        IF @status IN (0, 1)
        BEGIN
            {TeamSql.SyncRow}
        END;
        """;

    private static readonly string LeaveChannelSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @status tinyint;
        {TeamSql.RemoveMemberDeclarations}

        BEGIN TRANSACTION;
        {TeamSql.ChannelPrelude}

        IF @locked IS NULL OR @role IS NULL
        BEGIN
            SET @status = 4;
        END
        ELSE IF @general = 1
        BEGIN
            SET @status = 5;
        END
        ELSE
        BEGIN
            {TeamSql.RemoveMember("@channel_id", "@actor_id")}
            SET @rev = @x_rev;
            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @rev, @x_heir;
        """;

    private const string AddChannelMembersSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @status tinyint, @new int;
        DECLARE @add TABLE (user_id uniqueidentifier NOT NULL PRIMARY KEY);

        BEGIN TRANSACTION;
        {TeamSql.ChannelPrelude}
        {TeamSql.Permits}

        IF @locked IS NULL OR (@role IS NULL AND ISNULL(@team_role, 0) <> 1)
        BEGIN
            SET @status = 4;
        END
        ELSE IF @role IS NULL OR @permitted = 0
        BEGIN
            -- P4, P13 (a): member writes need channel membership; then the effective role.
            SET @status = 5;
        END
        ELSE IF NOT {TeamSql.AllUsersActive}
             OR EXISTS (SELECT 1 FROM OPENJSON(@users) WITH (id uniqueidentifier '$') AS j
                        WHERE NOT EXISTS (SELECT 1 FROM dbo.team_members AS m WHERE m.team_id = @team_id AND m.user_id = j.id))
        BEGIN
            SET @status = 6;
        END
        ELSE
        BEGIN
            INSERT INTO @add (user_id)
            SELECT DISTINCT j.id
            FROM OPENJSON(@users) WITH (id uniqueidentifier '$') AS j
            WHERE NOT EXISTS (SELECT 1 FROM dbo.conversation_members AS cm WHERE cm.conversation_id = @channel_id AND cm.user_id = j.id);
            SET @new = @@ROWCOUNT;

            IF @new = 0
            BEGIN
                SET @status = 1;
            END
            ELSE
            BEGIN
                INSERT INTO dbo.conversation_members
                    (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
                SELECT @channel_id, a.user_id, 0, @last_seq, 0, 0, 0, @now, 1
                FROM @add AS a;

                UPDATE dbo.conversations
                   SET members_rev = members_rev + 1,
                       member_count = CASE WHEN member_count IS NULL
                                           THEN (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @channel_id)
                                           ELSE member_count + @new END,
                       updated_at = @now
                 WHERE id = @channel_id;
                SET @rev = @rev + 1;
                SET @status = 0;
            END;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @rev, a.user_id
        FROM (SELECT 1 AS one) AS x
        LEFT JOIN @add AS a ON @status = 0;
        """;

    // The member-facing removal of another member (@admin = 0) and the administrator's (@admin = 1: no role, the stored
    // owner too, P20 av, an audit row). The caller itself as the target is a leave. A removed stored owner's ownership
    // passes to the oldest member (@x_heir), who is told (P20 as).
    private static readonly string RemoveChannelMemberSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @status tinyint, @trole tinyint;
        {TeamSql.RemoveMemberDeclarations}

        BEGIN TRANSACTION;
        {TeamSql.ChannelPrelude}
        {TeamSql.Permits}
        SELECT @trole = role FROM dbo.conversation_members WHERE conversation_id = @channel_id AND user_id = @target_id;

        IF @locked IS NULL OR (@admin = 0 AND @role IS NULL AND ISNULL(@team_role, 0) <> 1)
        BEGIN
            SET @status = 4;
        END
        ELSE IF @admin = 0 AND @role IS NULL
        BEGIN
            SET @status = 5;
        END
        ELSE IF @general = 1
        BEGIN
            -- Nobody leaves or is removed from General but by leaving the team.
            SET @status = 5;
        END
        ELSE IF @admin = 0 AND @target_id <> @actor_id AND (@permitted = 0 OR @trole = 2)
        BEGIN
            -- P15 (a): the stored owner is never removed through this endpoint.
            SET @status = 5;
        END
        ELSE IF @trole IS NULL
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            {TeamSql.RemoveMember("@channel_id", "@target_id")}
            SET @rev = @x_rev;
            IF @admin = 1
            BEGIN
                {TeamSql.Audit}
            END;

            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @rev, @x_heir, @team_id, @gid;
        """;

    private const string SetChannelRoleSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @status tinyint, @trole tinyint;

        BEGIN TRANSACTION;
        {TeamSql.ChannelPrelude}
        {TeamSql.Permits}
        SELECT @trole = role FROM dbo.conversation_members WHERE conversation_id = @channel_id AND user_id = @target_id;

        IF @locked IS NULL OR (@role IS NULL AND ISNULL(@team_role, 0) <> 1)
        BEGIN
            SET @status = 4;
        END
        ELSE IF @role IS NULL OR @permitted = 0
        BEGIN
            SET @status = 5;
        END
        ELSE IF @trole IS NULL
        BEGIN
            SET @status = 4;
        END
        ELSE IF @trole = 2 OR @target_id = @actor_id
        BEGIN
            SET @status = 5;
        END
        ELSE IF @trole = @new_role
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            UPDATE dbo.conversation_members SET role = @new_role WHERE conversation_id = @channel_id AND user_id = @target_id;
            UPDATE dbo.conversations SET members_rev = members_rev + 1, updated_at = @now WHERE id = @channel_id;
            SET @rev = @rev + 1;
            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @rev;
        """;

    // The member-facing update (@admin = 0) and the administrator's archive (@admin = 1: no role, an audit row).
    private const string UpdateChannelSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @status tinyint, @title0 nvarchar(2000), @topic0 nvarchar(2000), @title1 nvarchar(2000), @topic1 nvarchar(2000), @archived1 bit;
        DECLARE @cid uniqueidentifier = @channel_id, @user_id uniqueidentifier = @actor_id;

        BEGIN TRANSACTION;
        {TeamSql.ChannelPrelude}
        {TeamSql.Permits}

        IF @locked IS NULL OR (@admin = 0 AND @role IS NULL AND ISNULL(@team_role, 0) <> 1)
        BEGIN
            SET @status = 4;
        END
        ELSE IF (@admin = 0 AND @permitted = 0) OR (@general = 1 AND (@title IS NOT NULL OR @archived_new IS NOT NULL))
        BEGIN
            SET @status = 5;
        END
        ELSE
        BEGIN
            SELECT @title0 = title, @topic0 = topic FROM dbo.conversations WHERE id = @channel_id;
            SET @title1 = ISNULL(@title, @title0);
            SET @topic1 = CASE WHEN @topic IS NULL THEN @topic0 WHEN @topic = N'' THEN NULL ELSE @topic END;
            SET @archived1 = ISNULL(@archived_new, @archived);

            IF ((@title1 IS NULL AND @title0 IS NULL)
                OR (@title1 = @title0 COLLATE Latin1_General_BIN2 AND DATALENGTH(@title1) = DATALENGTH(@title0)))
               AND ((@topic1 IS NULL AND @topic0 IS NULL)
                    OR (@topic1 = @topic0 COLLATE Latin1_General_BIN2 AND DATALENGTH(@topic1) = DATALENGTH(@topic0)))
               AND @archived1 = @archived
            BEGIN
                SET @status = 1;
            END
            ELSE
            BEGIN
                UPDATE dbo.conversations
                   SET title = @title1, topic = @topic1, archived = @archived1, updated_at = @now
                 WHERE id = @channel_id;
                IF @admin = 1
                BEGIN
                    {TeamSql.Audit}
                END;

                SET @status = 0;
            END;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @rev, @team_id, @gid;
        IF @status IN (0, 1)
        BEGIN
            SELECT {TeamSql.ChannelColumns}
            FROM dbo.conversations AS ch
            JOIN dbo.teams AS tt ON tt.id = ch.team_id
            WHERE ch.id = @channel_id;
        END;
        """;

    // M4 (T16): phase one of a member's update that carries a title, in a client transaction that phase two (the update
    // above, unchanged) continues: the locks and checks of the update; when it would pass them and the title differs from
    // the stored one (ordinal), 1 and the titles of the other channels the caller sees, else 0 (phase two answers as
    // before). The caller folds and compares; a clash rolls back (409).
    private const string UpdateChannelTitleCheckSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @title0 nvarchar(2000), @check bit = 0, @self uniqueidentifier = @channel_id, @user_id uniqueidentifier = @actor_id;
        {TeamSql.ChannelPrelude}
        {TeamSql.Permits}

        IF @locked IS NOT NULL AND (@role IS NOT NULL OR @team_role = 1) AND @permitted = 1 AND @general = 0
        BEGIN
            SELECT @title0 = title FROM dbo.conversations WHERE id = @channel_id;
            IF NOT (@title0 IS NOT NULL AND @title = @title0 COLLATE Latin1_General_BIN2 AND DATALENGTH(@title) = DATALENGTH(@title0))
            BEGIN
                SET @check = 1;
            END;
        END;

        SELECT @check;
        IF @check = 1
        BEGIN
            {TeamSql.VisibleChannelTitles}
        END;
        """;

    private const string UpdateSettingsSql = $"""
        SET NOCOUNT ON;
        DECLARE @status tinyint;
        UPDATE dbo.conversation_members
           SET muted = ISNULL(@muted, muted), notify_level = ISNULL(@notify_level, notify_level)
         WHERE conversation_id = @cid AND user_id = @user_id
           AND (muted <> ISNULL(@muted, muted) OR notify_level <> ISNULL(@notify_level, notify_level));

        IF @@ROWCOUNT > 0
        BEGIN
            SET @status = 0;
        END
        ELSE IF EXISTS (SELECT 1 FROM dbo.conversation_members WHERE conversation_id = @cid AND user_id = @user_id)
        BEGIN
            SET @status = 1;
        END
        ELSE
        BEGIN
            SET @status = 4;
        END;

        SELECT @status;
        IF @status IN (0, 1)
        BEGIN
            {TeamSql.SyncRow}
        END;
        """;

    private const string TeamAccessSql = """
        SET NOCOUNT ON;
        SELECT t.id, t.general_conversation_id, a.role, b.role,
               CASE WHEN @target_id IS NULL THEN 0
                    ELSE (SELECT COUNT(*) FROM (SELECT TOP (2) 1 AS one FROM dbo.team_members AS o
                                                WHERE o.team_id = t.id AND o.role = 1) AS owners) END
        FROM dbo.teams AS t
        LEFT JOIN dbo.team_members AS a ON a.team_id = t.id AND a.user_id = @user_id
        LEFT JOIN dbo.team_members AS b ON b.team_id = t.id AND b.user_id = @target_id
        WHERE t.id = @team_id;
        """;

    private const string ChannelAccessSql = """
        SET NOCOUNT ON;
        SELECT c.id, c.team_id, CONVERT(bit, CASE WHEN t.general_conversation_id = c.id THEN 1 ELSE 0 END),
               ISNULL(c.visibility, 0), c.archived, tmr.role, me.role, tg.role
        FROM dbo.conversations AS c
        JOIN dbo.teams AS t ON t.id = c.team_id
        LEFT JOIN dbo.team_members AS tmr ON tmr.team_id = c.team_id AND tmr.user_id = @user_id
        LEFT JOIN dbo.conversation_members AS me ON me.conversation_id = c.id AND me.user_id = @user_id
        LEFT JOIN dbo.conversation_members AS tg ON tg.conversation_id = c.id AND tg.user_id = @target_id
        WHERE c.id = @channel_id AND c.type = 2;
        """;

    private const string AdminTeamKeysSql = """
        SET NOCOUNT ON;
        SELECT id, name, general_conversation_id FROM dbo.teams;
        """;

    private const string AdminTeamCountsSql = """
        SET NOCOUNT ON;
        SELECT j.id,
               (SELECT COUNT(*) FROM dbo.team_members AS m WHERE m.team_id = j.id AND m.role = 1),
               (SELECT COUNT(*) FROM dbo.team_members AS m WHERE m.team_id = j.id)
        FROM OPENJSON(@ids) WITH (id uniqueidentifier '$') AS j;
        """;

    // P20 (b): the administrator's member list of a team (team roles) or of one public channel of it (stored channel
    // roles), by the canonical id string as the member-facing team list (P20 aw). Status 0 ok, 1 not found, 2 private:
    // a private channel's member rows are never read. A channel's visibility never changes, so no lock is needed.
    private static readonly string AdminMembersSql = $"""
        SET NOCOUNT ON;
        DECLARE @found bit, @in_team bit, @visibility tinyint;
        SELECT @found = 1 FROM dbo.teams WHERE id = @team_id;
        IF @found IS NULL
        BEGIN
            SELECT CONVERT(tinyint, 1);
            RETURN;
        END;

        IF @channel_id IS NULL
        BEGIN
            SELECT CONVERT(tinyint, 0);
            SELECT TOP (@take) user_id, role
            FROM dbo.team_members
            WHERE team_id = @team_id
              AND (@after IS NULL OR {TeamSql.CanonicalOrder("user_id")} > @after)
            ORDER BY {TeamSql.CanonicalOrder("user_id")};
            RETURN;
        END;

        SELECT @in_team = 1, @visibility = ISNULL(visibility, 0)
        FROM dbo.conversations
        WHERE id = @channel_id AND type = 2 AND team_id = @team_id;
        IF @in_team IS NULL
        BEGIN
            SELECT CONVERT(tinyint, 1);
            RETURN;
        END;

        IF @visibility = 1
        BEGIN
            SELECT CONVERT(tinyint, 2);
            RETURN;
        END;

        SELECT CONVERT(tinyint, 0);
        SELECT TOP (@take) user_id, role
        FROM dbo.conversation_members
        WHERE conversation_id = @channel_id
          AND (@after IS NULL OR {TeamSql.CanonicalOrder("user_id")} > @after)
        ORDER BY {TeamSql.CanonicalOrder("user_id")};
        """;

    private const string AssignTeamOwnerSql = $"""
        SET XACT_ABORT ON;
        SET NOCOUNT ON;
        DECLARE @found bit, @gid uniqueidentifier, @trole tinyint, @status tinyint, @rev bigint, @last_seq bigint, @joined bit = 0;

        BEGIN TRANSACTION;

        SELECT @found = 1, @gid = general_conversation_id FROM dbo.teams WITH (UPDLOCK, ROWLOCK) WHERE id = @team_id;
        SELECT @trole = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @target_id;

        IF @found IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.users WHERE id = @target_id AND state = 0)
        BEGIN
            SET @status = 4;
        END
        ELSE IF EXISTS (SELECT 1 FROM dbo.team_members WHERE team_id = @team_id AND role = 1)
        BEGIN
            -- P20 (c): only a team without an owner gets one this way.
            SET @status = 5;
        END
        ELSE
        BEGIN
            IF @trole IS NULL
            BEGIN
                INSERT INTO dbo.team_members (team_id, user_id, role, joined_at) VALUES (@team_id, @target_id, 1, @now);

                SELECT @last_seq = last_seq, @rev = members_rev
                FROM dbo.conversations WITH (UPDLOCK, ROWLOCK)
                WHERE id = @gid;

                IF NOT EXISTS (SELECT 1 FROM dbo.conversation_members WHERE conversation_id = @gid AND user_id = @target_id)
                BEGIN
                    INSERT INTO dbo.conversation_members
                        (conversation_id, user_id, role, last_read_seq, mention_count, muted, notify_level, joined_at, visible_from_seq)
                    VALUES (@gid, @target_id, 0, @last_seq, 0, 0, 0, @now, 1);

                    UPDATE dbo.conversations
                       SET members_rev = members_rev + 1,
                           member_count = CASE WHEN member_count IS NULL
                                               THEN (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = @gid)
                                               ELSE member_count + 1 END,
                           updated_at = @now
                     WHERE id = @gid;
                    SET @rev = @rev + 1;
                    SET @joined = 1;
                END;
            END
            ELSE
            BEGIN
                UPDATE dbo.team_members SET role = 1 WHERE team_id = @team_id AND user_id = @target_id;
            END;

            {TeamSql.Audit}
            SET @status = 0;
        END;

        COMMIT TRANSACTION;

        SELECT @status, @gid, @rev, @joined;
        """;

    // --- ITeamStore ------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public Task<IReadOnlyList<TeamRecord>> ListTeamsAsync(Guid userId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ListTeamsSql,
            command => ChatSql.AddGuid(command, "@user_id", userId),
            static async (command, ct) =>
            {
                var teams = new List<TeamRecord>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                while (await reader.ReadAsync(ct))
                {
                    teams.Add(ReadTeam(reader, 0));
                }

                return (IReadOnlyList<TeamRecord>)teams;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<TeamRecord?> GetTeamAsync(Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            GetTeamSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@user_id", userId);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                return await reader.ReadAsync(ct) ? ReadTeam(reader, 0) : null;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<TeamCreateResult> FindTeamCreationAsync(Guid creatorId, Guid requestId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            FindTeamSql,
            command => AddTeamKey(command, creatorId, requestId),
            (command, ct) => ReadTeamCreationAsync(command, creatorId, ct),
            cancellationToken);

    /// <inheritdoc />
    public Task<TeamCreateResult> CreateTeamAsync(TeamCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            CreateTeamSql,
            command =>
            {
                AddTeamKey(command, request.CreatorId, request.RequestId);
                ChatSql.AddGuid(command, "@new_team_id", SequentialGuid.Next());
                ChatSql.AddGuid(command, "@new_general_id", SequentialGuid.Next());
                AddText(command, "@name", request.Name, 256);
                AddText(command, "@description", request.Description, TextUnits);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            (command, ct) => ReadTeamCreationAsync(command, request.CreatorId, ct),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TeamWriteResult> UpdateTeamAsync(TeamUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            UpdateTeamSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", request.TeamId);
                ChatSql.AddGuid(command, "@user_id", request.ActorId);
                AddText(command, "@name", request.Name, 256);
                AddText(command, "@description", request.Description, TextUnits);
                AddRole(command, "@required", (byte)request.RequiredRole);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                var status = (TeamOutcomeStatus)reader.GetByte(0);
                long generalRev = reader.GetInt64(1);
                TeamRecord? team = null;
                if (await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
                {
                    team = ReadTeam(reader, 0);
                }

                return new TeamWriteResult(status, team, generalRev);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TeamMembersPage?> ListTeamMembersAsync(Guid teamId, Guid userId, Guid? afterUserId, int limit, CancellationToken cancellationToken)
    {
        int take = Math.Clamp(limit, 1, Core.Configuration.TeamsOptions.MemberPageMaxLimit);
        return ChatSql.RunAsync(
            connections,
            ListTeamMembersSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@user_id", userId);
                ChatSql.AddInt32(command, "@take", take + 1);
                command.Parameters.Add("@after", SqlDbType.NVarChar, 36).Value = afterUserId is { } after ? after.ToString("D") : DBNull.Value;
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                if (reader.FieldCount == 0)
                {
                    return null;
                }

                var members = new List<TeamMemberRecord>();
                while (await reader.ReadAsync(ct))
                {
                    members.Add(new TeamMemberRecord(reader.GetGuid(0), (TeamMemberRole)reader.GetByte(1)));
                }

                Guid? next = null;
                if (members.Count > take)
                {
                    members.RemoveAt(members.Count - 1);
                    next = members[^1].UserId;
                }

                return (TeamMembersPage?)new TeamMembersPage(members, next);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TeamMemberChangeResult> AddTeamMembersAsync(Guid teamId, Guid actorId, IReadOnlyCollection<Guid> userIds, TeamMemberRole requiredRole, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            AddTeamMembersSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@actor_id", actorId);
                ChatSql.AddIdArray(command, "@users", userIds);
                AddRole(command, "@required", (byte)requiredRole);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                var status = TeamOutcomeStatus.NotFound;
                Guid general = Guid.Empty;
                long rev = 0;
                var added = new List<Guid>();
                while (await reader.ReadAsync(ct))
                {
                    status = (TeamOutcomeStatus)reader.GetByte(0);
                    general = ChatSql.GetGuidOrNull(reader, 1) ?? Guid.Empty;
                    rev = ChatSql.GetInt64OrZero(reader, 2);
                    if (ChatSql.GetGuidOrNull(reader, 3) is { } user)
                    {
                        added.Add(user);
                    }
                }

                return status == TeamOutcomeStatus.Changed
                    ? new TeamMemberChangeResult(status, added, [new ChannelMembershipChange(general, rev, added, [])], [])
                    : new TeamMemberChangeResult(status, [], [], []);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TeamMemberChangeResult> RemoveTeamMemberAsync(Guid teamId, Guid actorId, Guid targetUserId, TeamMemberRole requiredRole, CancellationToken cancellationToken)
    {
        TeamRemoval removal = await RunTeamRemovalAsync(teamId, actorId, targetUserId, requiredRole, audit: null, cancellationToken);
        return new TeamMemberChangeResult(removal.Status, [], removal.Changes, removal.Heir is { } heir ? [heir] : []);
    }

    /// <inheritdoc />
    public Task<TeamMemberChangeResult> SetTeamRoleAsync(Guid teamId, Guid actorId, Guid targetUserId, TeamMemberRole role, TeamMemberRole requiredRole, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            SetTeamRoleSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@actor_id", actorId);
                ChatSql.AddGuid(command, "@target_id", targetUserId);
                AddRole(command, "@new_role", (byte)role);
                AddRole(command, "@required", (byte)requiredRole);
            },
            async (command, ct) =>
            {
                var status = (TeamOutcomeStatus)await ScalarByteAsync(command, ct);
                return new TeamMemberChangeResult(status, [], [], status == TeamOutcomeStatus.Changed ? [targetUserId] : []);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<ChannelPage?> ListChannelsAsync(Guid teamId, Guid userId, ChannelListCursor? after, int limit, CancellationToken cancellationToken) =>
        ListChannelPageAsync(teamId, userId, all: false, after, limit, cancellationToken);

    /// <inheritdoc />
    public Task<ChannelCreateResult> FindChannelCreationAsync(Guid teamId, Guid creatorId, Guid requestId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            FindChannelSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@user_id", creatorId);
                ChatSql.AddGuid(command, "@request_id", requestId);
            },
            (command, ct) => ReadChannelCreationAsync(command, creatorId, ct),
            cancellationToken);

    /// <inheritdoc />
    public async Task<ChannelCreateResult> CreateChannelAsync(ChannelCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DateTime now = SqlTime.UtcNow(timeProvider);
        string folded = NameFolding.Fold(request.Title);

        ChannelCreateResult? result = await ChatSql.RunAsync(
            connections,
            CreateChannelCheckSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", request.TeamId);
                ChatSql.AddGuid(command, "@user_id", request.CreatorId);
                ChatSql.AddGuid(command, "@request_id", request.RequestId);
                ChatSql.AddGuid(command, "@new_id", SequentialGuid.Next());
                AddText(command, "@title", request.Title, 2000);
                AddText(command, "@topic", request.Topic, TextUnits);
                AddRole(command, "@visibility", (byte)request.Visibility);
                ChatSql.AddInt32(command, "@max_channels", request.MaxChannelsPerTeam);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                await using var transaction = (SqlTransaction)await command.Connection.BeginTransactionAsync(ct);
                command.Transaction = transaction;

                ChannelCreateResult? answered;
                bool clash;
                await using (SqlDataReader reader = await command.ExecuteReaderAsync(ct))
                {
                    await reader.ReadAsync(ct);
                    byte status = reader.GetByte(0);
                    if (status != CheckPassed)
                    {
                        answered = await ReadChannelCreationAsync(reader, status, request.CreatorId, ct);
                        clash = false;
                    }
                    else
                    {
                        answered = null;
                        clash = await reader.NextResultAsync(ct) && await AnyTitleFoldsToAsync(reader, folded, ct);
                    }
                }

                if (answered is not null)
                {
                    await transaction.CommitAsync(ct);
                    return answered;
                }

                if (clash)
                {
                    await transaction.RollbackAsync(ct);
                    return new ChannelCreateResult(TeamOutcomeStatus.Conflict, null);
                }

                command.CommandText = CreateChannelInsertSql;
                ChannelCreateResult created;
                try
                {
                    await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                    await reader.ReadAsync(ct);
                    created = await ReadChannelCreationAsync(reader, reader.GetByte(0), request.CreatorId, ct);
                }
                catch (SqlException ex) when (ChatSql.IsUniqueViolation(ex))
                {
                    // The same key, used at the same moment for a channel of another team (whose lock this request does
                    // not hold), was inserted first; the transaction is gone (XACT_ABORT). The key's owner answers below.
                    return null;
                }

                await transaction.CommitAsync(ct);
                return created;
            },
            cancellationToken);

        if (result is not null)
        {
            return result;
        }

        ChannelCreateResult existing = await FindChannelCreationAsync(request.TeamId, request.CreatorId, request.RequestId, cancellationToken);
        return existing.Status == TeamOutcomeStatus.Absent
            ? throw new InvalidOperationException("A channel creation hit a unique key that no channel creation holds.")
            : existing;
    }

    /// <inheritdoc />
    public Task<ChannelMemberChangeResult> JoinChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);
        return ChatSql.RunAsync(
            connections,
            JoinChannelSql,
            command =>
            {
                AddChannelActor(command, channelId, userId);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                var status = (TeamOutcomeStatus)reader.GetByte(0);
                long rev = ChatSql.GetInt64OrZero(reader, 1);
                SyncConversationRecord? row = null;
                if (await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
                {
                    row = SqlConversationReader.ReadSyncRow(reader, userId);
                }

                return new ChannelMemberChangeResult(status, rev, status == TeamOutcomeStatus.Changed ? [userId] : [], [], row);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ChannelMemberChangeResult> LeaveChannelAsync(Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);
        return ChatSql.RunAsync(
            connections,
            LeaveChannelSql,
            command =>
            {
                AddChannelActor(command, channelId, userId);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                await reader.ReadAsync(ct);
                var status = (TeamOutcomeStatus)reader.GetByte(0);
                return new ChannelMemberChangeResult(
                    status,
                    ChatSql.GetInt64OrZero(reader, 1),
                    [],
                    status == TeamOutcomeStatus.Changed ? [userId] : [],
                    NewOwnerId: ChatSql.GetGuidOrNull(reader, 2));
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<ChannelMemberChangeResult> AddChannelMembersAsync(Guid channelId, Guid actorId, IReadOnlyCollection<Guid> userIds, ConversationRoleRequirement required, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        ArgumentNullException.ThrowIfNull(required);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            AddChannelMembersSql,
            command =>
            {
                AddChannelActor(command, channelId, actorId);
                AddRequirement(command, required);
                ChatSql.AddIdArray(command, "@users", userIds);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                var status = TeamOutcomeStatus.NotFound;
                long rev = 0;
                var added = new List<Guid>();
                while (await reader.ReadAsync(ct))
                {
                    status = (TeamOutcomeStatus)reader.GetByte(0);
                    rev = ChatSql.GetInt64OrZero(reader, 1);
                    if (ChatSql.GetGuidOrNull(reader, 2) is { } user)
                    {
                        added.Add(user);
                    }
                }

                return new ChannelMemberChangeResult(status, rev, added, []);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ChannelMemberChangeResult> RemoveChannelMemberAsync(Guid channelId, Guid actorId, Guid targetUserId, ConversationRoleRequirement required, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(required);
        ChannelRemoval removal = await RunChannelRemovalAsync(channelId, actorId, targetUserId, required, audit: null, cancellationToken);
        return new ChannelMemberChangeResult(
            removal.Status,
            removal.MembersRev,
            [],
            removal.Status == TeamOutcomeStatus.Changed ? [targetUserId] : [],
            NewOwnerId: removal.Heir);
    }

    /// <inheritdoc />
    public Task<ChannelMemberChangeResult> SetChannelRoleAsync(Guid channelId, Guid actorId, Guid targetUserId, ConversationRole role, ConversationRoleRequirement required, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(required);
        DateTime now = SqlTime.UtcNow(timeProvider);

        return ChatSql.RunAsync(
            connections,
            SetChannelRoleSql,
            command =>
            {
                AddChannelActor(command, channelId, actorId);
                AddRequirement(command, required);
                ChatSql.AddGuid(command, "@target_id", targetUserId);
                AddRole(command, "@new_role", (byte)role);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                await reader.ReadAsync(ct);
                return new ChannelMemberChangeResult((TeamOutcomeStatus)reader.GetByte(0), ChatSql.GetInt64OrZero(reader, 1), [], []);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ChannelWriteResult> UpdateChannelAsync(ChannelUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ChannelUpdate update = await RunChannelUpdateAsync(request.ChannelId, request.ActorId, request.Title, request.Topic, request.Archived, request.Required, audit: null, cancellationToken);
        return new ChannelWriteResult(update.Status, update.Channel, update.MembersRev);
    }

    /// <summary>Phase one's status when the creation may go on to the name check (no protocol status uses it).</summary>
    private const byte CheckPassed = 255;

    /// <summary>
    /// Whether a title of the result set <paramref name="reader"/> is positioned on (one title column) folds to
    /// <paramref name="folded"/> (ordinal). Reads every row, so the time spent depends on the number of visible channels
    /// only, never on where a match stands.
    /// </summary>
    private static async Task<bool> AnyTitleFoldsToAsync(SqlDataReader reader, string folded, CancellationToken cancellationToken)
    {
        bool clash = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            clash |= string.Equals(NameFolding.Fold(reader.GetString(0)), folded, StringComparison.Ordinal);
        }

        return clash;
    }

    /// <inheritdoc />
    public Task<SettingsWriteResult> UpdateSettingsAsync(Guid conversationId, Guid userId, bool? muted, NotifyLevel? notifyLevel, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            UpdateSettingsSql,
            command =>
            {
                ChatSql.AddGuid(command, "@cid", conversationId);
                ChatSql.AddGuid(command, "@user_id", userId);
                command.Parameters.Add("@muted", SqlDbType.Bit).Value = muted.HasValue ? muted.Value : DBNull.Value;
                command.Parameters.Add("@notify_level", SqlDbType.TinyInt).Value = notifyLevel.HasValue ? (byte)notifyLevel.Value : DBNull.Value;
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                var status = (TeamOutcomeStatus)reader.GetByte(0);
                SyncConversationRecord? row = null;
                if (await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
                {
                    row = SqlConversationReader.ReadSyncRow(reader, userId);
                }

                return new SettingsWriteResult(status, row);
            },
            cancellationToken);

    // --- ITeamAccessReader -----------------------------------------------------------------------------------------

    /// <inheritdoc />
    public Task<TeamAccess?> ReadTeamAccessAsync(Guid teamId, Guid userId, Guid? targetUserId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            TeamAccessSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@user_id", userId);
                command.Parameters.Add("@target_id", SqlDbType.UniqueIdentifier).Value = targetUserId.HasValue ? targetUserId.Value : DBNull.Value;
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    return null;
                }

                return (TeamAccess?)new TeamAccess(
                    reader.GetGuid(0),
                    ChatSql.GetGuidOrNull(reader, 1) ?? Guid.Empty,
                    (TeamMemberRole?)GetByteOrNull(reader, 2),
                    (TeamMemberRole?)GetByteOrNull(reader, 3),
                    reader.GetInt32(4));
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<ChannelAccess?> ReadChannelAccessAsync(Guid channelId, Guid userId, Guid? targetUserId, CancellationToken cancellationToken) =>
        ChatSql.RunAsync(
            connections,
            ChannelAccessSql,
            command =>
            {
                ChatSql.AddGuid(command, "@channel_id", channelId);
                ChatSql.AddGuid(command, "@user_id", userId);
                command.Parameters.Add("@target_id", SqlDbType.UniqueIdentifier).Value = targetUserId.HasValue ? targetUserId.Value : DBNull.Value;
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    return null;
                }

                return (ChannelAccess?)new ChannelAccess(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetBoolean(2),
                    (ChannelVisibility)reader.GetByte(3),
                    reader.GetBoolean(4),
                    (TeamMemberRole?)GetByteOrNull(reader, 5),
                    (ConversationRole?)GetByteOrNull(reader, 6),
                    (ConversationRole?)GetByteOrNull(reader, 7));
            },
            cancellationToken);

    // --- ITeamModerationStore --------------------------------------------------------------------------------------

    /// <inheritdoc />
    async Task<AdminTeamPage> ITeamModerationStore.ListTeamsAsync(AdminTeamCursor? after, int limit, CancellationToken cancellationToken)
    {
        int take = Math.Max(1, limit);

        // Every team's sort key (folded name, then the canonical id string), sorted and paged in memory: the folding is
        // the directory's (NameFolding), which SQL cannot compute. One row of three columns per team.
        List<(Guid Id, string Name, string Folded, Guid General)> keys = await ChatSql.RunAsync(
            connections,
            AdminTeamKeysSql,
            static _ => { },
            static async (command, ct) =>
            {
                var rows = new List<(Guid, string, string, Guid)>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                while (await reader.ReadAsync(ct))
                {
                    string name = reader.GetString(1);
                    rows.Add((reader.GetGuid(0), name, NameFolding.Fold(name), ChatSql.GetGuidOrNull(reader, 2) ?? Guid.Empty));
                }

                return rows;
            },
            cancellationToken);

        keys.Sort(static (a, b) => CompareKeys(a.Folded, a.Id, b.Folded, b.Id));
        var page = keys
            .Where(k => after is null || CompareKeys(k.Folded, k.Id, after.FoldedName, after.Id) > 0)
            .Take(take + 1)
            .ToList();
        AdminTeamCursor? next = null;
        if (page.Count > take)
        {
            page.RemoveAt(page.Count - 1);
            next = new AdminTeamCursor(page[^1].Folded, page[^1].Id);
        }

        if (page.Count == 0)
        {
            return new AdminTeamPage([], null);
        }

        Dictionary<Guid, (int Owners, int Members)> counts = await ChatSql.RunAsync(
            connections,
            AdminTeamCountsSql,
            command => ChatSql.AddIdArray(command, "@ids", page.Select(p => p.Id)),
            static async (command, ct) =>
            {
                var result = new Dictionary<Guid, (int, int)>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                while (await reader.ReadAsync(ct))
                {
                    result[reader.GetGuid(0)] = (reader.GetInt32(1), reader.GetInt32(2));
                }

                return result;
            },
            cancellationToken);

        var teams = new List<AdminTeamRecord>(page.Count);
        foreach ((Guid id, string name, _, Guid general) in page)
        {
            (int owners, int members) = counts.GetValueOrDefault(id);
            teams.Add(new AdminTeamRecord(id, name, owners, members, general));
        }

        return new AdminTeamPage(teams, next);
    }

    /// <inheritdoc />
    Task<ChannelPage?> ITeamModerationStore.ListChannelsAsync(Guid teamId, ChannelListCursor? after, int limit, CancellationToken cancellationToken) =>
        ListChannelPageAsync(teamId, Guid.Empty, all: true, after, limit, cancellationToken);

    /// <inheritdoc />
    Task<AdminMemberPage> ITeamModerationStore.ListMembersAsync(Guid teamId, Guid? channelId, Guid? afterUserId, int limit, CancellationToken cancellationToken)
    {
        int take = Math.Clamp(limit, 1, Core.Configuration.TeamsOptions.MemberPageMaxLimit);
        bool channel = channelId.HasValue;
        return ChatSql.RunAsync(
            connections,
            AdminMembersSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                command.Parameters.Add("@channel_id", SqlDbType.UniqueIdentifier).Value = channelId.HasValue ? channelId.Value : DBNull.Value;
                ChatSql.AddInt32(command, "@take", take + 1);
                command.Parameters.Add("@after", SqlDbType.NVarChar, 36).Value = afterUserId is { } after ? after.ToString("D") : DBNull.Value;
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                var status = (AdminMemberListStatus)reader.GetByte(0);
                if (status != AdminMemberListStatus.Ok || !await reader.NextResultAsync(ct))
                {
                    return AdminMemberPage.Of(status == AdminMemberListStatus.Ok ? AdminMemberListStatus.NotFound : status);
                }

                var members = new List<AdminMemberRecord>();
                while (await reader.ReadAsync(ct))
                {
                    byte role = reader.GetByte(1);
                    members.Add(channel
                        ? new AdminMemberRecord(reader.GetGuid(0), null, (ConversationRole)role)
                        : new AdminMemberRecord(reader.GetGuid(0), (TeamMemberRole)role, null));
                }

                Guid? next = null;
                if (members.Count > take)
                {
                    members.RemoveAt(members.Count - 1);
                    next = members[^1].UserId;
                }

                return new AdminMemberPage(AdminMemberListStatus.Ok, members, next);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    async Task<ModerationChange> ITeamModerationStore.SetChannelArchivedAsync(ModerationActor actor, Guid channelId, bool archived, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var audit = new AuditEntry(archived ? "conversation.archive" : "conversation.unarchive", "conversation", channelId, null, actor.StoredIpAddress);
        ChannelUpdate update = await RunChannelUpdateAsync(channelId, actor.UserId, null, null, archived, ConversationRoleRequirement.Nobody, audit, cancellationToken);
        return update.Status == TeamOutcomeStatus.Changed
            ? new ModerationChange(update.Status, update.TeamId, update.GeneralId, update.MembersRev, [], [])
            : ModerationChange.Of(update.Status);
    }

    /// <inheritdoc />
    async Task<ModerationChange> ITeamModerationStore.RemoveChannelMemberAsync(ModerationActor actor, Guid channelId, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var audit = new AuditEntry("conversation.member_remove", "conversation", channelId, userId, actor.StoredIpAddress);
        ChannelRemoval removal = await RunChannelRemovalAsync(channelId, actor.UserId, userId, ConversationRoleRequirement.Nobody, audit, cancellationToken);
        return removal.Status == TeamOutcomeStatus.Changed
            ? new ModerationChange(removal.Status, removal.TeamId, removal.GeneralId, 0, [new ChannelMembershipChange(channelId, removal.MembersRev, [], [userId], removal.Heir)], [])
            : ModerationChange.Of(removal.Status);
    }

    /// <inheritdoc />
    async Task<ModerationChange> ITeamModerationStore.RemoveTeamMemberAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var audit = new AuditEntry("team.member_remove", "team", teamId, userId, actor.StoredIpAddress);
        TeamRemoval removal = await RunTeamRemovalAsync(teamId, actor.UserId, userId, TeamCommands.NobodyRole, audit, cancellationToken);
        return removal.Status == TeamOutcomeStatus.Changed
            ? new ModerationChange(removal.Status, teamId, removal.GeneralId, 0, removal.Changes, removal.Heir is { } heir ? [userId, heir] : [userId])
            : ModerationChange.Of(removal.Status);
    }

    /// <inheritdoc />
    Task<ModerationChange> ITeamModerationStore.AssignTeamOwnerAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        DateTime now = SqlTime.UtcNow(timeProvider);
        var audit = new AuditEntry("team.owner_assign", "team", teamId, userId, actor.StoredIpAddress);
        return ChatSql.RunAsync(
            connections,
            AssignTeamOwnerSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@actor_id", actor.UserId);
                ChatSql.AddGuid(command, "@target_id", userId);
                AddAudit(command, audit);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                await reader.ReadAsync(ct);
                var status = (TeamOutcomeStatus)reader.GetByte(0);
                if (status != TeamOutcomeStatus.Changed)
                {
                    return ModerationChange.Of(status);
                }

                Guid general = ChatSql.GetGuidOrNull(reader, 1) ?? Guid.Empty;
                bool joined = reader.GetBoolean(3);
                IReadOnlyList<ChannelMembershipChange> changes = joined
                    ? [new ChannelMembershipChange(general, ChatSql.GetInt64OrZero(reader, 2), [userId], [])]
                    : [];
                return new ModerationChange(status, teamId, general, 0, changes, [userId]);
            },
            cancellationToken);
    }

    // --- shared runs -----------------------------------------------------------------------------------------------

    private Task<TeamRemoval> RunTeamRemovalAsync(Guid teamId, Guid actorId, Guid targetUserId, TeamMemberRole requiredRole, AuditEntry? audit, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);
        return ChatSql.RunAsync(
            connections,
            RemoveTeamMemberSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@actor_id", actorId);
                ChatSql.AddGuid(command, "@target_id", targetUserId);
                AddRole(command, "@required", (byte)requiredRole);
                AddAudit(command, audit);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                var status = TeamOutcomeStatus.NotFound;
                Guid general = Guid.Empty;
                Guid? heir = null;
                var changes = new List<ChannelMembershipChange>();
                while (await reader.ReadAsync(ct))
                {
                    status = (TeamOutcomeStatus)reader.GetByte(0);
                    general = ChatSql.GetGuidOrNull(reader, 1) ?? Guid.Empty;
                    heir = ChatSql.GetGuidOrNull(reader, 2);
                    if (ChatSql.GetGuidOrNull(reader, 3) is { } channel)
                    {
                        changes.Add(new ChannelMembershipChange(channel, reader.GetInt64(4), [], [targetUserId], ChatSql.GetGuidOrNull(reader, 5)));
                    }
                }

                return new TeamRemoval(status, general, heir, changes);
            },
            cancellationToken);
    }

    private Task<ChannelRemoval> RunChannelRemovalAsync(Guid channelId, Guid actorId, Guid targetUserId, ConversationRoleRequirement required, AuditEntry? audit, CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);
        return ChatSql.RunAsync(
            connections,
            RemoveChannelMemberSql,
            command =>
            {
                AddChannelActor(command, channelId, actorId);
                AddRequirement(command, required);
                ChatSql.AddGuid(command, "@target_id", targetUserId);
                AddAudit(command, audit);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                await reader.ReadAsync(ct);
                return new ChannelRemoval(
                    (TeamOutcomeStatus)reader.GetByte(0),
                    ChatSql.GetInt64OrZero(reader, 1),
                    ChatSql.GetGuidOrNull(reader, 2),
                    ChatSql.GetGuidOrNull(reader, 3) ?? Guid.Empty,
                    ChatSql.GetGuidOrNull(reader, 4) ?? Guid.Empty);
            },
            cancellationToken);
    }

    private Task<ChannelUpdate> RunChannelUpdateAsync(
        Guid channelId,
        Guid actorId,
        string? title,
        string? topic,
        bool? archived,
        ConversationRoleRequirement required,
        AuditEntry? audit,
        CancellationToken cancellationToken)
    {
        DateTime now = SqlTime.UtcNow(timeProvider);

        // M4 (T16): a member's new title is checked for a name clash first (UpdateChannelTitleCheckSql), in the transaction
        // the update then runs in. The administrator's archive carries no title and runs as one batch, as before.
        bool checkTitle = title is not null && audit is null;
        string? folded = checkTitle ? NameFolding.Fold(title!) : null;

        return ChatSql.RunAsync(
            connections,
            checkTitle ? UpdateChannelTitleCheckSql : UpdateChannelSql,
            command =>
            {
                AddChannelActor(command, channelId, actorId);
                AddRequirement(command, required);
                AddText(command, "@title", title, 2000);
                AddText(command, "@topic", topic, TextUnits);
                command.Parameters.Add("@archived_new", SqlDbType.Bit).Value = archived.HasValue ? archived.Value : DBNull.Value;
                command.Parameters.Add("@hide_private_topic", SqlDbType.Bit).Value = false;
                AddAudit(command, audit);
                SqlTime.AddTimestamp(command, "@now", now);
            },
            async (command, ct) =>
            {
                if (!checkTitle)
                {
                    return await ReadChannelUpdateAsync(command, ct);
                }

                await using var transaction = (SqlTransaction)await command.Connection.BeginTransactionAsync(ct);
                command.Transaction = transaction;
                bool clash = false;
                await using (SqlDataReader reader = await command.ExecuteReaderAsync(ct))
                {
                    await reader.ReadAsync(ct);
                    if (reader.GetBoolean(0))
                    {
                        clash = await reader.NextResultAsync(ct) && await AnyTitleFoldsToAsync(reader, folded!, ct);
                    }
                }

                if (clash)
                {
                    await transaction.RollbackAsync(ct);
                    return new ChannelUpdate(TeamOutcomeStatus.Conflict, 0, Guid.Empty, Guid.Empty, null);
                }

                // Phase two: the update itself under the locks phase one holds (it takes them again, harmlessly, and
                // repeats its checks, which give the same answers); its own BEGIN/COMMIT nest in this transaction.
                command.CommandText = UpdateChannelSql;
                ChannelUpdate update = await ReadChannelUpdateAsync(command, ct);
                await transaction.CommitAsync(ct);
                return update;
            },
            cancellationToken);
    }

    /// <summary>Runs <see cref="UpdateChannelSql"/> on <paramref name="command"/> and reads its answer.</summary>
    private static async Task<ChannelUpdate> ReadChannelUpdateAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var status = (TeamOutcomeStatus)reader.GetByte(0);
        long rev = ChatSql.GetInt64OrZero(reader, 1);
        Guid team = ChatSql.GetGuidOrNull(reader, 2) ?? Guid.Empty;
        Guid general = ChatSql.GetGuidOrNull(reader, 3) ?? Guid.Empty;
        ChannelRecord? channel = null;
        if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
        {
            channel = ReadChannel(reader);
        }

        return new ChannelUpdate(status, rev, team, general, channel);
    }

    private async Task<ChannelPage?> ListChannelPageAsync(Guid teamId, Guid userId, bool all, ChannelListCursor? after, int limit, CancellationToken cancellationToken)
    {
        int take = Math.Max(1, limit);
        List<ChannelKey>? keys = await ChatSql.RunAsync(
            connections,
            ChannelKeysSql,
            command =>
            {
                ChatSql.AddGuid(command, "@team_id", teamId);
                ChatSql.AddGuid(command, "@user_id", userId);
                command.Parameters.Add("@all", SqlDbType.Bit).Value = all;
            },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                if (reader.FieldCount == 0)
                {
                    return null;
                }

                var rows = new List<ChannelKey>();
                while (await reader.ReadAsync(ct))
                {
                    bool general = reader.GetBoolean(2);
                    string folded = general || GetStringOrNull(reader, 1) is not { } title ? string.Empty : NameFolding.Fold(title);
                    rows.Add(new ChannelKey(reader.GetGuid(0), general, folded));
                }

                return rows;
            },
            cancellationToken);

        if (keys is null)
        {
            return null;
        }

        keys.Sort(static (a, b) => CompareChannels(a.General, a.Folded, a.Id, b.General, b.Folded, b.Id));
        List<ChannelKey> page = keys
            .Where(k => after is null || CompareChannels(k.General, k.Folded, k.Id, after.General, after.FoldedTitle, after.Id) > 0)
            .Take(take + 1)
            .ToList();
        ChannelListCursor? next = null;
        if (page.Count > take)
        {
            page.RemoveAt(page.Count - 1);
            next = new ChannelListCursor(page[^1].General, page[^1].Folded, page[^1].Id);
        }

        if (page.Count == 0)
        {
            return new ChannelPage([], null);
        }

        Dictionary<Guid, ChannelRecord> objects = await ChatSql.RunAsync(
            connections,
            ChannelObjectsSql,
            command =>
            {
                ChatSql.AddIdArray(command, "@ids", page.Select(p => p.Id));
                ChatSql.AddGuid(command, "@user_id", userId);
                command.Parameters.Add("@hide_private_topic", SqlDbType.Bit).Value = all;
            },
            static async (command, ct) =>
            {
                var result = new Dictionary<Guid, ChannelRecord>();
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                while (await reader.ReadAsync(ct))
                {
                    ChannelRecord channel = ReadChannel(reader);
                    result[channel.Id] = channel;
                }

                return result;
            },
            cancellationToken);

        var channels = new List<ChannelRecord>(page.Count);
        foreach (ChannelKey key in page)
        {
            if (objects.TryGetValue(key.Id, out ChannelRecord? channel))
            {
                channels.Add(channel);
            }
        }

        return new ChannelPage(channels, next);
    }

    // --- reading and parameters ------------------------------------------------------------------------------------

    /// <summary>General first, then the folded title (ordinal), then the canonical id string (ordinal).</summary>
    internal static int CompareChannels(bool generalA, string foldedA, Guid idA, bool generalB, string foldedB, Guid idB)
    {
        if (generalA != generalB)
        {
            return generalA ? -1 : 1;
        }

        return CompareKeys(foldedA, idA, foldedB, idB);
    }

    private static int CompareKeys(string foldedA, Guid idA, string foldedB, Guid idB)
    {
        int byText = string.CompareOrdinal(foldedA, foldedB);
        return byText != 0 ? byText : string.CompareOrdinal(idA.ToString("D"), idB.ToString("D"));
    }

    private static async Task<TeamCreateResult> ReadTeamCreationAsync(SqlCommand command, Guid userId, CancellationToken cancellationToken)
    {
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var status = (TeamOutcomeStatus)reader.GetByte(0);
        if (status is not (TeamOutcomeStatus.Created or TeamOutcomeStatus.Existing))
        {
            return new TeamCreateResult(status, null, null);
        }

        TeamRecord? team = null;
        SyncConversationRecord? general = null;
        if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
        {
            team = ReadTeam(reader, 0);
        }

        if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
        {
            general = SqlConversationReader.ReadSyncRow(reader, userId);
        }

        return new TeamCreateResult(status, team, general);
    }

    private static async Task<ChannelCreateResult> ReadChannelCreationAsync(SqlCommand command, Guid userId, CancellationToken cancellationToken)
    {
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return await ReadChannelCreationAsync(reader, reader.GetByte(0), userId, cancellationToken);
    }

    /// <summary>The rest of <see cref="ChannelCreationResultSql"/>'s answer after its status row (<paramref name="statusByte"/>).</summary>
    private static async Task<ChannelCreateResult> ReadChannelCreationAsync(SqlDataReader reader, byte statusByte, Guid userId, CancellationToken cancellationToken)
    {
        var status = (TeamOutcomeStatus)statusByte;
        SyncConversationRecord? row = null;
        if (status is TeamOutcomeStatus.Created or TeamOutcomeStatus.Existing
            && await reader.NextResultAsync(cancellationToken)
            && await reader.ReadAsync(cancellationToken))
        {
            row = SqlConversationReader.ReadSyncRow(reader, userId);
        }

        return new ChannelCreateResult(status, row);
    }

    private static TeamRecord ReadTeam(SqlDataReader reader, int offset) => new(
        reader.GetGuid(offset),
        reader.GetString(offset + 1),
        reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2),
        (TeamMemberRole)reader.GetByte(offset + 3),
        ChatSql.GetGuidOrNull(reader, offset + 4) ?? Guid.Empty);

    /// <summary>Reads <see cref="TeamSql.ChannelColumns"/>.</summary>
    private static ChannelRecord ReadChannel(SqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        (ChannelVisibility)reader.GetByte(4),
        reader.GetBoolean(5),
        reader.GetBoolean(6),
        ChatSql.GetGuidOrNull(reader, 7),
        reader.GetInt32(8),
        reader.GetBoolean(9));

    private static byte? GetByteOrNull(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetByte(ordinal);

    private static string? GetStringOrNull(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static async Task<byte> ScalarByteAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is byte status ? status : throw new InvalidOperationException("A team batch returned no status.");
    }

    private static void AddTeamKey(SqlCommand command, Guid creatorId, Guid requestId)
    {
        ChatSql.AddGuid(command, "@user_id", creatorId);
        ChatSql.AddGuid(command, "@request_id", requestId);
    }

    private static void AddChannelActor(SqlCommand command, Guid channelId, Guid actorId)
    {
        ChatSql.AddGuid(command, "@channel_id", channelId);
        ChatSql.AddGuid(command, "@actor_id", actorId);
    }

    /// <summary>The channel entry of a rule as the parameters of <see cref="TeamSql.Permits"/>.</summary>
    private static void AddRequirement(SqlCommand command, ConversationRoleRequirement required)
    {
        command.Parameters.Add("@req_role", SqlDbType.TinyInt).Value = required.Channel is { } role ? (byte)role : DBNull.Value;
        command.Parameters.Add("@req_owner_wo", SqlDbType.Bit).Value = required.TeamOwnerWithoutMembership;
    }

    private static void AddRole(SqlCommand command, string name, byte value) =>
        command.Parameters.Add(name, SqlDbType.TinyInt).Value = value;

    private static void AddText(SqlCommand command, string name, string? value, int size) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;

    /// <summary>The audit parameters; <c>@admin</c> is 1 exactly when there is an entry.</summary>
    private static void AddAudit(SqlCommand command, AuditEntry? audit)
    {
        command.Parameters.Add("@admin", SqlDbType.Bit).Value = audit is not null;
        ChatSql.AddGuid(command, "@audit_id", SequentialGuid.Next());
        command.Parameters.Add("@audit_action", SqlDbType.NVarChar, 64).Value = (object?)audit?.Action ?? DBNull.Value;
        command.Parameters.Add("@audit_target_type", SqlDbType.NVarChar, 64).Value = (object?)audit?.TargetType ?? DBNull.Value;
        command.Parameters.Add("@audit_target_id", SqlDbType.NVarChar, 128).Value = audit is null ? DBNull.Value : audit.TargetId.ToString("D");
        command.Parameters.Add("@audit_data", SqlDbType.NVarChar, -1).Value = audit?.UserId is { } user
            ? JsonSerializer.Serialize(new AuditData(user), JsonSerializerOptions.Web)
            : DBNull.Value;
        command.Parameters.Add("@audit_ip", SqlDbType.NVarChar, ModerationActor.MaxIpAddressLength).Value = (object?)audit?.IpAddress ?? DBNull.Value;
    }

    private sealed record ChannelKey(Guid Id, bool General, string Folded);

    private sealed record TeamRemoval(TeamOutcomeStatus Status, Guid GeneralId, Guid? Heir, IReadOnlyList<ChannelMembershipChange> Changes);

    private sealed record ChannelRemoval(TeamOutcomeStatus Status, long MembersRev, Guid? Heir, Guid TeamId, Guid GeneralId);

    private sealed record ChannelUpdate(TeamOutcomeStatus Status, long MembersRev, Guid TeamId, Guid GeneralId, ChannelRecord? Channel);

    /// <summary>
    /// An audit row's action and target (docs/data-model.md "audit_logs"); <see cref="UserId"/> goes to <c>data</c>,
    /// <see cref="IpAddress"/> (already within the column) to <c>ip_address</c> (P20 d).
    /// </summary>
    private sealed record AuditEntry(string Action, string TargetType, Guid TargetId, Guid? UserId, string? IpAddress);

    /// <summary>The <c>data</c> of a moderation audit row: ids only.</summary>
    private sealed record AuditData(Guid UserId);
}
