using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Users;
using Yanki.Data.Chat;

namespace Yanki.Data.Users;

/// <summary>
/// The organisation directory (T7, K11 b; docs/protocol.md "Kullanıcı dizini") over <c>dbo.users</c>, every identity
/// source alike.
/// <list type="bullet">
/// <item><b>Resolve</b> reads SQL on every call: one statement, a clustered-key seek per id (at most 200), active and
/// inactive users and bots alike (a deleted user is a tombstone row, so old senders keep their names).</item>
/// <item><b>Search</b> answers from a node-local <see cref="UserDirectoryIndex"/> of the active users that are not bots,
/// by display name and UPN (a user without a UPN by display name only). Before it answers, the index is confirmed
/// against SQL when its last confirmation is older than <see cref="ProbeInterval"/>: a probe (row count and a sum of
/// per-row hashes of the four directory columns and the bot flag, one scan of <c>users</c>) and, when the probe differs or
/// <see cref="FullReloadInterval"/> has passed, a reload of the searchable rows. So a search never answers from a view
/// more than <see cref="ProbeInterval"/> older than SQL (plus the probe's own run), whatever wrote the rows
/// (directory sync, sign-in, CLI, tests), and per keystroke no SQL runs at all.</item>
/// </list>
/// Singleton, thread-safe, callable without a DI scope. Transient failures throw <see cref="DataUnavailableException"/>
/// (also when a probe is due and fails: the search does not answer from an unconfirmed view). Logs no name, UPN or query.
/// <para>
/// A refresh is one shared task per node on the node's lifetime token: a caller that gives up (the people picker cancels
/// the previous request on every keystroke) stops waiting but does not cancel the probe or reload the others wait for.
/// After a refresh fails with a transient error, searches answer <see cref="DataUnavailableException"/> at once for
/// <see cref="RetryDelay"/> instead of starting another full scan of <c>users</c> against a struggling server.
/// </para>
/// </summary>
public sealed partial class SqlUserDirectory : IUserDirectory, IDisposable
{
    /// <summary>How long a confirmed index answers searches before SQL is asked again.</summary>
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);

    /// <summary>The index is reloaded at least this often, whatever the probe says (the fingerprint can collide by chance).</summary>
    public static readonly TimeSpan FullReloadInterval = TimeSpan.FromMinutes(10);

    /// <summary>After a failed refresh, no new one starts sooner than this; searches meanwhile fail at once.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    // The fingerprint: the row count and the sum (bigint) of a per-row term, the first 32 bits of SHA-256 over an
    // unambiguous encoding of the columns that change what the search shows (the key, state, the bot flag, and the two
    // searched texts, each text length-prefixed, a missing UPN as 0xFFFFFFFF). A changed row's term is a new pseudo-random
    // value whatever the change, so changes made together (two users disabled, a rename swapped between two users) cancel
    // only by chance, about 2^-32. A linear checksum (CHECKSUM_AGG over BINARY_CHECKSUM) cancels them structurally.
    /// <summary>The probe: the fingerprint alone (internal for the 50,000-user measurement).</summary>
    internal const string ProbeSql = """
        SET NOCOUNT ON;
        SELECT COUNT_BIG(*), ISNULL(SUM(CAST(CAST(SUBSTRING(HASHBYTES('SHA2_256',
            CAST(id AS binary(16)) + CAST(state AS binary(1)) + CAST(is_bot AS binary(1))
            + CAST(DATALENGTH(display_name) AS binary(4)) + CAST(display_name AS varbinary(512))
            + ISNULL(CAST(DATALENGTH(upn) AS binary(4)) + CAST(upn AS varbinary(2048)), 0xFFFFFFFF)), 1, 4) AS int) AS bigint)), 0)
        FROM dbo.users;
        """;

    // The fingerprint first: a change between the two statements makes the next probe differ, so nothing is missed.
    private const string LoadSql = ProbeSql + " " + """
        SELECT id, display_name, upn FROM dbo.users WHERE state = 0 AND is_bot = 0;
        """;

    // One seek on the clustered key per id; the caller de-duplicated and bounded the list.
    private const string ResolveSql = """
        SET NOCOUNT ON;
        SELECT u.id, u.display_name, u.upn, u.state
        FROM OPENJSON(@ids) WITH (id uniqueidentifier '$') AS j
        JOIN dbo.users AS u ON u.id = j.id;
        """;

    private readonly SqlConnectionSource _connections;
    private readonly TimeProvider _time;
    private readonly ILogger<SqlUserDirectory> _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _stopping;
    private readonly Lock _gate = new();
    private volatile Snapshot? _snapshot;
    private long _generation;
    private Task<Snapshot>? _refreshing; // guarded by _gate; the running (or last) shared refresh
    private Failure? _lastFailure; // guarded by _gate; cleared by a successful refresh
    private int _disposed;

    /// <summary>Creates the directory.</summary>
    public SqlUserDirectory(SqlConnectionSource connections, TimeProvider time, ILogger<SqlUserDirectory> logger)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _connections = connections;
        _time = time;
        _logger = logger;
        _stopping = _lifetime.Token;
    }

    /// <summary>
    /// Makes the next search on this node confirm its index against SQL first, however recent the last confirmation.
    /// For a writer on this node that wants its own change searchable at once (a test seeder, an admin action); other
    /// nodes see it within <see cref="ProbeInterval"/>.
    /// </summary>
    public void Invalidate() => Interlocked.Increment(ref _generation);

    /// <inheritdoc />
    /// <remarks>Idempotent: the container disposes the instance once per registration (concrete type and interface).</remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DirectoryUserRecord>> ResolveAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<DirectoryUserRecord>>([]);
        }

        return ChatSql.RunAsync(
            _connections,
            ResolveSql,
            command => ChatSql.AddIdArray(command, "@ids", userIds),
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                var users = new List<DirectoryUserRecord>();
                while (await reader.ReadAsync(ct))
                {
                    users.Add(ReadUser(reader, active: reader.GetByte(3) == 0));
                }

                return (IReadOnlyList<DirectoryUserRecord>)users;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DirectoryUserRecord>> SearchAsync(string foldedPrefix, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(foldedPrefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        Snapshot snapshot = await CurrentAsync(cancellationToken);
        return snapshot.Index.Search(foldedPrefix, limit);
    }

    /// <summary>
    /// The index, confirmed against SQL within <see cref="ProbeInterval"/>. One shared refresh at a time per node, run on
    /// the node's lifetime token; <paramref name="cancellationToken"/> only ends this caller's wait.
    /// </summary>
    private Task<Snapshot> CurrentAsync(CancellationToken cancellationToken)
    {
        Snapshot? current = _snapshot;
        if (current is not null && IsFresh(current))
        {
            return Task.FromResult(current);
        }

        Task<Snapshot> refresh;
        lock (_gate)
        {
            current = _snapshot;
            if (current is not null && IsFresh(current))
            {
                return Task.FromResult(current); // a shared refresh finished meanwhile
            }

            if (_refreshing is not { IsCompleted: false })
            {
                if (_lastFailure is { } failure && _time.GetElapsedTime(failure.At) < RetryDelay)
                {
                    return Task.FromException<Snapshot>(
                        new DataUnavailableException(DataUnavailableException.DefaultMessage, failure.Exception)
                        {
                            Failure = failure.Exception.Failure,
                        });
                }

                _refreshing = RefreshSharedAsync(current);

                // Observe a failure nobody waits for any more (every caller gave up), so it is not reported as unobserved.
                _ = _refreshing.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            refresh = _refreshing;
        }

        return refresh.WaitAsync(cancellationToken);
    }

    /// <summary>One refresh for every waiter: publishes the new snapshot, or records a transient failure for <see cref="RetryDelay"/>.</summary>
    private async Task<Snapshot> RefreshSharedAsync(Snapshot? current)
    {
        await Task.Yield(); // run outside the caller's lock
        try
        {
            Snapshot refreshed = await RefreshAsync(current, _stopping);
            lock (_gate)
            {
                _snapshot = refreshed;
                _lastFailure = null;
            }

            return refreshed;
        }
        catch (DataUnavailableException ex)
        {
            lock (_gate)
            {
                _lastFailure = new Failure(_time.GetTimestamp(), ex);
            }

            throw;
        }
    }

    private bool IsFresh(Snapshot snapshot) =>
        snapshot.Generation == Interlocked.Read(ref _generation)
        && _time.GetElapsedTime(snapshot.ConfirmedAt) < ProbeInterval;

    private async Task<Snapshot> RefreshAsync(Snapshot? current, CancellationToken cancellationToken)
    {
        long generation = Interlocked.Read(ref _generation);
        long startedAt = _time.GetTimestamp();

        if (current is not null && _time.GetElapsedTime(current.LoadedAt, startedAt) < FullReloadInterval)
        {
            Fingerprint seen = await ChatSql.RunAsync(
                _connections,
                ProbeSql,
                static _ => { },
                static async (command, ct) =>
                {
                    await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct);
                    await reader.ReadAsync(ct);
                    return ReadFingerprint(reader);
                },
                cancellationToken);
            if (seen == current.Fingerprint)
            {
                return current with { ConfirmedAt = startedAt, Generation = generation };
            }
        }

        long loadStarted = Stopwatch.GetTimestamp();
        (Fingerprint fingerprint, List<DirectoryUserRecord> users) = await ChatSql.RunAsync(
            _connections,
            LoadSql,
            static _ => { },
            static async (command, ct) =>
            {
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                Fingerprint read = ReadFingerprint(reader);
                await reader.NextResultAsync(ct);
                var rows = new List<DirectoryUserRecord>();
                while (await reader.ReadAsync(ct))
                {
                    rows.Add(ReadUser(reader, active: true));
                }

                return (read, rows);
            },
            cancellationToken);

        UserDirectoryIndex index = UserDirectoryIndex.Build(users);
        double elapsedMs = Stopwatch.GetElapsedTime(loadStarted).TotalMilliseconds;
        LogReloaded(_logger, index.Count, elapsedMs);
        return new Snapshot(index, fingerprint, startedAt, startedAt, generation);
    }

    /// <summary>Columns <c>id, display_name, upn</c> (rows are buffered by the default command behaviour: no blocking read).</summary>
    private static DirectoryUserRecord ReadUser(SqlDataReader reader, bool active) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), active);

    private static Fingerprint ReadFingerprint(SqlDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1));

    [LoggerMessage(EventId = YankiLogEventIds.UsersFirst, Level = LogLevel.Debug,
        Message = "User directory index reloaded: {Count} active users in {ElapsedMs} ms.")]
    private static partial void LogReloaded(ILogger logger, int count, double elapsedMs);

    /// <summary>What the probe reads: the row count and the sum of the per-row hash terms.</summary>
    private readonly record struct Fingerprint(long Rows, long Checksum);

    /// <summary>An index and when it was loaded and last confirmed (<see cref="TimeProvider"/> timestamps).</summary>
    private sealed record Snapshot(UserDirectoryIndex Index, Fingerprint Fingerprint, long LoadedAt, long ConfirmedAt, long Generation);

    /// <summary>The last failed refresh and when it failed (a <see cref="TimeProvider"/> timestamp).</summary>
    private sealed record Failure(long At, DataUnavailableException Exception);
}
