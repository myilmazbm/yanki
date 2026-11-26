using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Identity.Authorization;

/// <summary>Whether a user holds org_admin right now, according to the database.</summary>
internal interface IOrgAdminLookup
{
    /// <summary>
    /// True when the user exists, is <see cref="UserState.Active"/>, and holds org_admin from the
    /// directory group or from the emergency grant (decision K9).
    /// </summary>
    ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>One clustered-key seek on <c>users</c>.</summary>
internal sealed class SqlOrgAdminLookup(SqlConnectionSource connections) : IOrgAdminLookup
{
    public async ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM users
                WHERE id = @id AND state = @active AND (is_org_admin = 1 OR is_org_admin_granted = 1)
            ) THEN 1 ELSE 0 END;
            """,
            connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = userId;
        command.Parameters.Add("@active", SqlDbType.TinyInt).Value = (byte)UserState.Active;

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is int value && value == 1;
    }
}
