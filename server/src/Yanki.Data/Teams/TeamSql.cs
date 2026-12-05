using Yanki.Data.Chat;

namespace Yanki.Data.Teams;

/// <summary>
/// The T-SQL of the team and channel writes (docs/protocol.md "Takımlar ve kanallar"; T5, P3, P9). Status codes are the
/// values of <c>Yanki.Core.Data.TeamOutcomeStatus</c>: 0 changed, 1 no change, 2 created, 3 existing, 4 not found,
/// 5 forbidden, 6 unknown user, 7 limit exceeded, 8 creator not member, 9 absent.
/// </summary>
/// <remarks>
/// <para><b>Lock order</b> (T5, P3), the same in every batch: the <c>teams</c> row first (<c>UPDLOCK, ROWLOCK</c>: team
/// writes of one team run one at a time, readers under RCSI never wait), then <c>conversations</c> rows (<c>UPDLOCK</c>,
/// several in id order), then <c>conversation_members</c>. A channel batch finds its team by reading the channel's
/// <c>team_id</c> without a lock (it never changes), locks the team, then the channel row, and checks again under that
/// lock that the row is still a channel of that team. No message batch locks <c>teams</c> (P3), and no batch here waits
/// for a message batch while holding a channel row it has locked: a message batch holds one conversation row at a time
/// and takes nothing these batches hold before it, so a cycle cannot form. The member settings write (mute, notify
/// level) takes neither the <c>teams</c> nor the <c>conversations</c> lock: it is one autocommit <c>UPDATE</c> of the
/// caller's own <c>conversation_members</c> row and changes no membership.</para>
/// <para><b>Reads under the locks</b> of <c>team_members</c> and <c>conversation_members</c> are plain (RCSI): every write
/// of a team's membership and of its channels' member sets holds the team's row lock, which the reader holds too, so the
/// committed version it reads is the current one.</para>
/// <para><b>Rules as parameters</b> (T5): <c>@required</c> is the least team role (<c>IAuthz.RequiredTeamRole</c>; 255
/// when nobody may); <c>@req_role</c> and <c>@req_owner_wo</c> are the channel entry and
/// <c>TeamOwnerWithoutMembership</c> of <c>IAuthz.RequiredRoles</c>. <see cref="Permits"/> is the one restatement of
/// <c>ConversationRoleRequirement.Permits</c> in SQL (checked against it by a test for every caller and action).</para>
/// <para><b>Counters</b> (T4, P9): every statement that changes a channel's member set increments <c>members_rev</c> by
/// one and keeps <c>member_count</c>: counted once under the lock when it is still NULL, otherwise moved by the change.
/// A channel created here starts with <c>member_count</c> 1. Ownership passes to the oldest member (ties: the smallest
/// canonical id string), as in M2's groups.</para>
/// <para>Public only so that a test can run <see cref="Permits"/> against the C# comparison; nothing else uses it.</para>
/// </remarks>
public static class TeamSql
{
    /// <summary>Canonical lower-case id string order (the protocol's tie-break), for <c>ORDER BY</c>.</summary>
    public static string CanonicalOrder(string column) => $"LOWER(CONVERT(nchar(36), {column})) COLLATE Latin1_General_BIN2";

    /// <summary>
    /// <c>@permitted</c> from the channel entry (<c>@req_role</c>, <c>@req_owner_wo</c>), the caller's stored channel role
    /// (<c>@role</c>, NULL when not a member) and team role (<c>@team_role</c>): (1) without a stored role only the team
    /// owner, and only where the entry lets the team owner act without membership; (2) the team owner counts as owner (2)
    /// in a channel; (3) roles compare as member 0 &lt; admin 1 &lt; owner 2.
    /// </summary>
    public const string Permits = """
        SET @permitted = CASE
            WHEN @req_role IS NULL THEN 0
            WHEN @role IS NULL THEN CASE WHEN @team_role = 1 AND @req_owner_wo = 1 THEN 1 ELSE 0 END
            WHEN (CASE WHEN @team_role = 1 THEN CONVERT(tinyint, 2) ELSE @role END) >= @req_role THEN 1
            ELSE 0
        END;
        """;

    /// <summary>
    /// Locks a channel in the order of T5 and reads what every channel batch decides on. Expects <c>@channel_id</c>,
    /// <c>@actor_id</c> and an open transaction; <c>@locked</c> is NULL when <c>@channel_id</c> is not a channel of a team.
    /// </summary>
    public const string ChannelPrelude = """
        DECLARE @team_id uniqueidentifier, @gid uniqueidentifier, @team_role tinyint, @role tinyint, @visibility tinyint,
                @archived bit, @rev bigint, @last_seq bigint, @locked bit, @general bit = 0, @permitted bit = 0;
        SELECT @team_id = team_id FROM dbo.conversations WHERE id = @channel_id AND type = 2;
        IF @team_id IS NOT NULL
        BEGIN
            SELECT @gid = general_conversation_id FROM dbo.teams WITH (UPDLOCK, ROWLOCK) WHERE id = @team_id;
            SELECT @locked = 1, @visibility = ISNULL(visibility, 0), @archived = archived, @rev = members_rev, @last_seq = last_seq
            FROM dbo.conversations WITH (UPDLOCK, ROWLOCK)
            WHERE id = @channel_id AND type = 2 AND team_id = @team_id;
            SELECT @team_role = role FROM dbo.team_members WHERE team_id = @team_id AND user_id = @actor_id;
            SELECT @role = role FROM dbo.conversation_members WHERE conversation_id = @channel_id AND user_id = @actor_id;
            IF @gid = @channel_id SET @general = 1;
        END;
        """;

    /// <summary>
    /// Removes <paramref name="user"/> from the locked-or-to-be-locked channel <paramref name="channel"/>: locks its row
    /// (when not yet locked: harmless again), deletes the member row, passes a stored ownership to the oldest member,
    /// moves <c>members_rev</c> and <c>member_count</c>. Sets <c>@x_rev</c> (the new version) and <c>@x_heir</c>.
    /// Expects the caller to have checked that the user is a member.
    /// </summary>
    public static string RemoveMember(string channel, string user) => $"""
        SET @x_heir = NULL;
        SET @x_role = NULL;
        SELECT @x_rev = members_rev FROM dbo.conversations WITH (UPDLOCK, ROWLOCK) WHERE id = {channel};
        SELECT @x_role = role FROM dbo.conversation_members WHERE conversation_id = {channel} AND user_id = {user};
        DELETE FROM dbo.conversation_members WHERE conversation_id = {channel} AND user_id = {user};
        IF @x_role = 2 AND NOT EXISTS (SELECT 1 FROM dbo.conversation_members WHERE conversation_id = {channel} AND role = 2)
        BEGIN
            SELECT TOP (1) @x_heir = user_id
            FROM dbo.conversation_members
            WHERE conversation_id = {channel}
            ORDER BY joined_at, {CanonicalOrder("user_id")};
            IF @x_heir IS NOT NULL
            BEGIN
                UPDATE dbo.conversation_members SET role = 2 WHERE conversation_id = {channel} AND user_id = @x_heir;
            END;
        END;
        UPDATE dbo.conversations
           SET members_rev = members_rev + 1,
               member_count = CASE WHEN member_count IS NULL
                                   THEN (SELECT COUNT(*) FROM dbo.conversation_members WHERE conversation_id = {channel})
                                   ELSE member_count - 1 END,
               updated_at = @now
         WHERE id = {channel};
        SET @x_rev = @x_rev + 1;
        """;

    /// <summary>Declarations <see cref="RemoveMember"/> needs.</summary>
    public const string RemoveMemberDeclarations = "DECLARE @x_rev bigint, @x_heir uniqueidentifier, @x_role tinyint;";

    /// <summary>One audit row (T5, K10, P20 d): the actor and its client address (<c>@audit_ip</c>), the action and its target, <c>@audit_data</c> (ids only).</summary>
    public const string Audit = """
        INSERT INTO dbo.audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
        VALUES (@audit_id, @now, @actor_id, NULL, @audit_action, @audit_target_type, @audit_target_id, @audit_ip, @audit_data);
        """;

    /// <summary>
    /// The channel object columns of <c>@cid</c> for <c>@user_id</c> (docs/protocol.md "Kanal nesnesi"): id, team, title,
    /// topic (NULL for a private channel when <c>@hide_private_topic</c> = 1), visibility, general, archived, the stored
    /// owner, the member count (P9: the column; counted when still NULL), whether <c>@user_id</c> is a member. Read by
    /// <c>SqlTeamStore.ReadChannel</c>. Prefix: <c>ch</c>, <c>tt</c>.
    /// </summary>
    public const string ChannelColumns = """
        ch.id, ch.team_id, CASE WHEN tt.general_conversation_id = ch.id THEN NULL ELSE ch.title END,
        CASE WHEN @hide_private_topic = 1 AND ch.visibility = 1 THEN NULL ELSE ch.topic END,
        ISNULL(ch.visibility, 0),
        CONVERT(bit, CASE WHEN tt.general_conversation_id = ch.id THEN 1 ELSE 0 END),
        ch.archived,
        (SELECT TOP (1) o.user_id FROM dbo.conversation_members AS o
          WHERE o.conversation_id = ch.id AND o.role = 2 ORDER BY o.joined_at),
        CASE WHEN ch.member_count IS NULL
             THEN (SELECT COUNT(*) FROM dbo.conversation_members AS n WHERE n.conversation_id = ch.id)
             ELSE ch.member_count END,
        CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM dbo.conversation_members AS me
                                       WHERE me.conversation_id = ch.id AND me.user_id = @user_id) THEN 1 ELSE 0 END)
        """;

    /// <summary>
    /// M4 (T16, docs/protocol.md "Kanal adı tekilliği (T16)"): the stored titles of the channels of <c>@team_id</c> that
    /// <c>@user_id</c> sees in the team's channel list (every public channel, the private ones it is a member of, every
    /// private one when <c>@team_role</c> is the team owner's 1; archived ones included), General
    /// (<c>@gid</c>) and the channel being renamed (<c>@self</c>, NULL on creation) excepted. The same visibility as the
    /// list (<c>SqlTeamStore</c>'s phase one) and the same seek on the <c>team_id</c> index. Run under the <c>teams</c> row
    /// lock: every write that creates or renames a channel, or changes who sees which channel, holds it. Which channels
    /// are visible is decided per row by membership only, so the work does not depend on a hidden channel's title.
    /// </summary>
    public const string VisibleChannelTitles = """
        SELECT c.title
        FROM dbo.conversations AS c WITH (FORCESEEK)
        WHERE c.team_id = @team_id
          AND c.type = 2
          AND c.title IS NOT NULL
          AND (@gid IS NULL OR c.id <> @gid)
          AND (@self IS NULL OR c.id <> @self)
          AND (ISNULL(c.visibility, 0) = 0
               OR @team_role = 1
               OR EXISTS (SELECT 1 FROM dbo.conversation_members AS me WHERE me.conversation_id = c.id AND me.user_id = @user_id));
        """;

    /// <summary>The caller's sync row of <c>@cid</c> (the shape <c>/sync</c> returns).</summary>
    public const string SyncRow = $"""
        SELECT {SqlConversationReader.SyncColumns}
        FROM dbo.conversation_members AS cm
        {SqlConversationReader.SyncJoins}
        WHERE cm.conversation_id = @cid AND cm.user_id = @user_id;
        """;

    /// <summary>The caller's team object of <c>@team_id</c>.</summary>
    public const string TeamRow = """
        SELECT t.id, t.name, t.description, m.role, t.general_conversation_id
        FROM dbo.teams AS t
        JOIN dbo.team_members AS m ON m.team_id = t.id AND m.user_id = @user_id
        WHERE t.id = @team_id;
        """;

    /// <summary>Whether every id in <c>@users</c> is an active user.</summary>
    public const string AllUsersActive = """
        NOT EXISTS (SELECT 1 FROM OPENJSON(@users) WITH (id uniqueidentifier '$') AS j
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.users AS u WHERE u.id = j.id AND u.state = 0))
        """;
}
