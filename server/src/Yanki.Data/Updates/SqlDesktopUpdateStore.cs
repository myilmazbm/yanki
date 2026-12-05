using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Data;
using Yanki.Data.Chat;

namespace Yanki.Data.Updates;

/// <summary>
/// <see cref="IDesktopUpdateStore"/> over raw ADO.NET (m4-updates-server).
/// </summary>
/// <remarks>
/// <para>
/// <b>Writers.</b> A publish and a withdrawal each run in one transaction that first takes the exclusive application lock
/// <see cref="LockResource"/>: two runs, from one node or two, are serialized, and the second reads what the first
/// committed, so "the sequence is greater than every stored one" holds at commit and not only when it was read (RCSI is on:
/// a statement sees what was committed when it started, which is after the lock was granted). A run that fails or is
/// cancelled rolls back whole; the routes never see half of a change.
/// </para>
/// <para>
/// <b>The package GET.</b> Each request reads the release's row without the package column (one clustered key seek), so a
/// withdrawal answers 404 on every node with its commit. The bytes come from a per-node cache of at most
/// <see cref="CachedPackages"/> versions, filled from SQL with one sequential read per version and node and checked against
/// the stored length and SHA-256 before they are used. Streaming every request from SQL would tie a pooled SQL
/// connection, and a SQL worker, to the speed of each anonymous client for the whole transfer (tens of seconds for a
/// desktop on a slow link): ten thousand desktops opening on a Monday morning would empty the pool the chat paths share.
/// From the cache a request holds no connection while it writes; the memory is the cached packages, not a copy per
/// request. A version is immutable once stored (publish refuses an existing version; nothing deletes a release row), and
/// the cache also compares the row's SHA-256 before it serves an entry.
/// </para>
/// </remarks>
public sealed partial class SqlDesktopUpdateStore : IDesktopUpdateStore, IDisposable
{
    /// <summary>The application lock every publish and withdrawal takes (transaction-owned, exclusive).</summary>
    public const string LockResource = "yanki.desktop-updates";

    /// <summary>The largest package <c>publish</c> accepts: 64 MiB (the thin shell's MSI is about 10-15 MB).</summary>
    public const long MaxPackageBytes = 64L * 1024 * 1024;

    /// <summary>How many versions' packages a node keeps in memory: the offered one and the one before it.</summary>
    public const int CachedPackages = 2;

    private const int LockTimeoutMs = 30_000;

    private readonly SqlConnectionSource _connections;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _fill = new(1, 1);
    private readonly Lock _cacheLock = new();
    private readonly CacheEntry?[] _cache = new CacheEntry?[CachedPackages];
    private long _uses;
    private long _packageFills;

    public SqlDesktopUpdateStore(SqlConnectionSource connections, TimeProvider time, ILogger<SqlDesktopUpdateStore>? logger = null)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>How many times a package was read from SQL into the cache on this node (tests and diagnostics).</summary>
    public long PackageFills => Interlocked.Read(ref _packageFills);

    /// <inheritdoc />
    public void Dispose() => _fill.Dispose();

    /// <inheritdoc />
    public Task<StoredUpdateEnvelope?> ReadLatestEnvelopeAsync(CancellationToken cancellationToken) =>
        RunAsync(
            static async (connection, store, token) =>
            {
                await using SqlCommand command = store._connections.NewCommand(LatestEnvelopeSql, connection);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(token);
                return await reader.ReadAsync(token) ? ReadEnvelope(reader) : null;
            },
            cancellationToken);

    /// <inheritdoc />
    public async Task<DesktopPackage?> GetPackageAsync(DesktopVersion version, CancellationToken cancellationToken)
    {
        string key = version.ToString();
        (long Size, byte[] Sha256)? row = await RunAsync(
            async (connection, store, token) =>
            {
                await using SqlCommand command = store._connections.NewCommand(
                    "SELECT package_size, package_sha256 FROM dbo.desktop_releases WHERE version = @version AND withdrawn_at IS NULL;",
                    connection);
                AddVersion(command, "@version", key);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, token);
                return await reader.ReadAsync(token) ? (reader.GetInt64(0), (byte[])reader[1]) : ((long, byte[])?)null;
            },
            cancellationToken);

        if (row is not { } found)
        {
            return null;
        }

        if (TryCached(key, found.Sha256) is { } cached)
        {
            return cached;
        }

        await _fill.WaitAsync(cancellationToken);
        try
        {
            // Another request may have filled it while this one waited.
            if (TryCached(key, found.Sha256) is { } filled)
            {
                return filled;
            }

            byte[]? bytes = await ReadPackageAsync(key, found.Size, found.Sha256, cancellationToken);
            if (bytes is null)
            {
                return null;
            }

            var package = new DesktopPackage(version, found.Size, found.Sha256, bytes);
            Remember(key, package);
            return package;
        }
        finally
        {
            _fill.Release();
        }
    }

    /// <inheritdoc />
    public Task<UpdateChange> PublishAsync(NewDesktopRelease release, NewUpdateEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(release.Package.LongLength, MaxPackageBytes, nameof(release));
        if (release.Package.LongLength != release.Description.Size
            || envelope.Version != release.Description.Version)
        {
            throw new ArgumentException("The release and its envelope must describe the same version and size.", nameof(release));
        }

        return RunAsync(
            async (connection, store, token) =>
            {
                await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
                await store.LockAsync(connection, transaction, token);

                string version = release.Description.Version.ToString();
                State state = await store.ReadStateAsync(connection, transaction, envelope, version, null, token);
                if (state.SameSequence is { } same)
                {
                    return new UpdateChange(
                        same.Manifest.AsSpan().SequenceEqual(envelope.Manifest) && same.Signature.AsSpan().SequenceEqual(envelope.Signature)
                            ? UpdateChangeOutcome.AlreadyDone
                            : UpdateChangeOutcome.SequenceNotGreater,
                        state.Highest);
                }

                if (state.Highest >= envelope.Sequence)
                {
                    return new UpdateChange(UpdateChangeOutcome.SequenceNotGreater, state.Highest);
                }

                if (state.First is { } existing)
                {
                    return new UpdateChange(UpdateChangeOutcome.VersionExists, state.Highest, existing);
                }

                DateTime now = SqlTime.UtcNow(store._time);
                await using (SqlCommand insert = store._connections.NewCommand(
                    """
                    INSERT dbo.desktop_releases (version, package, package_size, package_sha256, published_at, withdrawn_at)
                    VALUES (@version, @package, @size, @sha256, @published_at, NULL);
                    SELECT DATALENGTH(package), HASHBYTES('SHA2_256', package) FROM dbo.desktop_releases WHERE version = @version;
                    """,
                    connection))
                {
                    insert.Transaction = transaction;
                    AddVersion(insert, "@version", version);
                    insert.Parameters.Add("@package", SqlDbType.VarBinary, -1).Value = release.Package;
                    insert.Parameters.Add("@size", SqlDbType.BigInt).Value = release.Description.Size;
                    insert.Parameters.Add("@sha256", SqlDbType.Binary, 32).Value = release.Description.Sha256;
                    SqlTime.AddTimestamp(insert, "@published_at", release.Description.PublishedAt);
                    await using SqlDataReader reader = await insert.ExecuteReaderAsync(token);
                    if (!await reader.ReadAsync(token)
                        || reader.GetInt64(0) != release.Description.Size
                        || !((byte[])reader[1]).AsSpan().SequenceEqual(release.Description.Sha256))
                    {
                        await reader.DisposeAsync();
                        await transaction.RollbackAsync(token);
                        return new UpdateChange(UpdateChangeOutcome.PackageCorrupted, state.Highest);
                    }
                }

                await store.InsertEnvelopeAsync(connection, transaction, envelope, now, token);
                await transaction.CommitAsync(token);
                return new UpdateChange(UpdateChangeOutcome.Done, envelope.Sequence);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<UpdateChange> WithdrawAsync(
        DesktopVersion withdrawn,
        ReleaseDescription? fallback,
        NewUpdateEnvelope envelope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Version != fallback?.Version)
        {
            throw new ArgumentException("The envelope must offer the fallback it describes.", nameof(envelope));
        }

        return RunAsync(
            async (connection, store, token) =>
            {
                await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
                await store.LockAsync(connection, transaction, token);

                State state = await store.ReadStateAsync(
                    connection, transaction, envelope, withdrawn.ToString(), fallback?.Version.ToString(), token);
                if (state.SameSequence is { } same)
                {
                    bool identical = same.Manifest.AsSpan().SequenceEqual(envelope.Manifest)
                        && same.Signature.AsSpan().SequenceEqual(envelope.Signature)
                        && state.First?.WithdrawnAt is not null;
                    return new UpdateChange(
                        identical ? UpdateChangeOutcome.AlreadyDone : UpdateChangeOutcome.SequenceNotGreater,
                        state.Highest,
                        state.First);
                }

                UpdateChangeOutcome? refusal = Refuse(withdrawn, fallback, envelope, state);
                if (refusal is { } outcome)
                {
                    DesktopReleaseRow? about = outcome is UpdateChangeOutcome.FallbackWithdrawn or UpdateChangeOutcome.FallbackMismatch
                        ? state.Second
                        : state.First;
                    return new UpdateChange(outcome, state.Highest, about);
                }

                DateTime now = SqlTime.UtcNow(store._time);
                await using (SqlCommand update = store._connections.NewCommand(
                    "UPDATE dbo.desktop_releases SET withdrawn_at = @now WHERE version = @version AND withdrawn_at IS NULL;",
                    connection))
                {
                    update.Transaction = transaction;
                    AddVersion(update, "@version", withdrawn.ToString());
                    SqlTime.AddTimestamp(update, "@now", now);
                    await update.ExecuteNonQueryAsync(token);
                }

                await store.InsertEnvelopeAsync(connection, transaction, envelope, now, token);
                await transaction.CommitAsync(token);
                store.Forget(withdrawn.ToString());
                return new UpdateChange(UpdateChangeOutcome.Done, envelope.Sequence);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<DesktopUpdateListing> ListAsync(CancellationToken cancellationToken) =>
        RunAsync(
            static async (connection, store, token) =>
            {
                await using SqlCommand command = store._connections.NewCommand(
                    "SELECT version, package_size, package_sha256, published_at, withdrawn_at FROM dbo.desktop_releases;" + LatestEnvelopeSql,
                    connection);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(token);
                var releases = new List<DesktopReleaseRow>();
                while (await reader.ReadAsync(token))
                {
                    releases.Add(ReadRelease(reader, 0));
                }

                await reader.NextResultAsync(token);
                StoredUpdateEnvelope? latest = await reader.ReadAsync(token) ? ReadEnvelope(reader) : null;
                releases.Sort(static (a, b) => b.Version.CompareTo(a.Version));
                return new DesktopUpdateListing(releases, latest);
            },
            cancellationToken);

    private const string LatestEnvelopeSql =
        "SELECT TOP (1) sequence, key_id, manifest, signature, version, stored_at FROM dbo.desktop_update_envelopes ORDER BY sequence DESC;";

    private static UpdateChangeOutcome? Refuse(
        DesktopVersion withdrawn,
        ReleaseDescription? fallback,
        NewUpdateEnvelope envelope,
        State state)
    {
        if (state.Highest >= envelope.Sequence)
        {
            return UpdateChangeOutcome.SequenceNotGreater;
        }

        if (state.First is not { } target)
        {
            return UpdateChangeOutcome.VersionUnknown;
        }

        if (target.WithdrawnAt is not null)
        {
            return UpdateChangeOutcome.AlreadyWithdrawn;
        }

        if (fallback is null)
        {
            return null;
        }

        if (fallback.Version == withdrawn)
        {
            return UpdateChangeOutcome.FallbackIsWithdrawn;
        }

        if (state.Second is not { } offered)
        {
            return UpdateChangeOutcome.FallbackUnknown;
        }

        if (offered.WithdrawnAt is not null)
        {
            return UpdateChangeOutcome.FallbackWithdrawn;
        }

        return offered.Size == fallback.Size
            && offered.Sha256.AsSpan().SequenceEqual(fallback.Sha256)
            && offered.PublishedAt == fallback.PublishedAt
                ? null
                : UpdateChangeOutcome.FallbackMismatch;
    }

    private async Task LockAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using SqlCommand command = _connections.NewCommand(
            """
            DECLARE @granted int;
            EXEC @granted = sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @timeout;
            SELECT @granted;
            """,
            connection);
        command.Transaction = transaction;
        command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = LockResource;
        command.Parameters.Add("@timeout", SqlDbType.Int).Value = LockTimeoutMs;
        object? granted = await command.ExecuteScalarAsync(cancellationToken);
        if (granted is not int code || code < 0)
        {
            // -1: another publish or withdrawal held the lock for the whole timeout. Treated like any other transient
            // failure: nothing was changed and the same command can be run again.
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage)
            {
                Failure = new DataFailure(DataFailureStage.Statement, "update_lock_timeout", granted is int c ? c : 0, 0, LockTimeoutMs),
            };
        }
    }

    private async Task<State> ReadStateAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        NewUpdateEnvelope envelope,
        string first,
        string? second,
        CancellationToken cancellationToken)
    {
        await using SqlCommand command = _connections.NewCommand(
            """
            SELECT manifest, signature FROM dbo.desktop_update_envelopes WHERE sequence = @sequence;
            SELECT TOP (1) sequence FROM dbo.desktop_update_envelopes ORDER BY sequence DESC;
            SELECT version, package_size, package_sha256, published_at, withdrawn_at FROM dbo.desktop_releases
            WHERE version = @first OR version = @second;
            """,
            connection);
        command.Transaction = transaction;
        command.Parameters.Add("@sequence", SqlDbType.BigInt).Value = envelope.Sequence;
        AddVersion(command, "@first", first);
        AddVersion(command, "@second", second);

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        (byte[] Manifest, byte[] Signature)? same = await reader.ReadAsync(cancellationToken)
            ? ((byte[])reader[0], (byte[])reader[1])
            : null;
        await reader.NextResultAsync(cancellationToken);
        long highest = await reader.ReadAsync(cancellationToken) ? reader.GetInt64(0) : 0;
        await reader.NextResultAsync(cancellationToken);
        DesktopReleaseRow? firstRow = null;
        DesktopReleaseRow? secondRow = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            DesktopReleaseRow row = ReadRelease(reader, 0);
            if (string.Equals(row.Version.ToString(), first, StringComparison.Ordinal))
            {
                firstRow = row;
            }
            else
            {
                secondRow = row;
            }
        }

        return new State(same, highest, firstRow, secondRow);
    }

    private async Task InsertEnvelopeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        NewUpdateEnvelope envelope,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await using SqlCommand command = _connections.NewCommand(
            """
            INSERT dbo.desktop_update_envelopes (sequence, key_id, manifest, signature, version, stored_at)
            VALUES (@sequence, @key_id, @manifest, @signature, @version, @now);
            """,
            connection);
        command.Transaction = transaction;
        command.Parameters.Add("@sequence", SqlDbType.BigInt).Value = envelope.Sequence;
        command.Parameters.Add("@key_id", SqlDbType.Char, 16).Value = envelope.KeyId;
        command.Parameters.Add("@manifest", SqlDbType.VarBinary, -1).Value = envelope.Manifest;
        command.Parameters.Add("@signature", SqlDbType.Binary, 64).Value = envelope.Signature;
        AddVersion(command, "@version", envelope.Version?.ToString());
        SqlTime.AddTimestamp(command, "@now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Reads one version's package from SQL in sequential access (the column is never materialized by the provider) into
    /// a buffer of exactly the stored size, and checks its length and SHA-256 against the row. Null when the row went
    /// away between the two reads (it does not: rows are never deleted; kept for safety).
    /// </summary>
    private async Task<byte[]?> ReadPackageAsync(string version, long size, byte[] sha256, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        byte[]? bytes = await RunAsync(
            async (connection, store, token) =>
            {
                await using SqlCommand command = store._connections.NewCommand(
                    "SELECT package FROM dbo.desktop_releases WHERE version = @version;",
                    connection);
                AddVersion(command, "@version", version);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(
                    CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, token);
                if (!await reader.ReadAsync(token))
                {
                    return null;
                }

                if (size > MaxPackageBytes)
                {
                    throw new InvalidDataException($"The stored package of {version} is larger than {MaxPackageBytes} bytes.");
                }

                var buffer = new byte[size];
                await using Stream stream = reader.GetStream(0);
                await stream.ReadExactlyAsync(buffer, token);
                if (await stream.ReadAsync(new byte[1], token) != 0)
                {
                    throw new InvalidDataException($"The stored package of {version} is longer than its recorded size.");
                }

                return buffer;
            },
            cancellationToken);

        if (bytes is null)
        {
            return null;
        }

        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(sha256))
        {
            LogPackageCorrupted(_logger, version);
            throw new InvalidDataException($"The stored package of {version} does not match its recorded SHA-256.");
        }

        Interlocked.Increment(ref _packageFills);
        long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LogPackageCached(_logger, version, size, elapsedMs);
        return bytes;
    }

    private DesktopPackage? TryCached(string version, byte[] sha256)
    {
        lock (_cacheLock)
        {
            foreach (CacheEntry? entry in _cache)
            {
                if (entry is not null
                    && string.Equals(entry.Key, version, StringComparison.Ordinal)
                    && entry.Package.Sha256.AsSpan().SequenceEqual(sha256))
                {
                    entry.LastUse = ++_uses;
                    return entry.Package;
                }
            }

            return null;
        }
    }

    private void Remember(string version, DesktopPackage package)
    {
        lock (_cacheLock)
        {
            int slot = 0;
            for (int i = 0; i < _cache.Length; i++)
            {
                if (_cache[i] is null || string.Equals(_cache[i]!.Key, version, StringComparison.Ordinal))
                {
                    slot = i;
                    break;
                }

                if (_cache[i]!.LastUse < _cache[slot]!.LastUse)
                {
                    slot = i;
                }
            }

            _cache[slot] = new CacheEntry(version, package) { LastUse = ++_uses };
        }
    }

    private void Forget(string version)
    {
        lock (_cacheLock)
        {
            for (int i = 0; i < _cache.Length; i++)
            {
                if (_cache[i] is { } entry && string.Equals(entry.Key, version, StringComparison.Ordinal))
                {
                    _cache[i] = null;
                }
            }
        }
    }

    /// <summary>
    /// Opens a connection and runs <paramref name="body"/> with the data interfaces' failure translation: a transient SQL
    /// failure (or the pool's wait running out) becomes <see cref="DataUnavailableException"/>, a cancelled command
    /// <see cref="OperationCanceledException"/>; everything else is a bug and stays as it is.
    /// </summary>
    private async Task<T> RunAsync<T>(
        Func<SqlConnection, SqlDesktopUpdateStore, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        DataFailureStage stage = DataFailureStage.Connection;
        long started = Stopwatch.GetTimestamp();
        try
        {
            SqlConnection connection;
            try
            {
                connection = await _connections.OpenAsync(cancellationToken);
            }
            catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex)
                {
                    Failure = new DataFailure(stage, "pool_timeout", 0, 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
                };
            }

            await using (connection)
            {
                stage = DataFailureStage.Statement;
                started = Stopwatch.GetTimestamp();
                return await body(connection, this, cancellationToken);
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException(null, ex, cancellationToken);
        }
        catch (SqlException ex) when (ChatSql.IsTransient(ex))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex)
            {
                Failure = ChatSql.Describe(ex, stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
            };
        }
    }

    private static void AddVersion(SqlCommand command, string name, string? version) =>
        command.Parameters.Add(name, SqlDbType.VarChar, DesktopVersion.MaxLength).Value = (object?)version ?? DBNull.Value;

    private static StoredUpdateEnvelope ReadEnvelope(SqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        (byte[])reader[2],
        (byte[])reader[3],
        reader.IsDBNull(4) ? null : reader.GetString(4),
        ChatSql.ReadUtc(reader, 5));

    private static DesktopReleaseRow ReadRelease(SqlDataReader reader, int offset)
    {
        string text = reader.GetString(offset);
        if (!DesktopVersion.TryParse(text, out DesktopVersion version))
        {
            throw new InvalidDataException("desktop_releases holds a version that is not in canonical form.");
        }

        return new DesktopReleaseRow(
            version,
            reader.GetInt64(offset + 1),
            (byte[])reader[offset + 2],
            ChatSql.ReadUtc(reader, offset + 3),
            ChatSql.ReadUtcOrNull(reader, offset + 4));
    }

    [LoggerMessage(EventId = 4901, Level = LogLevel.Information, Message = "Desktop package {Version} ({Size} bytes) was read from SQL into this node's cache in {ElapsedMs} ms.")]
    private static partial void LogPackageCached(ILogger logger, string version, long size, long elapsedMs);

    [LoggerMessage(EventId = 4902, Level = LogLevel.Error, Message = "The stored desktop package {Version} does not match its recorded SHA-256; it is not served. Publish a new version and withdraw this one.")]
    private static partial void LogPackageCorrupted(ILogger logger, string version);

    private sealed record State(
        (byte[] Manifest, byte[] Signature)? SameSequence,
        long Highest,
        DesktopReleaseRow? First,
        DesktopReleaseRow? Second);

    private sealed class CacheEntry(string key, DesktopPackage package)
    {
        public string Key { get; } = key;

        public DesktopPackage Package { get; } = package;

        public long LastUse { get; set; }
    }
}
