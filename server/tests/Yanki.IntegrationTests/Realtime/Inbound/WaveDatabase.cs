using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Realtime.Inbound;

/// <summary>
/// A throw-away database for the reconnect wave measurement: the M2 shape of the tables the replay reads
/// (conversation bounds, membership with visibility, messages clustered on <c>(conversation_id, seq)</c>, the
/// filtered rev index) and a replay reader that answers any number of conversations in one round trip, the
/// way <see cref="IDeliveryReader.ReadReplayAsync"/> is specified. It stands in for m2-data's reader, which
/// is written in parallel; the statement shape (bounds and both streams per conversation, membership and
/// visibility in the same batch) is the one the contract asks for.
/// </summary>
internal sealed class WaveDatabase : IAsyncDisposable
{
    private readonly string _master;

    private WaveDatabase(string connectionString, string master, string name)
    {
        ConnectionString = connectionString;
        _master = master;
        Name = name;
    }

    public string ConnectionString { get; }

    public string Name { get; }

    public static async Task<WaveDatabase> CreateAsync(int maxPoolSize, CancellationToken cancellationToken)
    {
        string server = Environment.GetEnvironmentVariable(YankiDatabaseFixture.ServerVariable) is { Length: > 0 } s
            ? s
            : YankiDatabaseFixture.DefaultServer;
        string name = "yanki_wave_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = "master",
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Encrypt = false,
            ConnectTimeout = 60,
            MaxPoolSize = maxPoolSize,
        };
        string master = builder.ConnectionString;
        builder.InitialCatalog = name;
        var database = new WaveDatabase(builder.ConnectionString, master, name);

        await using (var connection = new SqlConnection(master))
        {
            await connection.OpenAsync(cancellationToken);
            await using SqlCommand create = connection.CreateCommand();
            create.CommandText = "DECLARE @sql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@name) + N'; ALTER DATABASE ' + QUOTENAME(@name) + N' SET READ_COMMITTED_SNAPSHOT ON;'; EXEC sp_executesql @sql;";
            create.Parameters.AddWithValue("@name", name);
            create.CommandTimeout = 120;
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (SqlConnection connection = await database.OpenAsync(cancellationToken))
        {
            await using SqlCommand schema = connection.CreateCommand();
            schema.CommandText = """
                CREATE TABLE dbo.conversations (
                    id uniqueidentifier NOT NULL PRIMARY KEY,
                    last_seq bigint NOT NULL, last_rev bigint NOT NULL, members_rev bigint NOT NULL);
                CREATE TABLE dbo.conversation_members (
                    conversation_id uniqueidentifier NOT NULL, user_id uniqueidentifier NOT NULL,
                    visible_from_seq bigint NOT NULL,
                    CONSTRAINT pk_conversation_members PRIMARY KEY (conversation_id, user_id));
                CREATE TABLE dbo.messages (
                    conversation_id uniqueidentifier NOT NULL, seq bigint NOT NULL, rev bigint NULL,
                    id uniqueidentifier NOT NULL, sender_id uniqueidentifier NOT NULL, client_msg_id uniqueidentifier NOT NULL,
                    body nvarchar(4000) NULL, created_at datetime2(7) NOT NULL, deleted_at datetime2(7) NULL,
                    CONSTRAINT pk_messages PRIMARY KEY CLUSTERED (conversation_id, seq)) WITH (DATA_COMPRESSION = PAGE);
                CREATE INDEX ix_messages_rev ON dbo.messages (conversation_id, rev) WHERE rev IS NOT NULL;
                """;
            await schema.ExecuteNonQueryAsync(cancellationToken);
        }

        return database;
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>Bulk-loads conversations with <paramref name="messagesPerConversation"/> messages each and the given memberships.</summary>
    public async Task SeedAsync(
        IReadOnlyList<Guid> conversations,
        IReadOnlyList<(Guid Conversation, Guid User)> members,
        int messagesPerConversation,
        CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await OpenAsync(cancellationToken);

        using var conversationTable = new DataTable();
        conversationTable.Columns.Add("id", typeof(Guid));
        conversationTable.Columns.Add("last_seq", typeof(long));
        conversationTable.Columns.Add("last_rev", typeof(long));
        conversationTable.Columns.Add("members_rev", typeof(long));
        foreach (Guid c in conversations)
        {
            conversationTable.Rows.Add(c, (long)messagesPerConversation, 0L, 1L);
        }

        using var memberTable = new DataTable();
        memberTable.Columns.Add("conversation_id", typeof(Guid));
        memberTable.Columns.Add("user_id", typeof(Guid));
        memberTable.Columns.Add("visible_from_seq", typeof(long));
        foreach ((Guid c, Guid u) in members)
        {
            memberTable.Rows.Add(c, u, 1L);
        }

        using var messageTable = new DataTable();
        messageTable.Columns.Add("conversation_id", typeof(Guid));
        messageTable.Columns.Add("seq", typeof(long));
        messageTable.Columns.Add("rev", typeof(long));
        messageTable.Columns.Add("id", typeof(Guid));
        messageTable.Columns.Add("sender_id", typeof(Guid));
        messageTable.Columns.Add("client_msg_id", typeof(Guid));
        messageTable.Columns.Add("body", typeof(string));
        messageTable.Columns.Add("created_at", typeof(DateTime));
        messageTable.Columns.Add("deleted_at", typeof(DateTime));
        DateTime now = DateTime.UtcNow;
        Guid sender = Guid.CreateVersion7();
        foreach (Guid c in conversations)
        {
            for (long seq = 1; seq <= messagesPerConversation; seq++)
            {
                messageTable.Rows.Add(c, seq, DBNull.Value, Guid.CreateVersion7(), sender, Guid.CreateVersion7(), $"Merhaba, bu {seq}. mesaj; çalışma günü özeti.", now, DBNull.Value);
            }
        }

        foreach ((string table, DataTable rows) in new[] { ("dbo.conversations", conversationTable), ("dbo.conversation_members", memberTable), ("dbo.messages", messageTable) })
        {
            using var copy = new SqlBulkCopy(connection) { DestinationTableName = table, BulkCopyTimeout = 600, BatchSize = 50_000 };
            foreach (DataColumn column in rows.Columns)
            {
                copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await copy.WriteToServerAsync(rows, cancellationToken);
        }

        await using SqlCommand stats = connection.CreateCommand();
        stats.CommandText = "UPDATE STATISTICS dbo.conversations; UPDATE STATISTICS dbo.conversation_members; UPDATE STATISTICS dbo.messages;";
        stats.CommandTimeout = 600;
        await stats.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(_master);
        await connection.OpenAsync(CancellationToken.None);
        await using SqlCommand drop = connection.CreateCommand();
        drop.CommandText = """
            DECLARE @sql nvarchar(max) =
                N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;' +
                N'DROP DATABASE ' + QUOTENAME(@name) + N';';
            IF DB_ID(@name) IS NOT NULL EXEC sp_executesql @sql;
            """;
        drop.Parameters.AddWithValue("@name", Name);
        await drop.ExecuteNonQueryAsync(CancellationToken.None);
    }
}

/// <summary>The replay read of <see cref="WaveDatabase"/>: one batch, one round trip, for any number of conversations.</summary>
internal sealed class WaveReplayReader(WaveDatabase database) : IDeliveryReader
{
    private const string Sql = """
        DECLARE @r TABLE (cid uniqueidentifier NOT NULL PRIMARY KEY, after_seq bigint NULL, through_seq bigint NULL,
                          after_rev bigint NULL, through_rev bigint NULL, lim int NOT NULL);
        INSERT @r SELECT * FROM OPENJSON(@reads) WITH (cid uniqueidentifier '$.c', after_seq bigint '$.a', through_seq bigint '$.t',
                                                     after_rev bigint '$.ar', through_rev bigint '$.tr', lim int '$.l');
        DECLARE @b TABLE (cid uniqueidentifier NOT NULL PRIMARY KEY, through_seq bigint, through_rev bigint, last_seq bigint,
                          last_rev bigint, v bigint, members_rev bigint, after_seq bigint, after_rev bigint, lim int);
        INSERT @b
        SELECT r.cid, COALESCE(r.through_seq, c.last_seq), COALESCE(r.through_rev, c.last_rev), c.last_seq, c.last_rev,
               m.visible_from_seq, c.members_rev, r.after_seq, r.after_rev, r.lim
        FROM @r r
        JOIN dbo.conversations c ON c.id = r.cid
        JOIN dbo.conversation_members m ON m.conversation_id = r.cid AND m.user_id = @user;
        SELECT cid, through_seq, through_rev, last_seq, last_rev, v, members_rev FROM @b;
        SELECT 0 AS stream, x.* FROM @b b
        CROSS APPLY (SELECT TOP (b.lim + 1) msg.conversation_id, msg.seq, msg.rev, msg.id, msg.sender_id, msg.client_msg_id,
                            msg.body, msg.created_at, msg.deleted_at
                     FROM dbo.messages msg
                     WHERE msg.conversation_id = b.cid
                       AND msg.seq > IIF(b.after_seq > b.v - 1, b.after_seq, b.v - 1) AND msg.seq <= b.through_seq
                     ORDER BY msg.seq) x
        WHERE b.after_seq IS NOT NULL AND b.lim > 0
        UNION ALL
        SELECT 1 AS stream, y.* FROM @b b
        CROSS APPLY (SELECT TOP (b.lim + 1) msg.conversation_id, msg.seq, msg.rev, msg.id, msg.sender_id, msg.client_msg_id,
                            msg.body, msg.created_at, msg.deleted_at
                     FROM dbo.messages msg
                     WHERE msg.conversation_id = b.cid AND msg.rev IS NOT NULL
                       AND msg.rev > b.after_rev AND msg.rev <= b.through_rev AND msg.seq >= b.v
                     ORDER BY msg.rev) y
        WHERE b.after_rev IS NOT NULL AND b.lim > 0;
        """;

    private int _open;
    private int _peakOpen;
    private long _roundTrips;
    private int _failures;

    /// <summary>Reads that failed (SQL error or pool timeout).</summary>
    public int Failures => Volatile.Read(ref _failures);

    /// <summary>SQL round trips made so far.</summary>
    public long RoundTrips => Interlocked.Read(ref _roundTrips);

    /// <summary>The most SQL connections this reader held open at once.</summary>
    public int PeakOpenConnections => Volatile.Read(ref _peakOpen);

    public async Task<IReadOnlyList<ReplayReadResult>> ReadReplayAsync(Guid userId, IReadOnlyList<ReplayRead> reads, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(reads.Select(static r => new Dictionary<string, object?>
        {
            ["c"] = r.ConversationId,
            ["a"] = r.AfterSeq,
            ["t"] = r.ThroughSeq,
            ["ar"] = r.AfterRev,
            ["tr"] = r.ThroughRev,
            ["l"] = r.Limit,
        }));

        int open = Interlocked.Increment(ref _open);
        int peak;
        while (open > (peak = Volatile.Read(ref _peakOpen)) && Interlocked.CompareExchange(ref _peakOpen, open, peak) != peak)
        {
        }

        try
        {
            await using SqlConnection connection = await database.OpenAsync(cancellationToken);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = Sql;
            command.CommandTimeout = 120;
            command.Parameters.Add(new SqlParameter("@reads", SqlDbType.NVarChar, -1) { Value = json });
            command.Parameters.Add(new SqlParameter("@user", SqlDbType.UniqueIdentifier) { Value = userId });
            Interlocked.Increment(ref _roundTrips);
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);

            var bounds = new List<(Guid Cid, long Ts, long Tr, long Ls, long Lr, long V, long Mr)>();
            while (await reader.ReadAsync(cancellationToken))
            {
                bounds.Add((reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6)));
            }

            var appended = new Dictionary<Guid, List<ChatMessageRecord>>();
            var changed = new Dictionary<Guid, List<ChatMessageRecord>>();
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var record = new ChatMessageRecord(
                    reader.GetGuid(4),
                    reader.GetGuid(1),
                    reader.GetInt64(2),
                    reader.GetValue(3) is long rev ? rev : 0,
                    reader.GetGuid(5),
                    reader.GetGuid(6),
                    reader.GetValue(7) as string,
                    null,
                    reader.GetDateTime(8),
                    reader.GetValue(9) is DateTime deleted ? deleted : null);
                Dictionary<Guid, List<ChatMessageRecord>> target = reader.GetInt32(0) == 0 ? appended : changed;
                if (!target.TryGetValue(record.ConversationId, out List<ChatMessageRecord>? list))
                {
                    target[record.ConversationId] = list = [];
                }

                list.Add(record);
            }

            var limits = reads.ToDictionary(static r => r.ConversationId, static r => r.Limit);
            return
            [
                .. bounds.Select(b =>
                {
                    int limit = limits[b.Cid];
                    List<ChatMessageRecord> a = appended.GetValueOrDefault(b.Cid) ?? [];
                    List<ChatMessageRecord> c = changed.GetValueOrDefault(b.Cid) ?? [];
                    return new ReplayReadResult(
                        b.Cid, b.Ts, b.Tr, b.Ls, b.Lr, b.V, b.Mr,
                        [.. a.Take(limit)], [.. c.Take(limit)], a.Count <= limit, c.Count <= limit);
                }),
            ];
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            // InvalidOperationException: the pool had no free connection within the connect timeout.
            Interlocked.Increment(ref _failures);
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
        finally
        {
            Interlocked.Decrement(ref _open);
        }
    }

    public Task<ForwardPage?> ReadForwardAsync(Guid conversationId, long afterSeq, long? throughSeq, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<RecentPage> ReadRecentAsync(DateTime fromUtc, Guid? afterId, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
