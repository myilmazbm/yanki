using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Yanki.Core.Search;
using Yanki.Data.Modeling;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Search;

/// <summary>SQL helpers for the search node's tests: messages and change rows written directly, with chosen ids and times.</summary>
internal static class SearchSqlKit
{
    /// <summary>A UUIDv7-shaped id whose time is <paramref name="at"/> (random tail).</summary>
    public static Guid IdAt(DateTimeOffset at)
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        long ms = at.ToUnixTimeMilliseconds();
        bytes[0] = (byte)(ms >> 40);
        bytes[1] = (byte)(ms >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[2..], (uint)ms);
        bytes[6] = (byte)(0x70 | (bytes[6] & 0x0F));
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>SQL Server's clock.</summary>
    public static async Task<DateTimeOffset> SqlNowAsync(YankiDatabaseFixture fixture) =>
        new(DateTime.SpecifyKind((await fixture.ScalarAsync<DateTime>("SELECT SYSUTCDATETIME();", CancellationToken.None))!, DateTimeKind.Utc));

    /// <summary>Inserts a message with the given id and seq and raises the conversation's <c>last_seq</c>.</summary>
    public static async Task InsertMessageAsync(
        YankiDatabaseFixture fixture, Guid conversationId, long seq, Guid id, string body, SqlConnection? connection = null, SqlTransaction? transaction = null)
    {
        const string Sql = """
            INSERT INTO dbo.messages (conversation_id, seq, id, sender_id, kind, client_msg_id, body, created_at)
            VALUES (@c, @s, @id, @sender, 0, NEWID(), @body, SYSUTCDATETIME());
            UPDATE dbo.conversations SET last_seq = CASE WHEN last_seq < @s THEN @s ELSE last_seq END WHERE id = @c;
            """;
        SqlConnection? owned = connection is null ? await fixture.OpenAsync(CancellationToken.None) : null;
        try
        {
            await using var command = new SqlCommand(Sql, connection ?? owned, transaction);
            command.Parameters.Add("@c", System.Data.SqlDbType.UniqueIdentifier).Value = conversationId;
            command.Parameters.Add("@s", System.Data.SqlDbType.BigInt).Value = seq;
            command.Parameters.Add("@id", System.Data.SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(id);
            command.Parameters.Add("@sender", System.Data.SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
            command.Parameters.Add("@body", System.Data.SqlDbType.NVarChar, 4000).Value = body;
            await command.ExecuteNonQueryAsync();
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync();
            }
        }
    }

    /// <summary>Edits a message's body and writes its change row (kind 0) in one transaction, like the edit batch.</summary>
    public static Task EditAsync(YankiDatabaseFixture fixture, Guid conversationId, long seq, string body) =>
        ChangeAsync(fixture, conversationId, seq, body, kind: 0);

    /// <summary>Deletes a message (soft) and writes its change row (kind 1).</summary>
    public static Task DeleteAsync(YankiDatabaseFixture fixture, Guid conversationId, long seq) =>
        ChangeAsync(fixture, conversationId, seq, null, kind: 1);

    /// <summary>Inserts a change row with a chosen <c>changed_at</c> age; returns its id.</summary>
    public static async Task<long> InsertChangeAsync(
        YankiDatabaseFixture fixture, Guid conversationId, long seq, TimeSpan age, SqlConnection? connection = null, SqlTransaction? transaction = null)
    {
        const string Sql = """
            INSERT INTO dbo.message_changes (conversation_id, seq, message_id, rev, kind, changed_at)
            SELECT m.conversation_id, m.seq, m.id, 1, 0, DATEADD(millisecond, -@age_ms, SYSUTCDATETIME())
            FROM dbo.messages AS m WHERE m.conversation_id = @c AND m.seq = @s;
            SELECT CONVERT(bigint, SCOPE_IDENTITY());
            """;
        SqlConnection? owned = connection is null ? await fixture.OpenAsync(CancellationToken.None) : null;
        try
        {
            await using var command = new SqlCommand(Sql, connection ?? owned, transaction);
            command.Parameters.Add("@c", System.Data.SqlDbType.UniqueIdentifier).Value = conversationId;
            command.Parameters.Add("@s", System.Data.SqlDbType.BigInt).Value = seq;
            command.Parameters.Add("@age_ms", System.Data.SqlDbType.Int).Value = (int)age.TotalMilliseconds;
            return (long)(await command.ExecuteScalarAsync())!;
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync();
            }
        }
    }

    /// <summary>The largest change id so far (0 when none).</summary>
    public static async Task<long> MaxChangeIdAsync(YankiDatabaseFixture fixture) =>
        await fixture.ScalarAsync<long>("SELECT ISNULL(MAX(id), 0) FROM dbo.message_changes;", CancellationToken.None);

    private static async Task ChangeAsync(YankiDatabaseFixture fixture, Guid conversationId, long seq, string? body, byte kind)
    {
        const string Sql = """
            SET XACT_ABORT ON;
            BEGIN TRAN;
            UPDATE dbo.messages
               SET body = @body, deleted_at = CASE WHEN @kind = 1 THEN SYSUTCDATETIME() ELSE deleted_at END,
                   edited_at = CASE WHEN @kind = 0 THEN SYSUTCDATETIME() ELSE edited_at END
             WHERE conversation_id = @c AND seq = @s;
            INSERT INTO dbo.message_changes (conversation_id, seq, message_id, rev, kind, changed_at)
            SELECT m.conversation_id, m.seq, m.id, 1, @kind, SYSUTCDATETIME()
            FROM dbo.messages AS m WHERE m.conversation_id = @c AND m.seq = @s;
            COMMIT;
            """;
        await using var connection = await fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(Sql, connection);
        command.Parameters.Add("@c", System.Data.SqlDbType.UniqueIdentifier).Value = conversationId;
        command.Parameters.Add("@s", System.Data.SqlDbType.BigInt).Value = seq;
        command.Parameters.Add("@body", System.Data.SqlDbType.NVarChar, 4000).Value = (object?)body ?? DBNull.Value;
        command.Parameters.Add("@kind", System.Data.SqlDbType.TinyInt).Value = kind;
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// An in-memory index engine for the search node's tests (m3-search-index writes the real one). Committed state survives a
/// close and reopen of the same directory, uncommitted state does not, like a real index after a crash.
/// </summary>
internal sealed class FakeIndexEngine : ISearchIndexEngine
{
    private readonly ConcurrentDictionary<string, FakeIndexStore> _stores = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every handle opened, in order.</summary>
    public ConcurrentQueue<FakeIndexHandle> Opened { get; } = new();

    /// <summary>Fails the next apply with this exception (once).</summary>
    public Exception? FailNextApply { get; set; }

    public ValueTask<ISearchIndexHandle> OpenAsync(string directory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        FakeIndexStore store = _stores.GetOrAdd(directory, _ => new FakeIndexStore());
        var handle = new FakeIndexHandle(this, directory, store);
        Opened.Enqueue(handle);
        return ValueTask.FromResult<ISearchIndexHandle>(handle);
    }

    /// <summary>The committed documents of <paramref name="directory"/>.</summary>
    public IReadOnlyDictionary<Guid, SearchDocument> Committed(string directory) =>
        _stores.TryGetValue(directory, out FakeIndexStore? store) ? store.Committed : new Dictionary<Guid, SearchDocument>();

    internal sealed class FakeIndexStore
    {
        public Dictionary<Guid, SearchDocument> Committed { get; set; } = [];

        public SearchFeedPosition? Position { get; set; }
    }

    internal Exception? TakeFailure()
    {
        Exception? failure = FailNextApply;
        FailNextApply = null;
        return failure;
    }
}

/// <summary>One open fake index.</summary>
internal sealed class FakeIndexHandle : ISearchIndexHandle
{
    private readonly FakeIndexEngine _engine;
    private readonly FakeIndexEngine.FakeIndexStore _store;
    private readonly Lock _gate = new();
    private Dictionary<Guid, SearchDocument> _live;

    public FakeIndexHandle(FakeIndexEngine engine, string directory, FakeIndexEngine.FakeIndexStore store)
    {
        _engine = engine;
        _store = store;
        Directory = directory;
        _live = new Dictionary<Guid, SearchDocument>(store.Committed);
        CommittedPosition = store.Position;
    }

    public string Directory { get; }

    public long DocumentCount
    {
        get
        {
            lock (_gate)
            {
                return _live.Count;
            }
        }
    }

    public SearchFeedPosition? CommittedPosition { get; private set; }

    public bool Disposed { get; private set; }

    /// <summary>Every upserted document in the order it was applied.</summary>
    public List<Guid> AppliedOrder { get; } = [];

    /// <summary>Every deletion (a placeholder in the real index) in the order it was applied.</summary>
    public List<Guid> DeletedOrder { get; } = [];

    /// <summary>The live documents (applied, committed or not).</summary>
    public Dictionary<Guid, SearchDocument> Live
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<Guid, SearchDocument>(_live);
            }
        }
    }

    public ValueTask ApplyAsync(SearchIndexBatch batch, CancellationToken cancellationToken)
    {
        if (_engine.TakeFailure() is { } failure)
        {
            throw failure;
        }

        lock (_gate)
        {
            foreach (SearchDocument document in batch.Upserts)
            {
                _live[document.MessageId] = document;
                AppliedOrder.Add(document.MessageId);
            }

            // The fake keeps live messages only: a deletion (a placeholder in the real index) removes the message.
            foreach (SearchDeletion deletion in batch.Deletions)
            {
                _live.Remove(deletion.MessageId);
                DeletedOrder.Add(deletion.MessageId);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask CommitAsync(SearchFeedPosition position, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _store.Committed = new Dictionary<Guid, SearchDocument>(_live);
            _store.Position = position;
            CommittedPosition = position;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<SearchIndexPage> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new SearchIndexPage(SearchIndexStatus.Ok, [], ReadOnlyMemory<byte>.Empty));

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
