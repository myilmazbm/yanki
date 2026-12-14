using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Data;

namespace Yanki.Push.Notification;

/// <summary>
/// M5 (T15 b): whether a session has a registered device, read from SQL (the cached principal's device id stays as it
/// was until the session cache drops it: <c>IDeviceRegistry</c>'s remark). One clustered seek on <c>sessions</c>.
/// </summary>
public sealed class SessionDeviceReader(SqlConnectionSource connections)
{
    private const string Sql = "SELECT CAST(CASE WHEN device_id IS NULL THEN 0 ELSE 1 END AS bit) FROM dbo.sessions WHERE id = @session AND user_id = @user;";

    /// <summary>True when <paramref name="sessionId"/> is <paramref name="userId"/>'s and names a device.</summary>
    public async Task<bool> HasDeviceAsync(Guid sessionId, Guid userId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(Sql, connection) { CommandTimeout = 15 };
        command.Parameters.Add("@session", SqlDbType.UniqueIdentifier).Value = sessionId;
        command.Parameters.Add("@user", SqlDbType.UniqueIdentifier).Value = userId;
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
