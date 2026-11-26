using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Data;

namespace Yanki.Identity.Admin;

/// <summary>What <see cref="OrgAdminGrants"/> did.</summary>
public enum OrgAdminGrantOutcome
{
    /// <summary>The grant was added (or removed) and audited.</summary>
    Changed = 0,

    /// <summary>The user already had (or did not have) the grant; nothing was written.</summary>
    Unchanged = 1,

    /// <summary>No user has that login name.</summary>
    UserNotFound = 2,

    /// <summary>The login name exists in more than one home domain; nothing was written.</summary>
    Ambiguous = 3,
}

/// <summary>Result of <see cref="OrgAdminGrants.GrantAsync"/> and <see cref="OrgAdminGrants.RemoveGrantAsync"/>.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="UserId">The user, when exactly one matched.</param>
/// <param name="IsActive">Whether that user is active; a grant on an inactive user gives no access.</param>
/// <param name="HoldsGroupAdmin">Whether that user also holds org_admin from the directory group.</param>
public sealed record OrgAdminGrantResult(OrgAdminGrantOutcome Outcome, Guid? UserId, bool IsActive, bool HoldsGroupAdmin);

/// <summary>
/// The emergency org_admin grant of decision K9 (<c>yanki admin grant</c>): sets or clears
/// <c>users.is_org_admin_granted</c>, which directory sync never touches, with an audit row in the
/// same transaction. The directory-derived <c>is_org_admin</c> is left alone. The caller (the CLI)
/// enforces that only a local administrator runs it.
/// </summary>
public sealed partial class OrgAdminGrants(SqlConnectionSource connections, TimeProvider timeProvider, ILogger<OrgAdminGrants> logger)
{
    /// <summary>Grants org_admin to the user whose login name (lower-cased UPN, decision K8) is <paramref name="userPrincipalName"/>.</summary>
    /// <param name="userPrincipalName">The user's UPN, in any case.</param>
    /// <param name="operatorSid">Windows SID of the account running the CLI, recorded in the audit row; never a name.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public Task<OrgAdminGrantResult> GrantAsync(string userPrincipalName, string? operatorSid, CancellationToken cancellationToken) =>
        SetAsync(userPrincipalName, granted: true, operatorSid, cancellationToken);

    /// <summary>Removes a grant made by <see cref="GrantAsync"/>. Group-derived org_admin is managed in the directory.</summary>
    /// <param name="userPrincipalName">The user's UPN, in any case.</param>
    /// <param name="operatorSid">Windows SID of the account running the CLI, recorded in the audit row.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public Task<OrgAdminGrantResult> RemoveGrantAsync(string userPrincipalName, string? operatorSid, CancellationToken cancellationToken) =>
        SetAsync(userPrincipalName, granted: false, operatorSid, cancellationToken);

    private async Task<OrgAdminGrantResult> SetAsync(string userPrincipalName, bool granted, string? operatorSid, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userPrincipalName);
        string userName = userPrincipalName.Trim().ToLowerInvariant();

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var matches = new List<(Guid Id, bool Granted, bool Active, bool GroupAdmin)>(2);
        await using (var select = new SqlCommand(
            """
            SELECT TOP (2) id, is_org_admin_granted, CASE WHEN state = 0 THEN 1 ELSE 0 END, is_org_admin
            FROM users WITH (UPDLOCK, HOLDLOCK)
            WHERE user_name = @name;
            """,
            connection,
            transaction)
        { CommandTimeout = connections.CommandTimeoutSeconds })
        {
            select.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = userName;
            await using SqlDataReader reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                matches.Add((reader.GetGuid(0), reader.GetBoolean(1), reader.GetInt32(2) == 1, reader.GetBoolean(3)));
            }
        }

        if (matches.Count != 1)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return new OrgAdminGrantResult(
                matches.Count == 0 ? OrgAdminGrantOutcome.UserNotFound : OrgAdminGrantOutcome.Ambiguous, null, false, false);
        }

        (Guid id, bool current, bool active, bool groupAdmin) = matches[0];
        if (current == granted)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return new OrgAdminGrantResult(OrgAdminGrantOutcome.Unchanged, id, active, groupAdmin);
        }

        DateTime now = IdentitySql.Now(timeProvider);
        await using (var update = new SqlCommand(
            "UPDATE users SET is_org_admin_granted = @granted, updated_at = @now WHERE id = @id;",
            connection,
            transaction)
        { CommandTimeout = connections.CommandTimeoutSeconds })
        {
            update.Parameters.Add("@granted", SqlDbType.Bit).Value = granted;
            update.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
            IdentitySql.AddTimestamp(update, "@now", now);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await AdminAudit.WriteAsync(
            connection,
            transaction,
            connections.CommandTimeoutSeconds,
            now,
            new AdminActor(UserId: null, IpAddress: null),
            granted ? AdminAudit.OrgAdminGrant : AdminAudit.OrgAdminGrantRemove,
            AdminAudit.TargetUser,
            id,
            new { via = "cli", operatorSid },
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        LogGrantChanged(logger, granted, id);
        return new OrgAdminGrantResult(OrgAdminGrantOutcome.Changed, id, active, groupAdmin);
    }

    [LoggerMessage(EventId = 2502, Level = LogLevel.Warning, Message = "Emergency org_admin grant set to {Granted} for user {UserId} from the command line.")]
    private static partial void LogGrantChanged(ILogger logger, bool granted, Guid userId);
}
