using System.Data;
using System.Text;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Identity.Sessions;

/// <summary>A session found by its token, with what the principal needs from the user row.</summary>
internal sealed record ActiveSessionRow(
    Guid SessionId,
    Guid UserId,
    Guid? DeviceId,
    DateTime IssuedAt,
    DateTime ExpiresAt,
    DateTime LastSeenAt,
    string HomeDomain,
    string DisplayName,
    bool IsOrgAdmin)
{
    /// <summary>Ids and state only; never the display name or domain.</summary>
    public override string ToString() =>
        $"ActiveSessionRow {{ SessionId = {SessionId}, UserId = {UserId}, IsOrgAdmin = {IsOrgAdmin} }}";
}

/// <summary>A revocation the end poll found: the session and its <c>revoked_at</c> (database clock).</summary>
internal readonly record struct RevokedSession(Guid SessionId, DateTime RevokedAt);

/// <summary>What one end poll read.</summary>
/// <param name="Revoked">Sessions with <c>revoked_at</c> in the poll's revocation window.</param>
/// <param name="Expired">Sessions whose <c>expires_at</c> fell in the poll's expiry window.</param>
/// <param name="DatabaseNow">The database clock at the poll's snapshot; the next revocation window starts from it.</param>
/// <param name="RevocationFrom">The lower bound the revocation window used (database clock).</param>
internal sealed record EndPollResult(
    IReadOnlyList<RevokedSession> Revoked,
    IReadOnlyList<Guid> Expired,
    DateTime DatabaseNow,
    DateTime RevocationFrom);

/// <summary>
/// Every SQL statement of the sessions area. Plain ADO.NET over <see cref="SqlConnectionSource"/>: each
/// call is one statement, parameterised, on an index (<c>docs/identity-sessions.md</c>).
/// </summary>
/// <remarks>
/// Clocks: <c>issued_at</c>, <c>expires_at</c> and <c>last_seen_at</c> come from the node's
/// <see cref="TimeProvider"/> (expiry is judged on the same clock), <c>revoked_at</c> from the database
/// (<c>SYSUTCDATETIME()</c>), so every node reads revocations against one clock whatever the skew
/// between nodes.
/// </remarks>
internal sealed class SqlSessionStore(SqlConnectionSource connections)
{
    /// <summary>Most rows one sweep statement deletes.</summary>
    internal const int SweepBatchSize = 1_000;

    /// <summary>Inserts a session for an active user. Returns false when the user is missing or not active.</summary>
    public async Task<bool> InsertAsync(
        Guid sessionId,
        string tokenHash,
        Guid userId,
        Guid? deviceId,
        SessionAuthMethod authMethod,
        string? ipAddress,
        string? userAgent,
        DateTime issuedAt,
        DateTime expiresAt,
        CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            """
            INSERT INTO sessions (id, user_id, device_id, token_hash, issued_at, expires_at, last_seen_at, ip_address, user_agent, auth_method)
            SELECT @id, u.id, @device, @hash, @now, @expires, @now, @ip, @ua, @method
            FROM users AS u
            WHERE u.id = @user AND u.state = @active;
            """,
            connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = sessionId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@device", SqlDbType.UniqueIdentifier).Value = (object?)deviceId ?? DBNull.Value;
        command.Parameters.Add("@hash", SqlDbType.NVarChar, 88).Value = tokenHash;
        command.Parameters.Add("@ip", SqlDbType.NVarChar, 45).Value = (object?)ipAddress ?? DBNull.Value;
        command.Parameters.Add("@ua", SqlDbType.NVarChar, 512).Value = (object?)userAgent ?? DBNull.Value;
        command.Parameters.Add("@method", SqlDbType.TinyInt).Value = (byte)authMethod;
        command.Parameters.Add("@active", SqlDbType.TinyInt).Value = (byte)UserState.Active;
        IdentitySql.AddTimestamp(command, "@now", issuedAt);
        IdentitySql.AddTimestamp(command, "@expires", expiresAt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// M3 (docs/m3-plan.md P18 b): whether the session behind <paramref name="tokenHash"/> exists and was ended on
    /// purpose (its row has <c>revoked_at</c>: a sign-out or a revocation). One seek on <c>IX_sessions_token_hash</c>.
    /// Asked only on a rejected <c>GET /api/v1/auth/session</c>, for the token its holder presented, so the answer
    /// tells nobody anything about another session. An expired, unknown or already swept session is false.
    /// </summary>
    public async Task<bool> IsRevokedAsync(string tokenHash, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            "SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM sessions WHERE token_hash = @hash AND revoked_at IS NOT NULL) THEN 1 ELSE 0 END AS bit);",
            connection);
        command.Parameters.Add("@hash", SqlDbType.NVarChar, 88).Value = tokenHash;
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// The sessions behind several token hashes that can be used now, in one statement on one connection of the
    /// session-check pool (<see cref="SessionLookupBatcher"/>): one seek on <c>IX_sessions_token_hash</c> per hash.
    /// Unknown, revoked, expired (sliding or absolute) and disabled-user sessions are all filtered by the same
    /// statement, so they take the same path and return the same nothing: a hash without a usable session is absent.
    /// </summary>
    /// <param name="tokenHashes">Distinct stored token hashes (standard base64, so they need no JSON escaping).</param>
    /// <param name="now">Expiry is judged against this.</param>
    /// <param name="issuedAfter">Absolute lifetime bound.</param>
    /// <param name="connectionOpened">Called once the connection is open (instruments).</param>
    /// <param name="cancellationToken">Cancellation (the batch's time limit).</param>
    public async Task<IReadOnlyDictionary<string, ActiveSessionRow>> FindActiveBatchAsync(
        IReadOnlyCollection<string> tokenHashes,
        DateTime now,
        DateTime issuedAfter,
        Action? connectionOpened,
        CancellationToken cancellationToken)
    {
        var json = new StringBuilder(2 + (tokenHashes.Count * 91));
        json.Append('[');
        foreach (string hash in tokenHashes)
        {
            if (json.Length > 1)
            {
                json.Append(',');
            }

            json.Append('"').Append(hash).Append('"');
        }

        json.Append(']');

        await using SqlConnection connection = await connections.OpenSessionCheckAsync(cancellationToken);
        connectionOpened?.Invoke();
        await using SqlCommand command = Command(FindActiveBatchSql, connection);
        command.Parameters.Add("@hashes", SqlDbType.NVarChar, -1).Value = json.ToString();
        command.Parameters.Add("@active", SqlDbType.TinyInt).Value = (byte)UserState.Active;
        IdentitySql.AddTimestamp(command, "@now", now);
        IdentitySql.AddTimestamp(command, "@issuedAfter", issuedAfter);

        var found = new Dictionary<string, ActiveSessionRow>(tokenHashes.Count, StringComparer.Ordinal);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            Guid? deviceId = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetGuid(3);
            found[reader.GetString(0)] = new ActiveSessionRow(
                reader.GetGuid(1),
                reader.GetGuid(2),
                deviceId,
                Utc(reader.GetDateTime(4)),
                Utc(reader.GetDateTime(5)),
                Utc(reader.GetDateTime(6)),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetBoolean(9));
        }

        return found;
    }

    /// <summary>The batch lookup's statement; nested loops over the hashes, a seek each. Exposed for the plan test.</summary>
    internal const string FindActiveBatchSql =
        """
        SELECT j.h, s.id, s.user_id, s.device_id, s.issued_at, s.expires_at, s.last_seen_at,
               u.home_domain, u.display_name,
               CAST(CASE WHEN u.is_org_admin = 1 OR u.is_org_admin_granted = 1 THEN 1 ELSE 0 END AS bit)
        FROM OPENJSON(@hashes) WITH (h nvarchar(88) '$') AS j
        JOIN sessions AS s ON s.token_hash = j.h
        JOIN users AS u ON u.id = s.user_id
        WHERE s.revoked_at IS NULL
          AND s.expires_at > @now
          AND s.issued_at > @issuedAfter
          AND u.state = @active
        OPTION (LOOP JOIN);
        """;

    /// <summary>
    /// Records use of several sessions in one statement: <c>last_seen_at = now</c> and the sliding
    /// expiry moved to <c>now + sliding</c>, capped at <c>issued_at + absolute</c>. Never touches a
    /// session that is revoked or already expired, so an ended session cannot come back.
    /// </summary>
    /// <returns>The number of sessions updated.</returns>
    public async Task<int> TouchAsync(
        IReadOnlyCollection<Guid> sessionIds,
        DateTime now,
        TimeSpan sliding,
        TimeSpan absolute,
        CancellationToken cancellationToken)
    {
        if (sessionIds.Count == 0)
        {
            return 0;
        }

        var ids = new StringBuilder(2 + (sessionIds.Count * 39));
        ids.Append('[');
        foreach (Guid id in sessionIds)
        {
            if (ids.Length > 1)
            {
                ids.Append(',');
            }

            ids.Append('"').Append(id.ToString("D")).Append('"');
        }

        ids.Append(']');

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            """
            UPDATE s
            SET last_seen_at = @now,
                expires_at = CASE WHEN DATEADD(second, @absolute, s.issued_at) < @slide
                                  THEN DATEADD(second, @absolute, s.issued_at)
                                  ELSE @slide END
            FROM sessions AS s
            JOIN OPENJSON(@ids) WITH (id uniqueidentifier '$') AS j ON j.id = s.id
            WHERE s.revoked_at IS NULL AND s.expires_at > @now;
            """,
            connection);
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = ids.ToString();
        command.Parameters.Add("@absolute", SqlDbType.Int).Value = checked((int)absolute.TotalSeconds);
        IdentitySql.AddTimestamp(command, "@now", now);
        IdentitySql.AddTimestamp(command, "@slide", now + sliding);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Revokes one active session; returns its <c>revoked_at</c>, or null when it was not active.</summary>
    /// <remarks>See <see cref="RevokeCoreAsync"/> for why the revocation commits on its own.</remarks>
    public async Task<DateTime?> RevokeAsync(Guid sessionId, DateTime now, CancellationToken cancellationToken)
    {
        IReadOnlyList<RevokedSession> revoked = await RevokeCoreAsync(RevokeSessionSql, "@id", sessionId, now, cancellationToken);
        return revoked.Count == 0 ? null : revoked[0].RevokedAt;
    }

    /// <summary>Revokes every active session of a user; returns what it revoked.</summary>
    /// <remarks>See <see cref="RevokeCoreAsync"/> for why the revocation commits on its own.</remarks>
    public Task<IReadOnlyList<RevokedSession>> RevokeUserAsync(Guid userId, DateTime now, CancellationToken cancellationToken) =>
        RevokeCoreAsync(RevokeUserSql, "@user", userId, now, cancellationToken);

    /// <summary>
    /// Runs a revocation so that its <c>revoked_at</c> is never older than its commit by more than a
    /// moment, because the other nodes' end polls read under RCSI and look back only
    /// <see cref="SessionOptions.EndPollOverlap"/> before their previous snapshot: a revocation that
    /// committed later than that after its timestamp would be missed by every other node.
    /// </summary>
    /// <remarks>
    /// <para>The rows (and, through <c>HOLDLOCK</c>, the key range of the predicate) are locked first
    /// with exclusive locks (<c>XLOCK, ROWLOCK, HOLDLOCK</c>). An exclusive lock is incompatible with
    /// shared locks as well as with update and exclusive ones, so every wait, on another writer or on a
    /// lock-based reader (SERIALIZABLE, REPEATABLE READ, <c>READCOMMITTEDLOCK</c>), happens before the
    /// timestamp is taken; the <c>UPDATE</c> that takes <c>SYSUTCDATETIME()</c> then waits on nothing
    /// and the transaction commits right after it.</para>
    /// <para>A caller must not hold locks on <c>sessions</c> rows in its own transaction when it calls
    /// the revoker: the revocation runs on a connection of its own, so it would wait on the caller's
    /// lock until the command timeout (a deadlock across two connections SQL Server cannot detect) and
    /// then fail.</para>
    /// <para>The connection is opened outside any ambient <see cref="TransactionScope"/>: the
    /// revocation commits on its own, even when the caller (an admin action with its audit row, a
    /// directory sync) runs in a transaction. A caller's rollback does not undo it, and its commit
    /// cannot be held back past the other nodes' poll window.</para>
    /// </remarks>
    private async Task<IReadOnlyList<RevokedSession>> RevokeCoreAsync(
        string sql,
        string keyName,
        Guid key,
        DateTime now,
        CancellationToken cancellationToken)
    {
        SqlConnection opened;
        using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        {
            opened = await connections.OpenAsync(cancellationToken);
        }

        await using SqlConnection connection = opened;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        var revoked = new List<RevokedSession>();
        await using (SqlCommand command = Command(sql, connection))
        {
            command.Transaction = transaction;
            command.Parameters.Add(keyName, SqlDbType.UniqueIdentifier).Value = key;
            IdentitySql.AddTimestamp(command, "@now", now);
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                revoked.Add(new RevokedSession(reader.GetGuid(0), Utc(reader.GetDateTime(1))));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return revoked;
    }

    /// <summary>
    /// Locks the session row, deletes its web push subscriptions, then stamps it (<see cref="RevokeCoreAsync"/>). M5
    /// (T15 b, P25; docs/protocol.md "Cihazlar ve web push", "Ömür"): the subscriptions go in the revocation's own
    /// transaction, so no subscription outlives its session's revocation, whichever step fails. The delete comes before
    /// the stamp, so a wait on a subscription row happens before <c>SYSUTCDATETIME()</c> is taken; lock order is the
    /// session, then its subscriptions (a subscription's put takes the same order). One seek on
    /// <c>IX_web_push_subscriptions_session_id</c>.
    /// </summary>
    private const string RevokeSessionSql =
        """
        SET XACT_ABORT ON;
        DECLARE @locked int;
        SELECT @locked = COUNT(*) FROM sessions WITH (XLOCK, ROWLOCK, HOLDLOCK)
        WHERE id = @id AND revoked_at IS NULL AND expires_at > @now;
        IF @locked > 0
            DELETE FROM web_push_subscriptions WHERE session_id = @id;
        UPDATE sessions
        SET revoked_at = SYSUTCDATETIME()
        OUTPUT inserted.id, inserted.revoked_at
        WHERE id = @id AND revoked_at IS NULL AND expires_at > @now;
        """;

    /// <summary>
    /// Locks the user's session rows, deletes every web push subscription of the user, then stamps them
    /// (<see cref="RevokeCoreAsync"/>; the subscriptions as in <see cref="RevokeSessionSql"/>). One seek on
    /// <c>IX_web_push_subscriptions_user_id</c>.
    /// </summary>
    private const string RevokeUserSql =
        """
        SET XACT_ABORT ON;
        DECLARE @locked int;
        SELECT @locked = COUNT(*) FROM sessions WITH (XLOCK, ROWLOCK, HOLDLOCK)
        WHERE user_id = @user AND revoked_at IS NULL AND expires_at > @now;
        IF @locked > 0
            DELETE FROM web_push_subscriptions WHERE user_id = @user;
        UPDATE sessions
        SET revoked_at = SYSUTCDATETIME()
        OUTPUT inserted.id, inserted.revoked_at
        WHERE user_id = @user AND revoked_at IS NULL AND expires_at > @now;
        """;

    /// <summary>
    /// The end poll (decision K4): one statement, two range seeks. Revocations come from the filtered
    /// index <c>IX_sessions_revoked_at</c> (<c>revoked_at</c> after the previous poll's database time
    /// minus the overlap), expiries from <c>IX_sessions_expires_at</c> (<c>expires_at</c> in
    /// <c>(expiredAfter, now]</c> on the node clock). Both indexes cover the query, and the cost follows
    /// the sessions that ended in the window, not the size of the table.
    /// </summary>
    /// <param name="revokedAfter">Lower bound on the database clock; null on the first poll (then the database's now minus <paramref name="overlap"/>).</param>
    /// <param name="overlap">Only used on the first poll.</param>
    /// <param name="expiredAfter">Exclusive lower bound of the expiry window (node clock).</param>
    /// <param name="now">Inclusive upper bound of the expiry window (node clock).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<EndPollResult> PollEndedAsync(
        DateTime? revokedAfter,
        TimeSpan overlap,
        DateTime expiredAfter,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // The session-check pool: the cache is trusted only while this keeps up, so it must not queue behind a burst
        // on the main pool (SqlConnectionSource.OpenSessionCheckAsync).
        await using SqlConnection connection = await connections.OpenSessionCheckAsync(cancellationToken);
        await using SqlCommand command = Command(EndPollSql, connection);
        SqlParameter from = command.Parameters.Add("@revokedAfter", SqlDbType.DateTime2);
        from.Scale = 3;
        from.Value = revokedAfter is { } value ? value : DBNull.Value;
        command.Parameters.Add("@overlapMs", SqlDbType.Int).Value = checked((int)overlap.TotalMilliseconds);
        IdentitySql.AddTimestamp(command, "@expiredAfter", expiredAfter);
        IdentitySql.AddTimestamp(command, "@now", now);

        var revoked = new List<RevokedSession>();
        var expired = new List<Guid>();
        DateTime databaseNow = default;
        DateTime revocationFrom = default;

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            switch (reader.GetByte(0))
            {
                case 0:
                    revoked.Add(new RevokedSession(reader.GetGuid(1), Utc(reader.GetDateTime(2))));
                    break;
                case 1:
                    expired.Add(reader.GetGuid(1));
                    break;
                default:
                    databaseNow = Utc(reader.GetDateTime(2));
                    revocationFrom = Utc(reader.GetDateTime(3));
                    break;
            }
        }

        return new EndPollResult(revoked, expired, databaseNow, revocationFrom);
    }

    /// <summary>
    /// The end poll's statement. <c>SYSUTCDATETIME()</c> is a runtime constant, evaluated once for the
    /// statement, so the watermark row and the revocation window agree. Exposed for the plan test.
    /// </summary>
    internal const string EndPollSql =
        """
        DECLARE @dbNow datetime2(7) = SYSUTCDATETIME();
        DECLARE @from datetime2(7) = ISNULL(@revokedAfter, DATEADD(millisecond, -@overlapMs, @dbNow));
        SELECT CAST(0 AS tinyint) AS kind, id, revoked_at AS at, CAST(NULL AS datetime2(7)) AS window_from
        FROM sessions
        WHERE revoked_at > @from
        UNION ALL
        SELECT CAST(1 AS tinyint), id, expires_at, NULL
        FROM sessions
        WHERE expires_at > @expiredAfter AND expires_at <= @now
        UNION ALL
        SELECT CAST(2 AS tinyint), NULL, @dbNow, @from;
        """;

    /// <summary>
    /// Deletes, in batches, sessions that expired or were revoked before <paramref name="cutoff"/>.
    /// Revoked rows are found on the filtered revocation index, expired ones on the expiry index.
    /// </summary>
    /// <returns>The number of rows deleted.</returns>
    public async Task<int> SweepAsync(DateTime cutoff, CancellationToken cancellationToken)
    {
        int total = 0;
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        foreach (string sql in SweepStatements)
        {
            while (true)
            {
                await using SqlCommand command = Command(sql, connection);
                command.Parameters.Add("@batch", SqlDbType.Int).Value = SweepBatchSize;
                IdentitySql.AddTimestamp(command, "@cutoff", cutoff);
                int deleted = await command.ExecuteNonQueryAsync(cancellationToken);
                total += deleted;
                if (deleted < SweepBatchSize)
                {
                    break;
                }
            }
        }

        return total;
    }

    private static readonly string[] SweepStatements = [SweepExpiredSql, SweepRevokedSql];

    private const string SweepExpiredSql = "DELETE TOP (@batch) FROM sessions WHERE expires_at < @cutoff;";

    private const string SweepRevokedSql = "DELETE TOP (@batch) FROM sessions WHERE revoked_at < @cutoff;";

    private SqlCommand Command(string sql, SqlConnection connection) =>
        new(sql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
