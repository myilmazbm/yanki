using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Push;
using Yanki.Data.Chat;

namespace Yanki.Data.Push;

/// <summary>
/// <see cref="IDeviceRegistry"/> over raw ADO.NET (M5, m5-schema; T15 b). One batch, one transaction; lock order
/// <c>devices</c>, <c>sessions</c>, <c>web_push_subscriptions</c>.
/// </summary>
internal sealed class SqlDeviceRegistry(SqlConnectionSource connections) : IDeviceRegistry
{
    /// <summary>
    /// The device row is locked (a missing one by its key range, so two first registrations of one id serialize); the
    /// session must be the user's and live. When the device belonged to another person, that person's sessions naming
    /// it are locked exclusively (as a revocation locks them, P25), their subscriptions deleted and the sessions detached,
    /// before the device moves.
    /// </summary>
    internal const string RegisterSql =
        """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;

        DECLARE @previous uniqueidentifier, @result tinyint;
        SELECT @previous = user_id FROM dbo.devices WITH (UPDLOCK, HOLDLOCK) WHERE id = @device;

        IF NOT EXISTS (
            SELECT 1 FROM dbo.sessions
            WHERE id = @session AND user_id = @user AND revoked_at IS NULL AND expires_at > @now)
        BEGIN
            COMMIT;
            SELECT CAST(3 AS tinyint);
            RETURN;
        END;

        IF @previous IS NULL
        BEGIN
            INSERT INTO dbo.devices (id, user_id, platform, name, push_kind, push_token, app_version, last_seen_at, created_at)
            VALUES (@device, @user, @platform, @name, 0, NULL, @version, @now, @now);
            SET @result = 0;
        END
        ELSE IF @previous = @user
        BEGIN
            UPDATE dbo.devices
            SET platform = @platform, name = @name, app_version = @version, last_seen_at = @now
            WHERE id = @device;
            SET @result = 1;
        END
        ELSE
        BEGIN
            -- A shared computer: nothing of the earlier person's stays attached to the device. The sessions are locked
            -- exclusively, as a revocation locks them (P25): a subscription put holds a shared lock on its session to its
            -- end, so it either commits before the delete below or waits until the hand-over has committed.
            DECLARE @locked int;
            SELECT @locked = COUNT(*) FROM dbo.sessions WITH (XLOCK, ROWLOCK, HOLDLOCK)
            WHERE device_id = @device AND user_id <> @user;

            DELETE w
            FROM dbo.web_push_subscriptions AS w
            JOIN dbo.sessions AS s ON s.id = w.session_id
            WHERE s.device_id = @device AND s.user_id <> @user;

            UPDATE dbo.sessions SET device_id = NULL WHERE device_id = @device AND user_id <> @user;

            UPDATE dbo.devices
            SET user_id = @user, platform = @platform, name = @name, app_version = @version, last_seen_at = @now,
                push_kind = 0, push_token = NULL
            WHERE id = @device;
            SET @result = 2;
        END;

        UPDATE dbo.sessions SET device_id = @device WHERE id = @session AND user_id = @user;

        COMMIT;
        SELECT @result;
        """;

    public async Task<DeviceRegistrationResult> RegisterAsync(DeviceRegistration registration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration.Name);
        ArgumentNullException.ThrowIfNull(registration.AppVersion);
        if (registration.Name.Length > PushContract.MaxDeviceNameLength)
        {
            throw new ArgumentException("The device name is longer than the bound.", nameof(registration));
        }

        if (registration.AppVersion.Length > PushContract.MaxAppVersionLength)
        {
            throw new ArgumentException("The application version is longer than the bound.", nameof(registration));
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = connections.NewCommand(RegisterSql, connection);
        ChatSql.AddGuid(command, "@device", registration.DeviceId);
        ChatSql.AddGuid(command, "@user", registration.UserId);
        ChatSql.AddGuid(command, "@session", registration.SessionId);
        command.Parameters.Add("@platform", SqlDbType.TinyInt).Value = (byte)registration.Platform;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = registration.Name;
        command.Parameters.Add("@version", SqlDbType.NVarChar, 64).Value = registration.AppVersion;
        SqlTime.AddTimestamp(command, "@now", registration.Now);

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return (DeviceRegistrationResult)(byte)result!;
    }
}
