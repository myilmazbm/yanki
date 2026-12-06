using System.Buffers;
using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Data;
using Yanki.Data.Chat;
using Yanki.Data.ValueGeneration;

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
/// withdrawal answers 404 on every node with its commit; the same statement says whether one of the two highest envelopes
/// offers the version. Those versions (what desktops are offered now, and just before) come from a per-node cache of at
/// most <see cref="CachedPackages"/> versions, filled from SQL with one sequential read per version and node, on the node's
/// lifetime rather than a request's, and checked against the stored length and SHA-256 before they are used; a version
/// that fails the check is remembered and not read again. Streaming every request from SQL would tie a pooled SQL
/// connection, and a SQL worker, to the speed of each anonymous client for the whole transfer (tens of seconds for a
/// desktop on a slow link): ten thousand desktops opening on a Monday morning would empty the pool the chat paths share.
/// From the cache a request holds no connection while it writes; the memory is the cached packages, not a copy per
/// request. Any other published version (no shell is offered it, so an anonymous client asking for old versions in turn
/// must not be able to rotate the cache or make the node hold copies) is streamed from SQL behind
/// <see cref="UncachedStreams"/> slots per node; a request beyond them is answered 503 at once. A version is immutable once
/// stored (publish refuses an existing version; nothing deletes a release row), and the cache also compares the row's
/// SHA-256 before it serves an entry.
/// </para>
/// </remarks>
public sealed partial class SqlDesktopUpdateStore : IDesktopUpdateStore, IDisposable
{
    /// <summary>The application lock every publish and withdrawal takes (transaction-owned, exclusive).</summary>
    public const string LockResource = "yanki.desktop-updates";

    /// <summary>The largest package <c>publish</c> accepts: 64 MiB (the thin shell's MSI is about 10-15 MB).</summary>
    public const long MaxPackageBytes = 64L * 1024 * 1024;

    /// <summary>
    /// How many versions' packages a node keeps in memory. Only versions one of the two highest envelopes offers enter the
    /// cache, so no request can make it hold, or re-read, anything else.
    /// </summary>
    public const int CachedPackages = 2;

    /// <summary>
    /// How many packages of versions the two highest envelopes do not offer a node streams from SQL at once (each holds a
    /// pooled connection for its transfer); one more is answered 503. A shell only downloads what it was just offered, so
    /// these are rare: a shell that read the manifest before the last two envelopes, or someone else.
    /// </summary>
    public const int UncachedStreams = 2;

    /// <summary><c>audit_logs.action</c> of a publish (docs/data-model.md, the audit table).</summary>
    public const string PublishAuditAction = "desktop_update.publish";

    /// <summary><c>audit_logs.action</c> of a withdrawal.</summary>
    public const string WithdrawAuditAction = "desktop_update.withdraw";

    /// <summary><c>audit_logs.target_type</c> of both; <c>target_id</c> is the release's version.</summary>
    public const string AuditTargetType = "desktop_release";

    /// <summary>The longest <c>audit_logs.actor_name</c>.</summary>
    private const int MaxActorNameLength = 256;

    private const int LockTimeoutMs = 30_000;

    private readonly SqlConnectionSource _connections;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _streams = new(UncachedStreams, UncachedStreams);
    private readonly Lock _cacheLock = new();
    private readonly CacheEntry?[] _cache = new CacheEntry?[CachedPackages];
    private readonly Dictionary<string, Task<byte[]>> _fills = new(StringComparer.Ordinal);
    private readonly HashSet<string> _corrupt = new(StringComparer.Ordinal);
    private long _uses;
    private long _packageFills;

    public SqlDesktopUpdateStore(SqlConnectionSource connections, TimeProvider time, ILogger<SqlDesktopUpdateStore>? logger = null)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>How many times a package was read from SQL for the cache on this node, checked or not (tests and diagnostics).</summary>
    public long PackageFills => Interlocked.Read(ref _packageFills);

    /// <inheritdoc />
    /// <remarks>Cancels a cache fill still running; the stream gate is left to the streams still open, which release it.</remarks>
    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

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
        (long Size, byte[] Sha256, bool Offered)? row = await RunAsync(
            async (connection, store, token) =>
            {
                await using SqlCommand command = store._connections.NewCommand(PackageRowSql, connection);
                AddVersion(command, "@version", key);
                await using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, token);
                return await reader.ReadAsync(token)
                    ? (reader.GetInt64(0), (byte[])reader[1], reader.GetBoolean(2))
                    : ((long, byte[], bool)?)null;
            },
            cancellationToken);

        if (row is not { } found)
        {
            return null;
        }

        if (!found.Offered)
        {
            return await StreamAsync(version, found.Size, found.Sha256, cancellationToken);
        }

        byte[] bytes = await CachedAsync(key, found.Size, found.Sha256, cancellationToken);
        return new DesktopPackage(
            version,
            found.Size,
            found.Sha256,
            new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: false),
            FromCache: true);
    }

    /// <summary>
    /// The release's row without the package column, and whether one of the two highest envelopes offers it (only those
    /// versions enter the cache: what desktops are offered now and what they were offered just before).
    /// </summary>
    private const string PackageRowSql =
        """
        SELECT r.package_size, r.package_sha256,
               CAST(CASE WHEN EXISTS (
                   SELECT 1 FROM (SELECT TOP (2) e.version FROM dbo.desktop_update_envelopes AS e ORDER BY e.sequence DESC) AS recent
                   WHERE recent.version = r.version) THEN 1 ELSE 0 END AS bit)
        FROM dbo.desktop_releases AS r
        WHERE r.version = @version AND r.withdrawn_at IS NULL;
        """;

    /// <inheritdoc />
    public Task<UpdateChange> PublishAsync(NewDesktopRelease release, NewUpdateEnvelope envelope, string actorName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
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
                        state.Highest,
                        state.First);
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
                await store.InsertAuditAsync(connection, transaction, PublishAuditAction, version, envelope, offers: null, actorName, now, token);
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
        string actorName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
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
                    DesktopReleaseRow? about = outcome switch
                    {
                        UpdateChangeOutcome.FallbackWithdrawn or UpdateChangeOutcome.FallbackMismatch => state.Second,
                        UpdateChangeOutcome.WouldStopCurrentOffer => state.Served,
                        _ => state.First,
                    };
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
                await store.InsertAuditAsync(
                    connection, transaction, WithdrawAuditAction, withdrawn.ToString(), envelope, offers: fallback?.Version.ToString() ?? string.Empty, actorName, now, token);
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

        if (fallback is not null)
        {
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

            if (offered.Size != fallback.Size
                || !offered.Sha256.AsSpan().SequenceEqual(fallback.Sha256)
                || offered.PublishedAt != fallback.PublishedAt)
            {
                return UpdateChangeOutcome.FallbackMismatch;
            }
        }

        // Withdrawing an older release must not stop the rollout of the release desktops are offered now: when the served
        // envelope offers another release that stays published, the withdrawal's envelope offers that one (or a higher one).
        return state.Served is { WithdrawnAt: null } served
            && served.Version != withdrawn
            && (fallback is null || fallback.Version < served.Version)
                ? UpdateChangeOutcome.WouldStopCurrentOffer
                : null;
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
            DECLARE @served varchar(13) = (SELECT TOP (1) version FROM dbo.desktop_update_envelopes ORDER BY sequence DESC);
            SELECT manifest, signature FROM dbo.desktop_update_envelopes WHERE sequence = @sequence;
            SELECT TOP (1) sequence FROM dbo.desktop_update_envelopes ORDER BY sequence DESC;
            SELECT version, package_size, package_sha256, published_at, withdrawn_at FROM dbo.desktop_releases
            WHERE version = @first OR version = @second OR version = @served;
            SELECT @served;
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
        var rows = new List<DesktopReleaseRow>(3);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadRelease(reader, 0));
        }

        await reader.NextResultAsync(cancellationToken);
        string? served = await reader.ReadAsync(cancellationToken) && !await reader.IsDBNullAsync(0, cancellationToken)
            ? reader.GetString(0)
            : null;

        DesktopReleaseRow? Row(string? version) =>
            version is null ? null : rows.Find(row => string.Equals(row.Version.ToString(), version, StringComparison.Ordinal));

        return new State(same, highest, Row(first), Row(second), Row(served));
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
    /// The change's <c>audit_logs</c> row, in its transaction: no user id (the command runs as a Windows account, not as a
    /// Yanki user), the account name copied into <c>actor_name</c>, the version as the target, and as data the version, the
    /// sequence and the key id; a withdrawal's also says what the new envelope offers (<c>offers</c>: a version, or null
    /// when it offers none). <paramref name="offers"/> is null for a publish and empty for a withdrawal that offers nothing.
    /// </summary>
    private async Task InsertAuditAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string action,
        string version,
        NewUpdateEnvelope envelope,
        string? offers,
        string actorName,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("version", version);
            json.WriteNumber("sequence", envelope.Sequence);
            json.WriteString("keyId", envelope.KeyId);
            if (offers is { Length: 0 })
            {
                json.WriteNull("offers");
            }
            else if (offers is not null)
            {
                json.WriteString("offers", offers);
            }

            json.WriteEndObject();
        }

        await using SqlCommand command = _connections.NewCommand(
            """
            INSERT INTO dbo.audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
            VALUES (@id, @now, NULL, @actor_name, @action, @target_type, @target_id, NULL, @data);
            """,
            connection);
        command.Transaction = transaction;
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = SequentialGuid.Next();
        SqlTime.AddTimestamp(command, "@now", now);
        command.Parameters.Add("@actor_name", SqlDbType.NVarChar, MaxActorNameLength).Value =
            actorName.Length <= MaxActorNameLength ? actorName : actorName[..MaxActorNameLength];
        command.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = action;
        command.Parameters.Add("@target_type", SqlDbType.NVarChar, 64).Value = AuditTargetType;
        command.Parameters.Add("@target_id", SqlDbType.NVarChar, 128).Value = version;
        command.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value = Encoding.UTF8.GetString(buffer.WrittenSpan);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The cached bytes of an offered version: from the cache, or from the one fill of that version and SHA-256 running on
    /// this node, or from a new fill. A fill runs on the node's lifetime, not on the request: a client that gives up stops
    /// waiting and nothing else, and the requests that wait share one read. A version whose stored bytes failed their
    /// check is remembered and refused without another read (rows never change, so it never heals).
    /// </summary>
    private Task<byte[]> CachedAsync(string version, long size, byte[] sha256, CancellationToken cancellationToken)
    {
        string id = version + "/" + Convert.ToHexStringLower(sha256);
        Task<byte[]>? fill;
        lock (_cacheLock)
        {
            foreach (CacheEntry? entry in _cache)
            {
                if (entry is not null && string.Equals(entry.Id, id, StringComparison.Ordinal))
                {
                    entry.LastUse = ++_uses;
                    return Task.FromResult(entry.Bytes);
                }
            }

            if (_corrupt.Contains(id))
            {
                return Task.FromException<byte[]>(Corrupted(version));
            }

            if (!_fills.TryGetValue(id, out fill))
            {
                CancellationToken lifetime = _lifetime.Token;
                fill = Task.Run(() => FillAsync(id, version, size, sha256, lifetime), CancellationToken.None);
                _fills.Add(id, fill);

                // Observed here, so a fill whose every waiter gave up does not end as an unobserved exception.
                _ = fill.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        return fill.WaitAsync(cancellationToken);
    }

    private async Task<byte[]> FillAsync(string id, string version, long size, byte[] sha256, CancellationToken lifetime)
    {
        try
        {
            byte[] bytes = await ReadPackageAsync(version, size, lifetime)
                ?? throw new InvalidDataException($"The package of {version} went away while it was read.");
            if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(sha256))
            {
                lock (_cacheLock)
                {
                    _corrupt.Add(id);
                }

                LogPackageCorrupted(_logger, version);
                throw Corrupted(version);
            }

            lock (_cacheLock)
            {
                Remember(id, bytes);
            }

            return bytes;
        }
        finally
        {
            lock (_cacheLock)
            {
                _fills.Remove(id);
            }
        }
    }

    private static InvalidDataException Corrupted(string version) =>
        new($"The stored package of {version} does not match its recorded SHA-256.");

    /// <summary>
    /// Streams a version the two highest envelopes do not offer from SQL, behind <see cref="UncachedStreams"/> slots per
    /// node: the returned stream holds the connection, the reader and the slot until it is disposed. A full gate is
    /// answered at once (503), never queued.
    /// </summary>
    private async Task<DesktopPackage> StreamAsync(DesktopVersion version, long size, byte[] sha256, CancellationToken cancellationToken)
    {
        if (!_streams.Wait(0, CancellationToken.None))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage)
            {
                Failure = new DataFailure(DataFailureStage.Connection, "update_streams_busy", 0, 0, 0),
            };
        }

        var owned = new PackageStream(_streams);
        try
        {
            DataFailureStage stage = DataFailureStage.Connection;
            long started = Stopwatch.GetTimestamp();
            try
            {
                try
                {
                    owned.Connection = await _connections.OpenAsync(cancellationToken);
                }
                catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex)
                    {
                        Failure = new DataFailure(stage, "pool_timeout", 0, 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
                    };
                }

                stage = DataFailureStage.Statement;
                started = Stopwatch.GetTimestamp();
                owned.Command = _connections.NewCommand("SELECT package FROM dbo.desktop_releases WHERE version = @version;", owned.Connection);
                AddVersion(owned.Command, "@version", version.ToString());
                owned.Reader = await owned.Command.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, cancellationToken);
                if (!await owned.Reader.ReadAsync(cancellationToken))
                {
                    throw new InvalidDataException($"The package of {version} went away while it was read.");
                }

                owned.Inner = owned.Reader.GetStream(0);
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

            return new DesktopPackage(version, size, sha256, owned, FromCache: false);
        }
        catch
        {
            await owned.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Reads one version's package from SQL in sequential access (the column is never materialized by the provider) into
    /// a buffer of exactly the stored size. Null when the row went away between the two reads (it does not: rows are never
    /// deleted; kept for safety). The caller checks the SHA-256.
    /// </summary>
    private async Task<byte[]?> ReadPackageAsync(string version, long size, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _packageFills);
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

        if (bytes is not null)
        {
            long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            LogPackageCached(_logger, version, size, elapsedMs);
        }

        return bytes;
    }

    /// <summary>Puts a checked package into the cache, in place of the least recently used entry. Called under <see cref="_cacheLock"/>.</summary>
    private void Remember(string id, byte[] bytes)
    {
        int slot = 0;
        for (int i = 0; i < _cache.Length; i++)
        {
            if (_cache[i] is null || string.Equals(_cache[i]!.Id, id, StringComparison.Ordinal))
            {
                slot = i;
                break;
            }

            if (_cache[i]!.LastUse < _cache[slot]!.LastUse)
            {
                slot = i;
            }
        }

        _cache[slot] = new CacheEntry(id, bytes) { LastUse = ++_uses };
    }

    private void Forget(string version)
    {
        string prefix = version + "/";
        lock (_cacheLock)
        {
            for (int i = 0; i < _cache.Length; i++)
            {
                if (_cache[i] is { } entry && entry.Id.StartsWith(prefix, StringComparison.Ordinal))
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

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.DesktopUpdatesFirst + 1, Level = LogLevel.Information, Message = "Desktop package {Version} ({Size} bytes) was read from SQL into this node's cache in {ElapsedMs} ms.")]
    private static partial void LogPackageCached(ILogger logger, string version, long size, long elapsedMs);

    [LoggerMessage(EventId = Core.Diagnostics.YankiLogEventIds.DesktopUpdatesFirst + 2, Level = LogLevel.Error, Message = "The stored desktop package {Version} does not match its recorded SHA-256; it is not served. Publish a new version and withdraw this one.")]
    private static partial void LogPackageCorrupted(ILogger logger, string version);

    /// <param name="SameSequence">The stored envelope with the new envelope's sequence, if any.</param>
    /// <param name="Highest">The highest stored sequence (0 when none).</param>
    /// <param name="First">The release published or withdrawn.</param>
    /// <param name="Second">The release a withdrawal's envelope offers.</param>
    /// <param name="Served">The release the envelope with the highest sequence offers (null when it offers none).</param>
    private sealed record State(
        (byte[] Manifest, byte[] Signature)? SameSequence,
        long Highest,
        DesktopReleaseRow? First,
        DesktopReleaseRow? Second,
        DesktopReleaseRow? Served);

    /// <summary>One cached package; <see cref="Id"/> is the version and the row's SHA-256 (hex), so a cached copy is only served for that row.</summary>
    private sealed class CacheEntry(string id, byte[] bytes)
    {
        public string Id { get; } = id;

        public byte[] Bytes { get; } = bytes;

        public long LastUse { get; set; }
    }

    /// <summary>
    /// A package read from SQL as the response is written. Owns the connection, the command, the reader and one slot of the
    /// stream gate; disposing it (more than once is harmless) releases all of them.
    /// </summary>
    private sealed class PackageStream(SemaphoreSlim gate) : Stream
    {
        private int _disposed;

        public SqlConnection? Connection { get; set; }

        public SqlCommand? Command { get; set; }

        public SqlDataReader? Reader { get; set; }

        public Stream? Inner { get; set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Body.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Body.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Body.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (Inner is not null)
                {
                    await Inner.DisposeAsync();
                }

                if (Reader is not null)
                {
                    await Reader.DisposeAsync();
                }

                if (Command is not null)
                {
                    await Command.DisposeAsync();
                }

                if (Connection is not null)
                {
                    await Connection.DisposeAsync();
                }
            }
            finally
            {
                gate.Release();
            }

            await base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    Inner?.Dispose();
                    Reader?.Dispose();
                    Command?.Dispose();
                    Connection?.Dispose();
                }
                finally
                {
                    gate.Release();
                }
            }

            base.Dispose(disposing);
        }

        private Stream Body => Inner ?? throw new ObjectDisposedException(nameof(PackageStream));
    }
}
