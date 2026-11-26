using System.Data;
using System.Transactions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Data;
using IsolationLevel = System.Transactions.IsolationLevel;

namespace Yanki.Identity.Admin;

/// <summary>
/// Session listing and revocation, and the manual directory sync trigger. The changes themselves are
/// made by other areas behind Core contracts (<see cref="ISessionRevoker"/>, m1-sessions;
/// <see cref="IDirectorySyncTrigger"/>, m1-directory); this class makes each change and its audit row
/// one transaction by calling the contract inside an ambient <see cref="TransactionScope"/> and
/// writing the audit row in the same scope.
/// </summary>
/// <remarks>
/// SqlClient enlists every connection opened inside the scope (<c>Enlist=true</c> is the default),
/// and a connection closed before the next one opens hands the same pooled connection on, so the
/// scope stays a local SQL transaction. An implementation that holds two connections open at once
/// inside the scope would need a distributed transaction, which .NET refuses unless explicitly
/// enabled: the call fails loudly and nothing is changed. An implementation must therefore not
/// suppress the ambient transaction, keep at most one connection open at a time, and not use the EF
/// retrying execution strategy inside it (docs/admin-api.md, transactions and audit).
/// </remarks>
internal sealed partial class SessionAdmin(
    SqlConnectionSource connections,
    TimeProvider timeProvider,
    IOptions<AdminOptions> options,
    ILogger<SessionAdmin> logger)
{
    private static readonly TimeSpan ScopeTimeout = TimeSpan.FromSeconds(30);

    public async Task<IReadOnlyList<SessionResponse>?> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM users WHERE id = @user) THEN 1 ELSE 0 END;
            SELECT TOP (@limit) id, user_id, device_id, auth_method, issued_at, expires_at, last_seen_at, ip_address, user_agent
            FROM sessions
            WHERE user_id = @user AND revoked_at IS NULL AND expires_at > @now
            ORDER BY issued_at DESC;
            """,
            connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@limit", SqlDbType.Int).Value = options.Value.SessionListLimit;
        AdminSql.AddTimestamp(command, "@now", AdminSql.Now(timeProvider));

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.GetInt32(0) == 0)
        {
            return null;
        }

        await reader.NextResultAsync(cancellationToken);
        var sessions = new List<SessionResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            sessions.Add(ReadSession(reader));
        }

        return sessions;
    }

    // Synchronous on purpose: the row is already buffered by ReadAsync.
    private static SessionResponse ReadSession(SqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetGuid(2),
        (SessionAuthMethod)reader.GetByte(3),
        AdminSql.Utc(reader.GetDateTime(4)),
        AdminSql.Utc(reader.GetDateTime(5)),
        AdminSql.Utc(reader.GetDateTime(6)),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8));

    /// <summary>Revokes one session. Null when it does not exist; false when it was no longer active.</summary>
    public async Task<bool?> RevokeSessionAsync(AdminActor actor, ISessionRevoker revoker, Guid sessionId, CancellationToken cancellationToken)
    {
        using TransactionScope scope = NewScope();

        Guid? userId = await ScalarGuidAsync("SELECT user_id FROM sessions WHERE id = @id;", sessionId, cancellationToken);
        if (userId is null)
        {
            return null;
        }

        bool revoked = await revoker.RevokeSessionAsync(sessionId, SessionRevocationReason.Administrator, cancellationToken);
        if (revoked)
        {
            await AuditAsync(actor, AdminAudit.SessionRevoke, AdminAudit.TargetSession, sessionId, new { userId }, cancellationToken);
        }

        scope.Complete();
        if (revoked)
        {
            LogSessionRevoked(logger, sessionId, userId.Value, actor.UserId);
        }

        return revoked;
    }

    /// <summary>Revokes every active session of a user. Null when the user does not exist.</summary>
    public async Task<int?> RevokeUserSessionsAsync(AdminActor actor, ISessionRevoker revoker, Guid userId, CancellationToken cancellationToken)
    {
        using TransactionScope scope = NewScope();

        if (await ScalarGuidAsync("SELECT id FROM users WHERE id = @id;", userId, cancellationToken) is null)
        {
            return null;
        }

        int revoked = await revoker.RevokeUserSessionsAsync(userId, SessionRevocationReason.Administrator, cancellationToken);
        if (revoked > 0)
        {
            await AuditAsync(actor, AdminAudit.UserSessionsRevoke, AdminAudit.TargetUser, userId, new { revoked }, cancellationToken);
        }

        scope.Complete();
        if (revoked > 0)
        {
            LogUserSessionsRevoked(logger, revoked, userId, actor.UserId);
        }

        return revoked;
    }

    /// <summary>Queues a sync of one source. Null when the trigger knows no such source.</summary>
    public async Task<Guid?> RequestSyncAsync(AdminActor actor, IDirectorySyncTrigger trigger, Guid identitySourceId, CancellationToken cancellationToken)
    {
        using TransactionScope scope = NewScope();

        Guid jobId;
        try
        {
            jobId = await trigger.RequestSyncAsync(identitySourceId, cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }

        await AuditAsync(actor, AdminAudit.IdentitySourceSync, AdminAudit.TargetIdentitySource, identitySourceId, new { jobId }, cancellationToken);
        scope.Complete();
        LogSyncRequested(logger, identitySourceId, jobId, actor.UserId);
        return jobId;
    }

    private static TransactionScope NewScope() => new(
        TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = ScopeTimeout },
        TransactionScopeAsyncFlowOption.Enabled);

    private async Task<Guid?> ScalarGuidAsync(string sql, Guid id, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        return await command.ExecuteScalarAsync(cancellationToken) is Guid value ? value : null;
    }

    private async Task AuditAsync(AdminActor actor, string action, string targetType, Guid targetId, object data, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await AdminAudit.WriteAsync(
            connection,
            transaction: null,
            connections.CommandTimeoutSeconds,
            AdminSql.Now(timeProvider),
            actor,
            action,
            targetType,
            targetId,
            data,
            cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} of user {UserId} revoked by administrator {ActorId}.")]
    private static partial void LogSessionRevoked(ILogger logger, Guid sessionId, Guid userId, Guid? actorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} session(s) of user {UserId} revoked by administrator {ActorId}.")]
    private static partial void LogUserSessionsRevoked(ILogger logger, int count, Guid userId, Guid? actorId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Directory sync of identity source {SourceId} requested as job {JobId} by administrator {ActorId}.")]
    private static partial void LogSyncRequested(ILogger logger, Guid sourceId, Guid jobId, Guid? actorId);
}
