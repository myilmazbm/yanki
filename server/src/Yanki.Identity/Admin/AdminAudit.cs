using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Data.ValueGeneration;

namespace Yanki.Identity.Admin;

/// <summary>Who performed an administrative action. Ids only: no names, no UPNs.</summary>
/// <param name="UserId">The acting user; null for the local CLI.</param>
/// <param name="IpAddress">Client address of the request; null for the CLI.</param>
internal readonly record struct AdminActor(Guid? UserId, string? IpAddress);

/// <summary>
/// Writes <c>audit_logs</c> rows for administrative actions. Changes this area makes itself write the
/// row on their connection and inside their transaction; changes made behind another area's Core
/// contract (session revocation, sync trigger) write it right after the contract returns
/// (<see cref="SessionAdmin"/>). <c>actor_name</c> stays null: the row carries the actor's id.
/// </summary>
internal static class AdminAudit
{
    public const string IdentitySourceCreate = "identity_source.create";
    public const string IdentitySourceUpdate = "identity_source.update";
    public const string IdentitySourceDelete = "identity_source.delete";
    public const string IdentitySourceSync = "identity_source.sync";
    public const string SessionRevoke = "session.revoke";
    public const string UserSessionsRevoke = "user.sessions.revoke";
    public const string OrgAdminGrant = "user.org_admin.grant";
    public const string OrgAdminGrantRemove = "user.org_admin.ungrant";

    public const string TargetIdentitySource = "identity_source";
    public const string TargetSession = "session";
    public const string TargetUser = "user";

    private const int MaxIpAddressLength = 45;

    public static async Task WriteAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        int commandTimeoutSeconds,
        DateTime at,
        AdminActor actor,
        string action,
        string targetType,
        Guid targetId,
        object? data,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
            VALUES (@id, @at, @actor, NULL, @action, @targetType, @targetId, @ip, @data);
            """,
            connection,
            transaction)
        { CommandTimeout = commandTimeoutSeconds };
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = SequentialGuid.Next();
        AdminSql.AddTimestamp(command, "@at", at);
        command.Parameters.Add("@actor", SqlDbType.UniqueIdentifier).Value = (object?)actor.UserId ?? DBNull.Value;
        command.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = action;
        command.Parameters.Add("@targetType", SqlDbType.NVarChar, 64).Value = targetType;
        command.Parameters.Add("@targetId", SqlDbType.NVarChar, 128).Value = targetId.ToString("D");
        command.Parameters.Add("@ip", SqlDbType.NVarChar, MaxIpAddressLength).Value =
            actor.IpAddress is { Length: > 0 and <= MaxIpAddressLength } ip ? ip : DBNull.Value;
        command.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value =
            data is null ? DBNull.Value : JsonSerializer.Serialize(data, data.GetType(), JsonSerializerOptions.Web);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Small SQL helpers shared by the admin area.</summary>
internal static class AdminSql
{
    /// <summary>SQL Server error numbers of a unique index or constraint violation.</summary>
    public static bool IsUniqueViolation(SqlException ex) => ex.Number is 2601 or 2627;

    /// <summary>SQL Server error number of a foreign key (REFERENCE constraint) violation.</summary>
    public static bool IsReferenceViolation(SqlException ex) => ex.Number == 547;

    /// <summary>Current UTC time truncated to what <c>datetime2(3)</c> stores.</summary>
    public static DateTime Now(TimeProvider timeProvider)
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    public static void AddTimestamp(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }

    /// <summary>A <c>datetime2</c> column read back as UTC.</summary>
    public static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
