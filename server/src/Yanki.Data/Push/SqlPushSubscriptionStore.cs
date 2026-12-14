using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Push;
using Yanki.Data.Chat;
using Yanki.Data.ValueGeneration;

namespace Yanki.Data.Push;

/// <summary>
/// <see cref="IPushSubscriptionStore"/> over raw ADO.NET (M5, m5-schema; T15 b). An endpoint is looked up by its hash,
/// which SQL Server computes from a <c>varchar</c> parameter exactly as it computes the persisted column
/// (<see cref="PushSql.EndpointHash"/>), so a lookup and the stored key always agree.
/// </summary>
internal sealed class SqlPushSubscriptionStore(SqlConnectionSource connections) : IPushSubscriptionStore
{
    /// <summary>
    /// Replace-or-insert under a key-range lock on the endpoint's hash, so two puts of one new endpoint serialize instead
    /// of one failing on the unique index. The session must be the user's and live. M5 (P25): the session is read with a
    /// shared lock held to the end (a locking read, not the row version), so a revocation that runs at the same time
    /// either waits for this put and then deletes its row in its own transaction, or commits first and this put answers
    /// <see cref="PushSubscriptionPut.SessionGone"/>: no subscription outlives its session's revocation. Lock order is the
    /// session, then the subscription, as in the revocation.
    /// </summary>
    internal const string PutSql =
        $"""
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;

        IF NOT EXISTS (
            SELECT 1 FROM dbo.sessions WITH (REPEATABLEREAD, ROWLOCK)
            WHERE id = @session AND user_id = @user AND revoked_at IS NULL AND expires_at > @now)
        BEGIN
            COMMIT;
            SELECT CAST(2 AS tinyint);
            RETURN;
        END;

        UPDATE dbo.web_push_subscriptions WITH (SERIALIZABLE)
        SET user_id = @user, session_id = @session, p256dh = @p256dh, auth = @auth, registered_at = @now
        WHERE endpoint_hash = {PushSql.EndpointHash};

        IF @@ROWCOUNT = 0
        BEGIN
            INSERT INTO dbo.web_push_subscriptions (id, user_id, session_id, endpoint, p256dh, auth, registered_at)
            VALUES (@id, @user, @session, @endpoint, @p256dh, @auth, @now);
            COMMIT;
            SELECT CAST(0 AS tinyint);
        END
        ELSE
        BEGIN
            COMMIT;
            SELECT CAST(1 AS tinyint);
        END;
        """;

    internal const string RemoveSql = $"DELETE FROM dbo.web_push_subscriptions WHERE endpoint_hash = {PushSql.EndpointHash} AND user_id = @user;";

    internal const string RemoveGoneSql = $"DELETE FROM dbo.web_push_subscriptions WHERE endpoint_hash = {PushSql.EndpointHash};";

    internal const string RemoveForSessionsSql =
        """
        DELETE w
        FROM dbo.web_push_subscriptions AS w
        JOIN OPENJSON(@sessions) WITH (id uniqueidentifier '$') AS j ON j.id = w.session_id;
        """;

    internal const string RemoveForUserSql = "DELETE FROM dbo.web_push_subscriptions WHERE user_id = @user;";

    /// <summary>One seek per person on <c>IX_web_push_subscriptions_user_id</c>, then the session's key: live sessions only.</summary>
    internal const string ReadForUsersSql =
        """
        SELECT w.user_id, w.session_id, s.device_id, w.endpoint, w.p256dh, w.auth
        FROM OPENJSON(@users) WITH (id uniqueidentifier '$') AS j
        JOIN dbo.web_push_subscriptions AS w ON w.user_id = j.id
        JOIN dbo.sessions AS s ON s.id = w.session_id
        WHERE s.revoked_at IS NULL AND s.expires_at > @now;
        """;

    public async Task<PushSubscriptionPut> PutAsync(PushSubscriptionRegistration registration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        RequireEndpoint(registration.Endpoint);
        if (registration.P256dh is not { Length: PushContract.P256dhBytes } || registration.P256dh[0] != 0x04)
        {
            throw new ArgumentException("The subscription's public key is not an uncompressed P-256 point.", nameof(registration));
        }

        if (registration.Auth is not { Length: PushContract.AuthSecretBytes })
        {
            throw new ArgumentException("The subscription's authentication secret is not 16 bytes.", nameof(registration));
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(PutSql, connection);
        ChatSql.AddGuid(command, "@id", SequentialGuid.Next());
        ChatSql.AddGuid(command, "@user", registration.UserId);
        ChatSql.AddGuid(command, "@session", registration.SessionId);
        PushSql.AddEndpoint(command, registration.Endpoint);
        command.Parameters.Add("@p256dh", SqlDbType.Binary, PushContract.P256dhBytes).Value = registration.P256dh;
        command.Parameters.Add("@auth", SqlDbType.Binary, PushContract.AuthSecretBytes).Value = registration.Auth;
        SqlTime.AddTimestamp(command, "@now", registration.Now);
        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return (PushSubscriptionPut)(byte)result!;
    }

    public async Task<bool> RemoveAsync(Guid userId, string endpoint, CancellationToken cancellationToken)
    {
        if (!PushContract.IsEndpoint(endpoint))
        {
            return false;
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(RemoveSql, connection);
        PushSql.AddEndpoint(command, endpoint);
        ChatSql.AddGuid(command, "@user", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> RemoveGoneAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (!PushContract.IsEndpoint(endpoint))
        {
            return false;
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(RemoveGoneSql, connection);
        PushSql.AddEndpoint(command, endpoint);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<int> RemoveForSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        if (sessionIds.Count == 0)
        {
            return 0;
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(RemoveForSessionsSql, connection);
        ChatSql.AddIdArray(command, "@sessions", sessionIds);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> RemoveForUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(RemoveForUserSql, connection);
        ChatSql.AddGuid(command, "@user", userId);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PushTarget>> ReadForUsersAsync(IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
        {
            return [];
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(ReadForUsersSql, connection);
        ChatSql.AddIdArray(command, "@users", userIds);
        SqlTime.AddTimestamp(command, "@now", now);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        var targets = new List<PushTarget>();
        while (await reader.ReadAsync(cancellationToken))
        {
            targets.Add(new PushTarget(
                reader.GetGuid(0),
                reader.GetGuid(1),
                await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetGuid(2),
                reader.GetString(3),
                (byte[])reader[4],
                (byte[])reader[5]));
        }

        return targets;
    }

    private static void RequireEndpoint(string endpoint)
    {
        if (!PushContract.IsEndpoint(endpoint))
        {
            throw new ArgumentException("The endpoint is not an https URL of printable ASCII within the bound.", nameof(endpoint));
        }
    }
}

/// <summary>The endpoint's hash in SQL, the same expression as the persisted column <c>endpoint_hash</c>.</summary>
internal static class PushSql
{
    /// <summary>Hashes <c>@endpoint</c>, which must be a <c>varchar</c> parameter (<see cref="AddEndpoint"/>): an <c>nvarchar</c> one would hash UTF-16 bytes and match nothing.</summary>
    public const string EndpointHash = "CONVERT(binary(32), HASHBYTES('SHA2_256', @endpoint))";

    /// <summary>Adds <c>@endpoint</c> as <c>varchar(2048)</c>.</summary>
    public static void AddEndpoint(SqlCommand command, string endpoint) =>
        command.Parameters.Add("@endpoint", SqlDbType.VarChar, PushContract.MaxEndpointLength).Value = endpoint;
}
