using System.Data;
using Microsoft.Data.SqlClient;

namespace Yanki.Identity.Directory;

/// <summary>
/// SQL Server application locks (<c>sp_getapplock</c>) in the Yanki database: the cluster's only
/// coordination primitive besides the tables themselves (docs/plan-v1.md: leader lock for scheduled work).
/// </summary>
internal static class SqlAppLock
{
    /// <summary>
    /// Takes an exclusive lock owned by <paramref name="connection"/>'s session, released when the
    /// connection closes (also when the process dies). Returns false when it was not granted within
    /// <paramref name="timeout"/>.
    /// </summary>
    public static Task<bool> TryAcquireSessionLockAsync(SqlConnection connection, string resource, TimeSpan timeout, CancellationToken cancellationToken) =>
        AcquireAsync(connection, null, resource, "Session", timeout, cancellationToken);

    /// <summary>Takes an exclusive lock owned by <paramref name="transaction"/>, released when it ends.</summary>
    public static Task<bool> TryAcquireTransactionLockAsync(SqlConnection connection, SqlTransaction transaction, string resource, TimeSpan timeout, CancellationToken cancellationToken) =>
        AcquireAsync(connection, transaction, resource, "Transaction", timeout, cancellationToken);

    /// <summary>
    /// Releases a session lock. Needed because a pooled connection is not really closed: without this
    /// the lock would live on in the pool until the physical connection is reset or reused.
    /// </summary>
    public static async Task ReleaseSessionLockAsync(SqlConnection connection, string resource)
    {
        if (connection.State != ConnectionState.Open)
        {
            return;
        }

        await using var command = new SqlCommand("sp_releaseapplock", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource.Length <= 255 ? resource : resource[..255];
        command.Parameters.Add("@LockOwner", SqlDbType.NVarChar, 32).Value = "Session";
        command.Parameters.Add("@Result", SqlDbType.Int).Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private static async Task<bool> AcquireAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string resource,
        string owner,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        int milliseconds = (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue / 2);
        await using var command = new SqlCommand("sp_getapplock", connection, transaction)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = (milliseconds / 1000) + 30,
        };

        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource.Length <= 255 ? resource : resource[..255];
        command.Parameters.Add("@LockMode", SqlDbType.NVarChar, 32).Value = "Exclusive";
        command.Parameters.Add("@LockOwner", SqlDbType.NVarChar, 32).Value = owner;
        command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = milliseconds;
        SqlParameter result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;

        await command.ExecuteNonQueryAsync(cancellationToken);

        // 0 granted, 1 granted after waiting; -1 timeout, -2 cancelled, -3 deadlock victim, -999 error.
        return (int)result.Value >= 0;
    }
}
