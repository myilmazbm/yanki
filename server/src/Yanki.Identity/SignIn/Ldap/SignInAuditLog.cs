using System.Buffers;
using System.Data;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// <c>audit_logs.action</c> values of the Windows sign-in paths (Negotiate and LDAP bind). The detail
/// (<c>outcome</c>) is in <c>data</c>; the action only says which class of result it was, so the per-user
/// failure count is a seek on <c>(target_type, target_id, at)</c> plus one equality.
/// </summary>
internal static class SignInAuditActions
{
    /// <summary>LDAP form: a session was issued.</summary>
    public const string LdapSucceeded = "sign_in.ldap.succeeded";

    /// <summary>
    /// LDAP form: the credentials were not accepted, or the bind did not return. Counts towards the
    /// per-user limit, whatever the reason. Written as <c>pending</c> before the bind and changed to the
    /// result afterwards, so an attempt whose result never arrives still counts.
    /// </summary>
    public const string LdapFailed = "sign_in.ldap.failed";

    /// <summary>LDAP form: refused before the directory was asked (plain HTTP, malformed body, empty password, malformed name, rate limit).</summary>
    public const string LdapRefused = "sign_in.ldap.refused";

    /// <summary>LDAP form: the directory reported itself unreachable, or the endpoint is not configured.</summary>
    public const string LdapError = "sign_in.ldap.error";

    /// <summary>Negotiate: a session was issued.</summary>
    public const string NegotiateSucceeded = "sign_in.negotiate.succeeded";

    /// <summary>Negotiate: the handshake itself failed (bad or foreign token, wrong credentials).</summary>
    public const string NegotiateFailed = "sign_in.negotiate.failed";

    /// <summary>Negotiate: no session is allowed (NTLM refused, rate limit, unknown or inactive user).</summary>
    public const string NegotiateRefused = "sign_in.negotiate.refused";

    /// <summary>Negotiate: the directory or SQL was not available.</summary>
    public const string NegotiateError = "sign_in.negotiate.error";
}

/// <summary><c>audit_logs.target_type</c> values of the sign-in rows.</summary>
internal static class SignInAuditTargets
{
    /// <summary>
    /// The name typed into the LDAP form, as <see cref="LdapSignInName.Key"/> (SHA-256 of the folded UPN),
    /// only when it is a well-formed UPN. The row of an unknown user is countable without storing what
    /// was typed.
    /// </summary>
    public const string SignInName = "sign_in_name";

    /// <summary>A Yanki user (<c>users.id</c>).</summary>
    public const string User = "user";
}

/// <summary>
/// One audit row of a sign-in attempt. Holds nothing secret: no password, ticket, token or typed name;
/// <see cref="Sid"/> is set only when a proven Windows identity has no Yanki user, so the administrator
/// can tell who tried. <see cref="Refusals"/> and <see cref="PreviousWindowRefusals"/> are the size of a
/// rate-limited flood (<see cref="SignInRefusalAuditGate"/>). <see cref="Id"/> is set when the row is
/// written first and changed later (<see cref="ISignInAuditLog.UpdateAsync"/>).
/// </summary>
internal sealed record SignInAuditEntry(
    string Action,
    string Outcome,
    IPAddress? ClientAddress,
    Guid? UserId = null,
    string? TargetType = null,
    string? TargetId = null,
    Guid? IdentitySourceId = null,
    SessionAuthMethod? Method = null,
    string? Sid = null,
    int? Refusals = null,
    int? PreviousWindowRefusals = null,
    Guid? Id = null);

/// <summary>Failures of one sign-in name inside the window, after its last success.</summary>
/// <param name="Count">Number of <see cref="SignInAuditActions.LdapFailed"/> rows.</param>
/// <param name="OldestAt">Time of the oldest of them (UTC), when <paramref name="Count"/> is not zero.</param>
internal readonly record struct SignInFailureWindow(int Count, DateTime? OldestAt);

/// <summary>Writes the sign-in audit rows and reads the per-user failure count back from them.</summary>
internal interface ISignInAuditLog
{
    /// <summary>Appends one row to <c>audit_logs</c> (with <see cref="SignInAuditEntry.Id"/> when it is set).</summary>
    ValueTask AppendAsync(SignInAuditEntry entry, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces actor, action, target and data of the row <see cref="SignInAuditEntry.Id"/> (written
    /// earlier by <see cref="AppendAsync"/>); its time stays the time of the attempt.
    /// </summary>
    ValueTask UpdateAsync(SignInAuditEntry entry, CancellationToken cancellationToken);

    /// <summary>
    /// Counts the LDAP failures of the sign-in name <paramref name="nameKey"/> in the last
    /// <paramref name="window"/>, ignoring those before the name's last success (a successful bind
    /// resets the directory's own bad-password count too). Cluster-wide, because every node writes here.
    /// </summary>
    ValueTask<SignInFailureWindow> CountLdapFailuresAsync(string nameKey, TimeSpan window, CancellationToken cancellationToken);
}

/// <summary>SQL implementation of <see cref="ISignInAuditLog"/> on <c>audit_logs</c>.</summary>
internal sealed class SqlSignInAuditLog(SqlConnectionSource connections, TimeProvider timeProvider) : ISignInAuditLog
{
    public async ValueTask AppendAsync(SignInAuditEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            INSERT INTO audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
            VALUES (@id, @at, @actor, NULL, @action, @targetType, @targetId, @ip, @data);
            """,
            connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = entry.Id ?? NewId();
        AddTimestamp(command, "@at", Now());
        command.Parameters.Add("@ip", SqlDbType.NVarChar, 45).Value = (object?)SignInClient.Format(entry.ClientAddress) ?? DBNull.Value;
        AddColumns(command, entry);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask UpdateAsync(SignInAuditEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Id is not { } id)
        {
            throw new ArgumentException("The entry has no row id.", nameof(entry));
        }

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE audit_logs SET actor_id = @actor, action = @action, target_type = @targetType, target_id = @targetId, data = @data
            WHERE id = @id;
            """,
            connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = id;
        AddColumns(command, entry);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A new row id, in the order SQL Server sorts <c>uniqueidentifier</c>.</summary>
    internal static Guid NewId() => Yanki.Data.ValueGeneration.SequentialGuid.Next();

    public async ValueTask<SignInFailureWindow> CountLdapFailuresAsync(string nameKey, TimeSpan window, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(nameKey);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);

        // Both statements seek IX_audit_logs_target_type_target_id_at (filtered on target_id IS NOT
        // NULL, which an equality on target_id implies).
        await using var command = new SqlCommand(
            """
            DECLARE @floor datetime2(3);
            SELECT @floor = MAX(at) FROM audit_logs
            WHERE target_type = @type AND target_id = @key AND action = @succeeded AND at > @since;
            IF @floor IS NULL SET @floor = @since;
            SELECT COUNT(*), MIN(at) FROM audit_logs
            WHERE target_type = @type AND target_id = @key AND action = @failed AND at > @floor;
            """,
            connection)
        { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@type", SqlDbType.NVarChar, 64).Value = SignInAuditTargets.SignInName;
        command.Parameters.Add("@key", SqlDbType.NVarChar, 128).Value = nameKey;
        command.Parameters.Add("@succeeded", SqlDbType.NVarChar, 64).Value = SignInAuditActions.LdapSucceeded;
        command.Parameters.Add("@failed", SqlDbType.NVarChar, 64).Value = SignInAuditActions.LdapFailed;
        AddTimestamp(command, "@since", Now() - window);

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return default;
        }

        int count = reader.GetInt32(0);
        DateTime? oldest = await reader.IsDBNullAsync(1, cancellationToken) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
        return new SignInFailureWindow(count, oldest);
    }

    /// <summary>
    /// The <c>data</c> JSON: outcome, method, source, (only for an unknown Windows identity) the SID and
    /// (only for a rate-limit refusal) the refusal counts.
    /// </summary>
    internal static string Data(SignInAuditEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("outcome", entry.Outcome);
            if (entry.Method is { } method)
            {
                json.WriteString("method", MethodName(method));
            }

            if (entry.IdentitySourceId is { } source)
            {
                json.WriteString("source", source);
            }

            if (entry.Sid is { } sid)
            {
                json.WriteString("sid", sid);
            }

            if (entry.Refusals is { } refusals)
            {
                json.WriteNumber("refusals", refusals);
            }

            if (entry.PreviousWindowRefusals is { } previous)
            {
                json.WriteNumber("previous_window_refusals", previous);
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Stable lower-case name of a method, as the audit row and the log write it.</summary>
    internal static string MethodName(SessionAuthMethod method) => method switch
    {
        SessionAuthMethod.Kerberos => "kerberos",
        SessionAuthMethod.Ntlm => "ntlm",
        SessionAuthMethod.LdapBind => "ldap_bind",
        SessionAuthMethod.Oidc => "oidc",
        _ => "unknown",
    };

    private DateTime Now()
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private static void AddColumns(SqlCommand command, SignInAuditEntry entry)
    {
        command.Parameters.Add("@actor", SqlDbType.UniqueIdentifier).Value = (object?)entry.UserId ?? DBNull.Value;
        command.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = entry.Action;
        command.Parameters.Add("@targetType", SqlDbType.NVarChar, 64).Value = (object?)entry.TargetType ?? DBNull.Value;
        command.Parameters.Add("@targetId", SqlDbType.NVarChar, 128).Value = (object?)entry.TargetId ?? DBNull.Value;
        command.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value = Data(entry);
    }

    private static void AddTimestamp(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}
