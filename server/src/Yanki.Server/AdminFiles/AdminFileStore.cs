using System.Collections.Frozen;
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Data.ValueGeneration;

namespace Yanki.Server.AdminFiles;

/// <summary>A file policy as the admin routes read and write it (docs/protocol.md "Dosya yönetimi (M4)").</summary>
/// <param name="MaxFileBytes">1 to <see cref="FileContract.MaxFileBytesCeiling"/>.</param>
/// <param name="BlockedExtensions">Lower case, without the dot, no duplicate, in ordinal order.</param>
/// <param name="UnscannedDownloadAllowed">K5.</param>
public sealed record AdminFilePolicy(long MaxFileBytes, IReadOnlyList<string> BlockedExtensions, bool UnscannedDownloadAllowed)
{
    /// <summary>The policy without a <c>file_policy</c> row: the contract's defaults.</summary>
    public static AdminFilePolicy Default { get; } =
        new(FileContract.DefaultMaxFileBytes, Sorted(FileContract.DefaultBlockedExtensions), UnscannedDownloadAllowed: false);

    /// <summary>The same values (the list compared in order: both sides are sorted).</summary>
    public bool SameAs(AdminFilePolicy other) =>
        other is not null
        && MaxFileBytes == other.MaxFileBytes
        && UnscannedDownloadAllowed == other.UnscannedDownloadAllowed
        && BlockedExtensions.SequenceEqual(other.BlockedExtensions, StringComparer.Ordinal);

    /// <summary>
    /// The policy's revision (the wire's <c>revision</c>): the first 16 bytes of the SHA-256 of its canonical text, as 32
    /// lower-case hex digits. Derived from the three values only, so no column is needed: a write based on a read is
    /// refused exactly when the stored values are no longer the ones read (the defaults without a row have one too).
    /// </summary>
    public string Revision
    {
        get
        {
            string canonical = string.Join(
                '\n',
                "file-policy/v1",
                MaxFileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                string.Join(',', BlockedExtensions),
                UnscannedDownloadAllowed ? "1" : "0");
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
            return Convert.ToHexStringLower(hash.AsSpan(0, RevisionBytes));
        }
    }

    /// <summary>Bytes of the hash a revision keeps (32 hex digits).</summary>
    public const int RevisionBytes = 16;

    /// <summary>The list in the stored order (ordinal), so the audit row's two sides compare line by line.</summary>
    public static IReadOnlyList<string> Sorted(IEnumerable<string> extensions) =>
        extensions.Order(StringComparer.Ordinal).ToArray();
}

/// <summary>Who changed the policy: the session's user and the request's client address (the audit row only, never logged).</summary>
public readonly record struct AdminFileActor(Guid UserId, string? IpAddress);

/// <summary>What <see cref="AdminFileStore.WritePolicyAsync"/> did.</summary>
public enum AdminPolicyWriteOutcome
{
    /// <summary>The policy was replaced and the audit row written.</summary>
    Changed,

    /// <summary>The stored policy already had these values: no write, no audit row.</summary>
    Unchanged,

    /// <summary>The stored policy is not the one the write was based on: nothing written.</summary>
    Conflict,
}

/// <summary>The outcome of <see cref="AdminFileStore.WritePolicyAsync"/>.</summary>
/// <param name="Stored">The policy stored now (after the write, or the one that refused it).</param>
/// <param name="Outcome">What happened.</param>
public sealed record AdminPolicyWrite(AdminFilePolicy Stored, AdminPolicyWriteOutcome Outcome);

/// <summary>The state a list shows (the wire's <c>state</c>), stored as <see cref="ScanStatus"/>.</summary>
public enum AdminFileListState : byte
{
    /// <summary><c>harmful</c>: <see cref="ScanStatus.Infected"/>.</summary>
    Harmful = 2,

    /// <summary><c>failed</c>: <see cref="ScanStatus.Failed"/>.</summary>
    Failed = 3,

    /// <summary><c>not-scanned</c>: <see cref="ScanStatus.Skipped"/>.</summary>
    NotScanned = 4,
}

/// <summary>Where a page of a list ended: the last row's completion time and id (the list is newest first).</summary>
public readonly record struct AdminFilePosition(DateTime CreatedAt, Guid Id);

/// <summary>
/// One file of a list. Never its name, conversation or message (K11 a): those columns are not read. The harmful list reads
/// the sender, the SHA-256 and the content's state; the other two read the reason and the node, and neither of the first two.
/// </summary>
public sealed record AdminFileRow(
    Guid Id,
    string MediaType,
    long SizeBytes,
    ScanStatus State,
    DateTime CreatedAt,
    DateTime? ScannedAt,
    Guid? UploaderId = null,
    byte[]? Sha256 = null,
    DateTime? ContentDeletedAt = null,
    ScanDetail? Detail = null,
    string? ScannedBy = null);

/// <summary>A page of a list; <see cref="Next"/> is set when another page exists.</summary>
public sealed record AdminFilePage(IReadOnlyList<AdminFileRow> Rows, AdminFilePosition? Next);

/// <summary>A node's scanner proof as stored (<c>scanner_proofs</c>).</summary>
public sealed record AdminScannerProof(bool Detected, string Provider, string ProviderVersion, long ProvenBytes, DateTime CheckedAt);

/// <summary>A node registered with the worker role, and its proof if it ever made one.</summary>
public sealed record AdminScannerNode(string NodeId, bool Alive, DateTime LastSeenAt, AdminScannerProof? Proof);

/// <summary>The answer of <see cref="AdminFileStore.ReadScannersAsync"/>: the stored file limit and the worker nodes.</summary>
public sealed record AdminScannerState(long FileLimitBytes, IReadOnlyList<AdminScannerNode> Nodes);

/// <summary>
/// The SQL of the admin file routes (m4-admin-files): the policy row read without the cache (the panel shows what is
/// stored, not what this node read up to 30 s ago), its write with the audit row in one transaction, and the lists by
/// state. One short statement or one short transaction each; a transient SQL failure is
/// <see cref="DataUnavailableException"/> (503).
/// </summary>
public sealed class AdminFileStore(SqlConnectionSource connections, TimeProvider time)
{
    /// <summary>The audit action of a policy change (docs/data-model.md, <c>audit_logs</c>).</summary>
    public const string PolicyAuditAction = "file_policy.update";

    /// <summary>The audit target type of a policy change; the target id is always <see cref="PolicyTargetId"/>.</summary>
    public const string PolicyTargetType = "file_policy";

    /// <summary>The single row's key, as the audit row names it.</summary>
    public const string PolicyTargetId = "1";

    private const int MaxIpAddressLength = 45;

    private const string ReadPolicySql =
        "SELECT max_file_bytes, blocked_extensions, allow_unscanned_download FROM file_policy WHERE id = 1;";

    // UPDLOCK + HOLDLOCK: two administrators' writes serialize on the row (or on its absence), so each audit row's "from"
    // is the policy the write really replaced.
    private const string ReadPolicyForWriteSql =
        "SELECT max_file_bytes, blocked_extensions, allow_unscanned_download FROM file_policy WITH (UPDLOCK, HOLDLOCK) WHERE id = 1;";

    private const string WritePolicySql = """
        UPDATE file_policy
           SET max_file_bytes = @max, blocked_extensions = @blocked, allow_unscanned_download = @allow,
               updated_at = @now, updated_by = @actor
         WHERE id = 1;
        IF @@ROWCOUNT = 0
            INSERT INTO file_policy (id, max_file_bytes, blocked_extensions, allow_unscanned_download, updated_at, updated_by)
            VALUES (1, @max, @blocked, @allow, @now, @actor);
        INSERT INTO audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
        VALUES (@audit_id, @now, @actor, NULL, @action, @target_type, @target_id, @ip, @data);
        """;

    // IX_attachments_by_state (scan_status, created_at) INCLUDE (kind, conversation_id, uploader_id, message_id,
    // media_type, size_bytes, sha256, scanned_at, content_deleted_at) WHERE scan_status IN (2, 3, 4): one backward range
    // per page (its key ends with the clustered key, id, so the order needs no sort). The state is a literal on purpose:
    // SQL Server does not match a parameterized predicate to a filtered index. Files only (kind = 0, from the index): a
    // thumbnail is never bound and has no row of its own on the wire. Each list reads only what it shows (K11 a): never
    // file_name, conversation_id or message_id. The harmful list is covered by the index; the other two read scan_detail
    // and scanned_by, which the index does not include, with one clustered key lookup per row of the page (at most 501;
    // adding them to the index is a migration, M4 has its one).
    private const string HarmfulColumns =
        "SELECT TOP (@take) id, media_type, size_bytes, created_at, scanned_at, uploader_id, sha256, content_deleted_at FROM attachments";

    private const string SignalColumns =
        "SELECT TOP (@take) id, media_type, size_bytes, created_at, scanned_at, scan_detail, scanned_by FROM attachments";

    private static readonly FrozenDictionary<AdminFileListState, (string First, string After)> ListSql =
        new[] { AdminFileListState.Harmful, AdminFileListState.Failed, AdminFileListState.NotScanned }
            .ToFrozenDictionary(
                static state => state,
                static state =>
                {
                    string columns = state == AdminFileListState.Harmful ? HarmfulColumns : SignalColumns;
                    string where = $" WHERE scan_status = {(byte)state} AND kind = 0";
                    const string Order = " ORDER BY created_at DESC, id DESC;";
                    return (
                        columns + where + Order,
                        columns + where + " AND (created_at < @at OR (created_at = @at AND id < @id))" + Order);
                });

    /// <summary>Most worker nodes the scanner read answers.</summary>
    public const int MaxScannerNodes = 100;

    // One round trip, two small reads: the stored limit (absent row: the default), then every node registered with the
    // worker role (cluster_nodes holds a handful of rows; no index is needed) with its proof (scanner_proofs' key). Alive
    // is judged by the SQL Server clock, as the cluster judges it.
    private const string ScannersSql = """
        SELECT max_file_bytes FROM file_policy WHERE id = 1;
        SELECT TOP (@max) n.node_id, n.last_seen_at,
               CAST(CASE WHEN n.last_seen_at >= DATEADD(millisecond, -@alive_ms, CAST(SYSUTCDATETIME() AS datetime2(3))) THEN 1 ELSE 0 END AS bit),
               p.provider, p.provider_version, p.proven_size_bytes, p.detected, p.checked_at
          FROM dbo.cluster_nodes AS n
          LEFT JOIN dbo.scanner_proofs AS p ON p.node_id = n.node_id
         WHERE (n.roles & @worker) = @worker
         ORDER BY n.node_id;
        """;

    // Errors after which the same request can succeed (the chat path's set): connection loss, timeouts, deadlock
    // victim, lock timeout, failover and availability. Class >= 20 (connection broken) counts too.
    private static readonly FrozenSet<int> TransientNumbers = new[]
    {
        -2, -1, 2, 53, 64, 121, 233, 258, 1205, 1222, 4060, 4221, 976, 978, 983, 3960, 8628, 8645, 8651,
        10053, 10054, 10060, 10928, 10929, 11001, 40143, 40197, 40501, 40613, 49918, 49919, 49920,
    }.ToFrozenSet();

    /// <summary>The list statement of <paramref name="state"/> (first page, or a page after a cursor); for the plan test.</summary>
    internal static string ListStatement(AdminFileListState state, bool afterCursor) =>
        afterCursor ? ListSql[state].After : ListSql[state].First;

    /// <summary>The stored policy, or <see cref="AdminFilePolicy.Default"/> without the row.</summary>
    public Task<AdminFilePolicy> ReadPolicyAsync(CancellationToken cancellationToken) =>
        RunAsync(
            async ct =>
            {
                await using SqlConnection connection = await connections.OpenAsync(ct).ConfigureAwait(false);
                await using var command = new SqlCommand(ReadPolicySql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
                return await ReadPolicyAsync(command, ct).ConfigureAwait(false) ?? AdminFilePolicy.Default;
            },
            cancellationToken);

    /// <summary>
    /// Replaces the policy (the caller validated it) and writes the audit row in the same transaction: who, from what, to
    /// what. Refused (<see cref="AdminPolicyWriteOutcome.Conflict"/>, nothing written) when the stored policy's revision is
    /// not <paramref name="basedOn"/>: the comparison is made on the row read under the write's own lock, so two writers
    /// serialize and the second one is refused. Nothing changes and no row is written when the stored policy already has
    /// these values.
    /// </summary>
    public Task<AdminPolicyWrite> WritePolicyAsync(AdminFilePolicy policy, string basedOn, AdminFileActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(basedOn);
        return RunAsync(
            async ct =>
            {
                await using SqlConnection connection = await connections.OpenAsync(ct).ConfigureAwait(false);
                await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
                AdminFilePolicy? stored;
                await using (var read = new SqlCommand(ReadPolicyForWriteSql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds })
                {
                    stored = await ReadPolicyAsync(read, ct).ConfigureAwait(false);
                }

                AdminFilePolicy from = stored ?? AdminFilePolicy.Default;
                if (!string.Equals(from.Revision, basedOn, StringComparison.Ordinal))
                {
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return new AdminPolicyWrite(from, AdminPolicyWriteOutcome.Conflict);
                }

                if (stored is not null && stored.SameAs(policy))
                {
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return new AdminPolicyWrite(stored, AdminPolicyWriteOutcome.Unchanged);
                }

                DateTime now = Now();
                await using (var write = new SqlCommand(WritePolicySql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds })
                {
                    write.Parameters.Add("@max", SqlDbType.BigInt).Value = policy.MaxFileBytes;
                    write.Parameters.Add("@blocked", SqlDbType.VarChar, 6600).Value = string.Join(',', policy.BlockedExtensions);
                    write.Parameters.Add("@allow", SqlDbType.Bit).Value = policy.UnscannedDownloadAllowed;
                    AddTime(write, "@now", now);
                    write.Parameters.Add("@actor", SqlDbType.UniqueIdentifier).Value = actor.UserId;
                    write.Parameters.Add("@audit_id", SqlDbType.UniqueIdentifier).Value = SequentialGuid.Next();
                    write.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = PolicyAuditAction;
                    write.Parameters.Add("@target_type", SqlDbType.NVarChar, 64).Value = PolicyTargetType;
                    write.Parameters.Add("@target_id", SqlDbType.NVarChar, 128).Value = PolicyTargetId;
                    write.Parameters.Add("@ip", SqlDbType.NVarChar, MaxIpAddressLength).Value =
                        actor.IpAddress is { Length: > 0 and <= MaxIpAddressLength } ip ? ip : DBNull.Value;
                    write.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value = AuditData(from, policy, fromDefault: stored is null);
                    await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new AdminPolicyWrite(policy, AdminPolicyWriteOutcome.Changed);
            },
            cancellationToken);
    }

    /// <summary>One page of the files in <paramref name="state"/>, newest first, after <paramref name="after"/>.</summary>
    public Task<AdminFilePage> ListAsync(AdminFileListState state, AdminFilePosition? after, int limit, CancellationToken cancellationToken)
    {
        if (!ListSql.TryGetValue(state, out (string First, string After) sql))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return RunAsync(
            async ct =>
            {
                await using SqlConnection connection = await connections.OpenAsync(ct).ConfigureAwait(false);
                await using var command = new SqlCommand(after is null ? sql.First : sql.After, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
                command.Parameters.Add("@take", SqlDbType.Int).Value = limit + 1;
                if (after is { } position)
                {
                    AddTime(command, "@at", position.CreatedAt);
                    command.Parameters.Add("@id", SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(position.Id);
                }

                var rows = new List<AdminFileRow>(Math.Min(limit + 1, 128));
                await using (SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        // Common: id, media_type, size_bytes, created_at, scanned_at; then the list's own columns.
                        var row = new AdminFileRow(
                            ReadId(reader, 0),
                            reader.GetString(1),
                            reader.GetInt64(2),
                            (ScanStatus)(byte)state,
                            Utc(reader.GetDateTime(3)),
                            await reader.IsDBNullAsync(4, ct).ConfigureAwait(false) ? null : Utc(reader.GetDateTime(4)));
                        rows.Add(state == AdminFileListState.Harmful
                            ? row with
                            {
                                UploaderId = reader.GetGuid(5),
                                Sha256 = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<byte[]>(6, ct).ConfigureAwait(false),
                                ContentDeletedAt = await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : Utc(reader.GetDateTime(7)),
                            }
                            : row with
                            {
                                Detail = await reader.IsDBNullAsync(5, ct).ConfigureAwait(false) ? null : (ScanDetail)reader.GetByte(5),
                                ScannedBy = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : reader.GetString(6),
                            });
                    }
                }

                if (rows.Count <= limit)
                {
                    return new AdminFilePage(rows, Next: null);
                }

                rows.RemoveAt(rows.Count - 1);
                AdminFileRow last = rows[^1];
                return new AdminFilePage(rows, new AdminFilePosition(last.CreatedAt, last.Id));
            },
            cancellationToken);
    }

    /// <summary>
    /// The stored file limit and every node registered with the worker role (at most <see cref="MaxScannerNodes"/>, by node
    /// id) with its proof; <paramref name="aliveWindow"/> is the cluster's liveness window.
    /// </summary>
    public Task<AdminScannerState> ReadScannersAsync(TimeSpan aliveWindow, CancellationToken cancellationToken) =>
        RunAsync(
            async ct =>
            {
                await using SqlConnection connection = await connections.OpenAsync(ct).ConfigureAwait(false);
                await using var command = new SqlCommand(ScannersSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
                command.Parameters.Add("@max", SqlDbType.Int).Value = MaxScannerNodes;
                command.Parameters.Add("@alive_ms", SqlDbType.Int).Value = (int)Math.Clamp(aliveWindow.TotalMilliseconds, 1, int.MaxValue);
                command.Parameters.Add("@worker", SqlDbType.Int).Value = (int)Yanki.Core.Hosting.NodeRole.Worker;
                await using SqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                long limit = await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? Math.Clamp(reader.GetInt64(0), 1, FileContract.MaxFileBytesCeiling)
                    : AdminFilePolicy.Default.MaxFileBytes;
                await reader.NextResultAsync(ct).ConfigureAwait(false);
                var nodes = new List<AdminScannerNode>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    AdminScannerProof? proof = await reader.IsDBNullAsync(3, ct).ConfigureAwait(false)
                        ? null
                        : new AdminScannerProof(
                            reader.GetBoolean(6),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetInt64(5),
                            Utc(reader.GetDateTime(7)));
                    nodes.Add(new AdminScannerNode(reader.GetString(0), reader.GetBoolean(2), Utc(reader.GetDateTime(1)), proof));
                }

                return new AdminScannerState(limit, nodes);
            },
            cancellationToken);

    /// <summary>The audit row's data: the policy before and after (ids and values only; nothing personal).</summary>
    internal static string AuditData(AdminFilePolicy from, AdminFilePolicy to, bool fromDefault) =>
        JsonSerializer.Serialize(
            new
            {
                from = Values(from),
                fromDefault,
                to = Values(to),
                added = to.BlockedExtensions.Except(from.BlockedExtensions, StringComparer.Ordinal).ToArray(),
                removed = from.BlockedExtensions.Except(to.BlockedExtensions, StringComparer.Ordinal).ToArray(),
            },
            JsonSerializerOptions.Web);

    private static object Values(AdminFilePolicy policy) => new
    {
        maxFileBytes = policy.MaxFileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        blockedExtensions = policy.BlockedExtensions,
        unscannedDownloadAllowed = policy.UnscannedDownloadAllowed,
    };

    private static async Task<AdminFilePolicy?> ReadPolicyAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // The same reading as FilePolicyReader's (the CHECK holds the bound; the clamp keeps it for a row written around it).
        long max = Math.Clamp(reader.GetInt64(0), 1, FileContract.MaxFileBytesCeiling);
        return new AdminFilePolicy(
            max,
            AdminFilePolicy.Sorted(Yanki.Files.EffectiveFilePolicy.ParseExtensions(reader.GetString(1).Split(','))),
            reader.GetBoolean(2));
    }

    private static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken cancellationToken)
    {
        try
        {
            return await body(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested && IsTransient(ex))
        {
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
        catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested && ex is not ObjectDisposedException)
        {
            // Pool exhaustion ("Timeout expired … obtaining a connection from the pool") is raised this way.
            throw new DataUnavailableException(DataUnavailableException.DefaultMessage, ex);
        }
    }

    private static bool IsTransient(SqlException exception)
    {
        if (exception.Class >= 20)
        {
            return true;
        }

        foreach (SqlError error in exception.Errors)
        {
            if (TransientNumbers.Contains(error.Number))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Now, to the millisecond SQL keeps (datetime2(3)).</summary>
    private DateTime Now()
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private static void AddTime(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }

    private static Guid ReadId(SqlDataReader reader, int ordinal)
    {
        byte[] bytes = new byte[16];
        return reader.GetBytes(ordinal, 0, bytes, 0, 16) == 16
            ? MessageIdStorage.FromBytes(bytes)
            : throw new InvalidOperationException("A stored id is not 16 bytes long.");
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
