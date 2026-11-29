using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>How the membership check and the sender's read cursor enter the write batch (T4).</summary>
internal enum MembershipMode
{
    /// <summary>Today's <c>SqlMessageAppender</c> batch: no membership check, no cursor.</summary>
    None,

    /// <summary>After the conversation UPDATE: <c>IF NOT EXISTS (member row)</c> roll back.</summary>
    ExistsCheck,

    /// <summary>After the conversation UPDATE: <c>UPDATE conversation_members SET last_read_seq</c>; zero rows = not a member.</summary>
    CursorUpdate,
}

/// <summary>DDL and the write batch of the spike tables, mirroring today's schema plus the M2 columns.</summary>
/// <remarks>
/// Differences to the production schema, all deliberate: no foreign keys from the membership table
/// to <c>users</c> (no users table; FKs are not on the send path), <c>conversations</c> without the
/// rarely used <c>topic</c> and <c>created_by</c>, and the M2 columns T1/T4/K7 add
/// (<c>members_rev</c>, <c>last_rev</c>, <c>visible_from_seq</c>) already present.
/// </remarks>
internal static class SpikeSchema
{
    public const string Utf8Collation = "Turkish_100_CI_AS_SC_UTF8";

    public const string ConversationsDdl = """
        CREATE TABLE dbo.conversations (
            id uniqueidentifier NOT NULL,
            type tinyint NOT NULL,
            home_domain nvarchar(255) NOT NULL,
            team_id uniqueidentifier NULL,
            slug nvarchar(64) NULL,
            title nvarchar(256) NULL,
            last_seq bigint NOT NULL,
            last_message_at datetime2(3) NULL,
            archived bit NOT NULL,
            created_at datetime2(3) NOT NULL,
            updated_at datetime2(3) NOT NULL,
            members_rev bigint NOT NULL,
            last_rev bigint NOT NULL,
            CONSTRAINT PK_conversations PRIMARY KEY CLUSTERED (id),
            CONSTRAINT ck_conversations_last_seq CHECK (last_seq >= 0));
        CREATE TABLE dbo.conversation_members (
            conversation_id uniqueidentifier NOT NULL,
            user_id uniqueidentifier NOT NULL,
            role tinyint NOT NULL,
            last_read_seq bigint NOT NULL,
            mention_count int NOT NULL,
            muted bit NOT NULL,
            notify_level tinyint NOT NULL,
            joined_at datetime2(3) NOT NULL,
            last_read_at datetime2(3) NULL,
            visible_from_seq bigint NOT NULL,
            CONSTRAINT PK_conversation_members PRIMARY KEY CLUSTERED (conversation_id, user_id),
            CONSTRAINT ck_conversation_members_counters CHECK (last_read_seq >= 0 AND mention_count >= 0));
        """;

    public const string ConversationIndexesDdl = """
        CREATE INDEX IX_conversations_team_id ON dbo.conversations (team_id) WHERE team_id IS NOT NULL;
        CREATE UNIQUE INDEX IX_conversations_team_id_slug ON dbo.conversations (team_id, slug)
            WHERE team_id IS NOT NULL AND slug IS NOT NULL;
        CREATE INDEX IX_conversation_members_user_id ON dbo.conversation_members (user_id)
            INCLUDE (last_read_seq, mention_count, muted, notify_level);
        """;

    public static string MessagesDdl(string table, IdRepresentation id, string bodyType) => string.Create(
        CultureInfo.InvariantCulture,
        $"""
        CREATE TABLE dbo.{table} (
            conversation_id uniqueidentifier NOT NULL,
            seq bigint NOT NULL,
            id {MessageIds.SqlType(id)} NOT NULL,
            sender_id uniqueidentifier NOT NULL,
            kind tinyint NOT NULL,
            parent_id {MessageIds.SqlType(id)} NULL,
            body {bodyType} NULL,
            metadata nvarchar(max) NULL,
            client_msg_id uniqueidentifier NOT NULL,
            edited_at datetime2(3) NULL,
            deleted_at datetime2(3) NULL,
            created_at datetime2(3) NOT NULL,
            CONSTRAINT PK_{table} PRIMARY KEY CLUSTERED (conversation_id, seq) WITH (DATA_COMPRESSION = PAGE),
            CONSTRAINT ck_{table}_metadata_json CHECK (metadata IS NULL OR ISJSON(metadata) = 1));
        """);

    /// <summary>
    /// The nonclustered indexes of <c>messages</c>, built after the bulk load. The fill factor of the
    /// randomly inserted indexes is 70 %: a B-tree under uniform random inserts settles near ln 2
    /// (about 69 %) page fullness, so this is the state a long-lived production index converges to,
    /// not the 100 % of a fresh sort. Append-only indexes stay full, so they are built at 100 %.
    /// </summary>
    public static string MessagesIndexesDdl(string table, int idFillFactor) => string.Create(
        CultureInfo.InvariantCulture,
        $"""
        CREATE UNIQUE NONCLUSTERED INDEX IX_{table}_id ON dbo.{table} (id)
            WITH (DATA_COMPRESSION = PAGE, FILLFACTOR = {idFillFactor});
        CREATE UNIQUE NONCLUSTERED INDEX IX_{table}_sender_id_client_msg_id ON dbo.{table} (sender_id, client_msg_id)
            WITH (DATA_COMPRESSION = PAGE, FILLFACTOR = 70);
        CREATE NONCLUSTERED INDEX IX_{table}_parent_id_seq ON dbo.{table} (parent_id, seq)
            WHERE parent_id IS NOT NULL WITH (DATA_COMPRESSION = PAGE, FILLFACTOR = {idFillFactor});
        """);

    /// <summary>
    /// The write batch of <c>SqlMessageAppender</c> (fast-path dedupe read, then one transaction
    /// with the conversation UPDATE ... OUTPUT and the INSERT), with the id type of the table and the
    /// T4 variant spliced in. The duplicate-key catch path is kept so the batch has the same shape.
    /// </summary>
    public static string AppendSql(string table, IdRepresentation id, MembershipMode mode)
    {
        var check = mode switch
        {
            MembershipMode.ExistsCheck => """
                IF NOT EXISTS (SELECT 1 FROM dbo.conversation_members
                               WHERE conversation_id = @conversation_id AND user_id = @sender_id)
                BEGIN
                    ROLLBACK TRANSACTION;
                    THROW 50403, 'yanki: sender is not a member', 1;
                END;
                """,
            MembershipMode.CursorUpdate => """
                UPDATE dbo.conversation_members
                   SET last_read_seq = @seq, last_read_at = @created_at
                 WHERE conversation_id = @conversation_id AND user_id = @sender_id;
                IF @@ROWCOUNT = 0
                BEGIN
                    ROLLBACK TRANSACTION;
                    THROW 50403, 'yanki: sender is not a member', 1;
                END;
                """,
            _ => string.Empty,
        };
        var archived = mode == MembershipMode.None ? string.Empty : " AND archived = 0";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            SET XACT_ABORT ON;
            SET NOCOUNT ON;
            DECLARE @id {MessageIds.SqlType(id)}, @seq bigint, @created datetime2(3), @dedup bit = 0;
            DECLARE @existing_conversation uniqueidentifier, @members_rev bigint;
            DECLARE @alloc TABLE (seq bigint NOT NULL, members_rev bigint NOT NULL);

            SELECT @id = m.id, @seq = m.seq, @created = m.created_at, @existing_conversation = m.conversation_id
            FROM dbo.{table} AS m
            WHERE m.sender_id = @sender_id AND m.client_msg_id = @client_msg_id;

            IF @id IS NOT NULL
            BEGIN
                IF @existing_conversation <> @conversation_id
                    THROW 50409, 'yanki: client message id already used in another conversation', 1;
                SET @dedup = 1;
            END
            ELSE
            BEGIN
                BEGIN TRY
                    BEGIN TRANSACTION;

                    UPDATE dbo.conversations
                       SET last_seq = last_seq + 1, last_message_at = @created_at, updated_at = @created_at
                    OUTPUT inserted.last_seq, inserted.members_rev INTO @alloc (seq, members_rev)
                     WHERE id = @conversation_id{archived};

                    SELECT @seq = seq, @members_rev = members_rev FROM @alloc;
                    IF @seq IS NULL
                    BEGIN
                        ROLLBACK TRANSACTION;
                        THROW 50404, 'yanki: conversation does not exist', 1;
                    END;
            {check}
                    INSERT INTO dbo.{table}
                        (conversation_id, seq, id, sender_id, kind, parent_id, body, metadata,
                         client_msg_id, edited_at, deleted_at, created_at)
                    VALUES
                        (@conversation_id, @seq, @new_id, @sender_id, 0, NULL, @body, NULL,
                         @client_msg_id, NULL, NULL, @created_at);

                    COMMIT TRANSACTION;
                    SET @id = @new_id;
                    SET @created = @created_at;
                END TRY
                BEGIN CATCH
                    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;
            END;

            SELECT @seq AS seq, @dedup AS dedup, @members_rev AS members_rev;
            """);
    }

    /// <summary>Executes one append with fresh ids at the current time; returns the allocated seq.</summary>
    public static async Task<long> AppendAsync(
        SqlConnection connection,
        string sql,
        IdRepresentation id,
        Guid conversation,
        Guid sender,
        string body,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.Parameters.Add("@conversation_id", SqlDbType.UniqueIdentifier).Value = conversation;
        command.Parameters.Add("@sender_id", SqlDbType.UniqueIdentifier).Value = sender;
        command.Parameters.Add("@client_msg_id", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
        var newId = command.Parameters.Add("@new_id", id == IdRepresentation.Binary16 ? SqlDbType.Binary : SqlDbType.UniqueIdentifier);
        if (id == IdRepresentation.Binary16)
        {
            newId.Size = 16;
        }

        newId.Value = MessageIds.ToSql(Guid.CreateVersion7(now), id);
        command.Parameters.Add("@body", SqlDbType.NVarChar, -1).Value = body;
        command.Parameters.Add("@created_at", SqlDbType.DateTime2).Value = TruncateToMs(now.UtcDateTime);
        command.Parameters["@created_at"].Scale = 3;
        var result = await command.ExecuteScalarAsync(ct);
        return (long)result!;
    }

    public static DateTime TruncateToMs(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);

    /// <summary>Bulk-loads the seeded messages in clustered key order.</summary>
    public static async Task<(long Rows, TimeSpan Elapsed)> LoadMessagesAsync(
        SpikeDatabase db,
        string table,
        Population population,
        IdRepresentation id,
        int seed,
        TextStats? stats,
        CancellationToken ct,
        Func<Random, int>? lengthOverride = null)
    {
        var rng = new Random(seed);
        var text = new TurkishText();
        var end = DateTime.UtcNow.AddHours(-1);
        var start = end.AddDays(-730);
        var span = (end - start).Ticks;

        var c = 0;
        long seq = 0;
        object? lastId = null;
        using var rows = new RowReader(12, values =>
        {
            while (c < population.Conversations.Length && seq >= population.Counts[c])
            {
                c++;
                seq = 0;
                lastId = null;
            }

            if (c >= population.Conversations.Length)
            {
                return false;
            }

            seq++;
            var count = population.Counts[c];
            var created = TruncateToMs(new DateTime(start.Ticks + (long)(span * ((seq - 1 + rng.NextDouble()) / count)), DateTimeKind.Utc));
            var body = lengthOverride is null ? text.Next(rng) : text.Next(rng, lengthOverride(rng));
            stats?.Add(body);
            var messageId = MessageIds.ToSql(Guid.CreateVersion7(new DateTimeOffset(created)), id);

            values[0] = population.Conversations[c];
            values[1] = seq;
            values[2] = messageId;
            values[3] = population.NextSender(rng, c);
            values[4] = (byte)0;
            values[5] = lastId is not null && rng.NextDouble() < 0.02 ? lastId : DBNull.Value;
            values[6] = body;
            values[7] = DBNull.Value;
            values[8] = Guid.NewGuid();
            values[9] = DBNull.Value;
            values[10] = DBNull.Value;
            values[11] = created;
            lastId = messageId;
            return true;
        });

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Population.BulkAsync(db, table, rows, ["conversation_id", "seq"], ct);
        return (rows.RowsRead, watch.Elapsed);
    }
}
