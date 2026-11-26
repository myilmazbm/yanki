using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Data;

namespace Yanki.Identity.Admin;

/// <summary>
/// Session listing and revocation, and the manual directory sync trigger. The changes themselves are
/// made by other areas behind Core contracts (<see cref="ISessionRevoker"/>, m1-sessions;
/// <see cref="IDirectorySyncTrigger"/>, m1-directory), each in its own statement or transaction; this
/// class writes the audit row right after the contract returns (audit after the change).
/// </summary>
/// <remarks>
/// The contract call is deliberately not wrapped in an ambient <see cref="System.Transactions.TransactionScope"/>:
/// a second pooled connection opened asynchronously inside such a scope can promote it to a distributed
/// transaction, which .NET refuses, and holding the revoker's UPDATE uncommitted while the audit row is
/// written would delay what other nodes' end poll sees (K4). Once the change is made, the audit row is
/// written without the request's cancellation token so a disconnecting client does not skip it; if the
/// write fails anyway, the change stays, the failure is logged with the ids and the request fails.
/// </remarks>
internal sealed partial class SessionAdmin(
    SqlConnectionSource connections,
    TimeProvider timeProvider,
    IOptions<AdminOptions> options,
    ILogger<SessionAdmin> logger)
{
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
        IdentitySql.AddTimestamp(command, "@now", IdentitySql.Now(timeProvider));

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
        Guid? userId = await ScalarGuidAsync("SELECT user_id FROM sessions WHERE id = @id;", sessionId, cancellationToken);
        if (userId is null)
        {
            return null;
        }

        bool revoked = await revoker.RevokeSessionAsync(sessionId, SessionRevocationReason.Administrator, cancellationToken);
        if (revoked)
        {
            LogSessionRevoked(logger, sessionId, userId.Value, actor.UserId);
            await AuditAsync(actor, AdminAudit.SessionRevoke, AdminAudit.TargetSession, sessionId, new { userId });
        }

        return revoked;
    }

    /// <summary>Revokes every active session of a user. Null when the user does not exist.</summary>
    public async Task<int?> RevokeUserSessionsAsync(AdminActor actor, ISessionRevoker revoker, Guid userId, CancellationToken cancellationToken)
    {
        if (await ScalarGuidAsync("SELECT id FROM users WHERE id = @id;", userId, cancellationToken) is null)
        {
            return null;
        }

        int revoked = await revoker.RevokeUserSessionsAsync(userId, SessionRevocationReason.Administrator, cancellationToken);
        if (revoked > 0)
        {
            LogUserSessionsRevoked(logger, revoked, userId, actor.UserId);
            await AuditAsync(actor, AdminAudit.UserSessionsRevoke, AdminAudit.TargetUser, userId, new { revoked });
        }

        return revoked;
    }

    /// <summary>Queues a sync of one source. Null when the trigger knows no such source.</summary>
    public async Task<Guid?> RequestSyncAsync(AdminActor actor, IDirectorySyncTrigger trigger, Guid identitySourceId, CancellationToken cancellationToken)
    {
        Guid jobId;
        try
        {
            jobId = await trigger.RequestSyncAsync(identitySourceId, cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }

        LogSyncRequested(logger, identitySourceId, jobId, actor.UserId);
        await AuditAsync(actor, AdminAudit.IdentitySourceSync, AdminAudit.TargetIdentitySource, identitySourceId, new { jobId });
        return jobId;
    }

    private async Task<Guid?> ScalarGuidAsync(string sql, Guid id, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        return await command.ExecuteScalarAsync(cancellationToken) is Guid value ? value : null;
    }

    // The change is already made and logged with its ids (the Information line above each call): the
    // row is written even when the request is cancelled. Whatever the write fails with, the failure is
    // logged at Error with the action and the ids before it propagates
    // (the request answers 500), so a change without its audit row is never silent (docs/admin-api.md,
    // "Plandan sapma").
    private async Task AuditAsync(AdminActor actor, string action, string targetType, Guid targetId, object data)
    {
        try
        {
            await using SqlConnection connection = await connections.OpenAsync(CancellationToken.None);
            await AdminAudit.WriteAsync(
                connection,
                transaction: null,
                connections.CommandTimeoutSeconds,
                IdentitySql.Now(timeProvider),
                actor,
                action,
                targetType,
                targetId,
                data,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogAuditFailed(logger, ex, action, targetType, targetId, actor.UserId);
            throw;
        }
    }

    [LoggerMessage(EventId = 2503, Level = LogLevel.Error, Message = "Audit row {Action} for {TargetType} {TargetId} by administrator {ActorId} could not be written after the change was made.")]
    private static partial void LogAuditFailed(ILogger logger, Exception exception, string action, string targetType, Guid targetId, Guid? actorId);

    [LoggerMessage(EventId = 2504, Level = LogLevel.Information, Message = "Session {SessionId} of user {UserId} revoked by administrator {ActorId}.")]
    private static partial void LogSessionRevoked(ILogger logger, Guid sessionId, Guid userId, Guid? actorId);

    [LoggerMessage(EventId = 2505, Level = LogLevel.Information, Message = "{Count} session(s) of user {UserId} revoked by administrator {ActorId}.")]
    private static partial void LogUserSessionsRevoked(ILogger logger, int count, Guid userId, Guid? actorId);

    [LoggerMessage(EventId = 2506, Level = LogLevel.Information, Message = "Directory sync of identity source {SourceId} requested as job {JobId} by administrator {ActorId}.")]
    private static partial void LogSyncRequested(ILogger logger, Guid sourceId, Guid jobId, Guid? actorId);
}
