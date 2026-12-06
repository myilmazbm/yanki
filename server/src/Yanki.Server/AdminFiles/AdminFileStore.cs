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

    /// <summary>The list in the stored order (ordinal), so the audit row's two sides compare line by line.</summary>
    public static IReadOnlyList<string> Sorted(IEnumerable<string> extensions) =>
        extensions.Order(StringComparer.Ordinal).ToArray();
}

/// <summary>Who changed the policy: the session's user and the request's client address (the audit row only, never logged).</summary>
public readonly record struct AdminFileActor(Guid UserId, string? IpAddress);

/// <summary>The outcome of <see cref="AdminFileStore.WritePolicyAsync"/>.</summary>
/// <param name="Stored">The policy now stored.</param>
/// <param name="Changed">False when the stored policy already had these values (no write, no audit row).</param>
public sealed record AdminPolicyWrite(AdminFilePolicy Stored, bool Changed);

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

/// <summary>One file of a list. Never its name (K11 a): the row's name column is not read.</summary>
public sealed record AdminFileRow(
    Guid Id,
    Guid ConversationId,
    Guid UploaderId,
    string MediaType,
    long SizeBytes,
    ScanStatus State,
    DateTime CreatedAt,
    byte[]? Sha256,
    Guid? MessageId,
    DateTime? ScannedAt,
    DateTime? ContentDeletedAt);

/// <summary>A page of a list; <see cref="Next"/> is set when another page exists.</summary>
public sealed record AdminFilePage(IReadOnlyList<AdminFileRow> Rows, AdminFilePosition? Next);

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
    // per page, every column from the index (its key ends with the clustered key, id, so the order needs no sort). The
    // state is a literal on purpose: SQL Server does not match a parameterized predicate to a filtered index. Files only
    // (kind = 0, from the index): a thumbnail is never bound and has no row of its own on the wire.
    private const string ListColumns =
        "SELECT TOP (@take) id, conversation_id, uploader_id, media_type, size_bytes, created_at, sha256, message_id, scanned_at, content_deleted_at FROM attachments";

    private static readonly FrozenDictionary<AdminFileListState, (string First, string After)> ListSql =
        new[] { AdminFileListState.Harmful, AdminFileListState.Failed, AdminFileListState.NotScanned }
            .ToFrozenDictionary(
                static state => state,
                static state =>
                {
                    string where = $" WHERE scan_status = {(byte)state} AND kind = 0";
                    const string Order = " ORDER BY created_at DESC, id DESC;";
                    return (
                        ListColumns + where + Order,
                        ListColumns + where + " AND (created_at < @at OR (created_at = @at AND id < @id))" + Order);
                });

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
    /// what. Nothing changes and no row is written when the stored policy already has these values.
    /// </summary>
    public Task<AdminPolicyWrite> WritePolicyAsync(AdminFilePolicy policy, AdminFileActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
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
                if (stored is not null && stored.SameAs(policy))
                {
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return new AdminPolicyWrite(stored, Changed: false);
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
                return new AdminPolicyWrite(policy, Changed: true);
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
                        byte[]? sha = await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<byte[]>(6, ct).ConfigureAwait(false);
                        Guid? message = await reader.IsDBNullAsync(7, ct).ConfigureAwait(false) ? null : ReadId(reader, 7);
                        DateTime? scanned = await reader.IsDBNullAsync(8, ct).ConfigureAwait(false) ? null : Utc(reader.GetDateTime(8));
                        DateTime? contentDeleted = await reader.IsDBNullAsync(9, ct).ConfigureAwait(false) ? null : Utc(reader.GetDateTime(9));
                        rows.Add(new AdminFileRow(
                            ReadId(reader, 0),
                            reader.GetGuid(1),
                            reader.GetGuid(2),
                            reader.GetString(3),
                            reader.GetInt64(4),
                            (ScanStatus)(byte)state,
                            Utc(reader.GetDateTime(5)),
                            sha,
                            message,
                            scanned,
                            contentDeleted));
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
