using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Yanki.Core.Data;
using Yanki.Data;
using Yanki.Data.Chat;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Realtime.Inbound;

/// <summary>
/// A throw-away database for the reconnect wave measurement: the product schema (migrations through
/// <see cref="YankiDatabaseFixture"/>), bulk-loaded group conversations, and the product's replay reader
/// (<see cref="SqlDeliveryReader"/>) on a connection pool of the given size, behind a counter of round trips
/// and open connections.
/// </summary>
internal sealed class WaveDatabase : IAsyncDisposable
{
    private readonly YankiDatabaseFixture _fixture;

    private WaveDatabase(YankiDatabaseFixture fixture, int maxPoolSize)
    {
        _fixture = fixture;
        var connectionString = new SqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = maxPoolSize }.ConnectionString;
        Reader = new WaveReplayReader(new SqlDeliveryReader(new SqlConnectionSource(Options.Create(new DatabaseOptions
        {
            ConnectionString = connectionString,
            CommandTimeoutSeconds = 60,
        }))));
    }

    /// <summary>The product's replay reader on this database, counted.</summary>
    public WaveReplayReader Reader { get; }

    public static async Task<WaveDatabase> CreateAsync(int maxPoolSize)
    {
        var fixture = new YankiDatabaseFixture();
        await fixture.InitializeAsync();
        return new WaveDatabase(fixture, maxPoolSize);
    }

    /// <summary>
    /// Bulk-loads <paramref name="users"/>, group conversations with <paramref name="messagesPerConversation"/>
    /// messages each, and the given memberships (everything visible from seq 1).
    /// </summary>
    public async Task SeedAsync(
        IReadOnlyList<Guid> users,
        IReadOnlyList<Guid> conversations,
        IReadOnlyList<(Guid Conversation, Guid User)> members,
        int messagesPerConversation,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        DateTime now = DateTime.UtcNow;

        using var userTable = Table(
            ("id", typeof(Guid)), ("identity_source_id", typeof(Guid)), ("home_domain", typeof(string)), ("user_name", typeof(string)),
            ("display_name", typeof(string)), ("state", typeof(byte)), ("is_org_admin", typeof(bool)), ("is_bot", typeof(bool)),
            ("created_at", typeof(DateTime)), ("updated_at", typeof(DateTime)), ("is_org_admin_granted", typeof(bool)));
        for (int i = 0; i < users.Count; i++)
        {
            userTable.Rows.Add(users[i], _fixture.IdentitySourceId, "corp.example", $"wave-{i}", $"Wave {i}", (byte)0, false, false, now, now, false);
        }

        using var conversationTable = Table(
            ("id", typeof(Guid)), ("type", typeof(byte)), ("home_domain", typeof(string)), ("title", typeof(string)), ("last_seq", typeof(long)),
            ("last_message_at", typeof(DateTime)), ("archived", typeof(bool)), ("created_at", typeof(DateTime)), ("updated_at", typeof(DateTime)),
            ("last_rev", typeof(long)), ("members_rev", typeof(long)));
        foreach (Guid c in conversations)
        {
            conversationTable.Rows.Add(c, (byte)1, "corp.example", "wave", (long)messagesPerConversation, now, false, now, now, 0L, 1L);
        }

        using var memberTable = Table(
            ("conversation_id", typeof(Guid)), ("user_id", typeof(Guid)), ("role", typeof(byte)), ("last_read_seq", typeof(long)),
            ("mention_count", typeof(int)), ("muted", typeof(bool)), ("notify_level", typeof(byte)), ("joined_at", typeof(DateTime)),
            ("visible_from_seq", typeof(long)));
        foreach ((Guid c, Guid u) in members)
        {
            memberTable.Rows.Add(c, u, (byte)0, 0L, 0, false, (byte)0, now, 1L);
        }

        using var messageTable = Table(
            ("conversation_id", typeof(Guid)), ("seq", typeof(long)), ("id", typeof(byte[])), ("sender_id", typeof(Guid)), ("kind", typeof(byte)),
            ("body", typeof(string)), ("client_msg_id", typeof(Guid)), ("created_at", typeof(DateTime)));
        Guid sender = users[0];
        foreach (Guid c in conversations)
        {
            for (long seq = 1; seq <= messagesPerConversation; seq++)
            {
                messageTable.Rows.Add(c, seq, Guid.CreateVersion7().ToByteArray(bigEndian: true), sender, (byte)0, $"Merhaba, bu {seq}. mesaj; çalışma günü özeti.", Guid.CreateVersion7(), now);
            }
        }

        foreach ((string table, DataTable rows) in new[] { ("dbo.users", userTable), ("dbo.conversations", conversationTable), ("dbo.conversation_members", memberTable), ("dbo.messages", messageTable) })
        {
            using var copy = new SqlBulkCopy(connection) { DestinationTableName = table, BulkCopyTimeout = 600, BatchSize = 50_000 };
            foreach (DataColumn column in rows.Columns)
            {
                copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await copy.WriteToServerAsync(rows, cancellationToken);
        }

        await using SqlCommand stats = connection.CreateCommand();
        stats.CommandText = "UPDATE STATISTICS dbo.users; UPDATE STATISTICS dbo.conversations; UPDATE STATISTICS dbo.conversation_members; UPDATE STATISTICS dbo.messages;";
        stats.CommandTimeout = 600;
        await stats.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    private static DataTable Table(params (string Name, Type Type)[] columns)
    {
        var table = new DataTable();
        foreach ((string name, Type type) in columns)
        {
            table.Columns.Add(name, type);
        }

        return table;
    }
}

/// <summary>The product's replay reader, counting its round trips, failures and the most reads open at once.</summary>
internal sealed class WaveReplayReader(IDeliveryReader inner) : IDeliveryReader
{
    private int _open;
    private int _peakOpen;
    private long _roundTrips;
    private int _failures;

    /// <summary>Reads that failed (SQL error or pool timeout).</summary>
    public int Failures => Volatile.Read(ref _failures);

    /// <summary>SQL round trips made so far.</summary>
    public long RoundTrips => Interlocked.Read(ref _roundTrips);

    /// <summary>The most replay reads (each holds one SQL connection) open at once.</summary>
    public int PeakOpenConnections => Volatile.Read(ref _peakOpen);

    public async Task<IReadOnlyList<ReplayReadResult>> ReadReplayAsync(Guid userId, IReadOnlyList<ReplayRead> reads, CancellationToken cancellationToken)
    {
        int open = Interlocked.Increment(ref _open);
        int peak;
        while (open > (peak = Volatile.Read(ref _peakOpen)) && Interlocked.CompareExchange(ref _peakOpen, open, peak) != peak)
        {
        }

        try
        {
            Interlocked.Increment(ref _roundTrips);
            return await inner.ReadReplayAsync(userId, reads, cancellationToken);
        }
        catch (DataUnavailableException)
        {
            Interlocked.Increment(ref _failures);
            throw;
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
